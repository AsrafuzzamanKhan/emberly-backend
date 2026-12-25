using Microsoft.EntityFrameworkCore;
using Store.Api.Data;
using Store.Api.Domain;

namespace Store.Api.Features.Catalog;

public record CatalogQuery(string? Q, string? Dept, string? Category, string? Group, string? Size, string? Colour, int? Min, int? Max, string? Sort, string? Festive, string? Sale, string? New, int? Page);

public class CatalogService(StoreDbContext db)
{
    public const int PageSize = 24;
    private static readonly string[] SizeOrder = ["XS", "S", "M", "L", "XL", "XXL", "28", "30", "32", "34", "36", "38", "2", "4", "6", "8", "10", "12", "3-7", "7-11", "11-14", "Free size", "One size"];

    /// <summary>
    /// Filters in SQL (status, text, department, category, flags), then size/colour/price, facets, sort and paging in memory.
    /// Fine for a catalogue of a few thousand products; move the rest into SQL if it grows past that.
    /// </summary>
    public async Task<ProductPageDto> SearchAsync(CatalogQuery f, CancellationToken ct)
    {
        var q = db.Products.AsNoTracking().Include(p => p.Category).Include(p => p.Variants).Where(p => p.Status == ProductStatus.Published);

        if (!string.IsNullOrWhiteSpace(f.Q))
        {
            var term = f.Q.Trim()[..Math.Min(100, f.Q.Trim().Length)];
            var like = $"%{term.Replace("%", "").Replace("_", "")}%";
            q = q.Where(p => p.SearchVector.Matches(EF.Functions.WebSearchToTsQuery("english", term))
                             || EF.Functions.ILike(p.Name, like) || EF.Functions.ILike(p.Category.Name, like));
        }
        if (Enum.TryParse<Department>(f.Dept, true, out var dept))
            q = dept == Department.Kids ? q.Where(p => p.Department == dept) : q.Where(p => p.Department == dept || p.Department == Department.Unisex);
        if (!string.IsNullOrEmpty(f.Category)) q = q.Where(p => p.Category.Slug == f.Category);
        if (!string.IsNullOrEmpty(f.Group)) q = q.Where(p => p.Category.Group == f.Group);
        if (f.Festive == "1") q = q.Where(p => p.IsFestive);
        if (f.New == "1") q = q.Where(p => p.IsNew);
        if (f.Sale == "1") q = q.Where(p => p.Variants.Any(v => v.CompareAtCents != null && v.CompareAtCents > v.PriceCents));

        var items = await q.AsSplitQuery().ToListAsync(ct);
        foreach (var p in items) p.Variants = p.Variants.Where(v => v.Active).ToList();
        items = items.Where(p => p.Variants.Count > 0).ToList();

        static int MinPrice(Product p) => p.Variants.Min(v => v.PriceCents);
        var sizes = items.SelectMany(p => p.Variants.Select(v => v.Size)).Distinct()
            .OrderBy(SizeRank).ToList();
        var colours = items.SelectMany(p => p.Variants).GroupBy(v => v.Colour).Select(g => new ColourFacet(g.Key, g.First().ColourHex)).OrderBy(c => c.Name).ToList();
        var prices = items.Select(MinPrice).ToList();

        var sizeFilter = Split(f.Size);
        var colourFilter = Split(f.Colour);
        if (sizeFilter.Count > 0) items = items.Where(p => p.Variants.Any(v => sizeFilter.Contains(v.Size) && v.Stock > 0)).ToList();
        if (colourFilter.Count > 0) items = items.Where(p => p.Variants.Any(v => colourFilter.Contains(v.Colour))).ToList();
        if (f.Min is int min) items = items.Where(p => MinPrice(p) >= min * 100).ToList();
        if (f.Max is int max) items = items.Where(p => MinPrice(p) <= max * 100).ToList();

        items = f.Sort switch
        {
            "newest" => items.OrderByDescending(p => p.CreatedAt).ToList(),
            "price-asc" => items.OrderBy(MinPrice).ToList(),
            "price-desc" => items.OrderByDescending(MinPrice).ToList(),
            "rating" => items.OrderByDescending(p => p.Rating).ToList(),
            _ => items.OrderByDescending(p => p.IsBestSeller).ThenByDescending(p => p.IsNew).ThenBy(p => p.Id).ToList(),
        };

        var page = Math.Max(1, f.Page ?? 1);
        return new ProductPageDto(
            items.Skip((page - 1) * PageSize).Take(PageSize).Select(p => p.ToDto()).ToList(),
            items.Count, page, PageSize,
            new FacetsDto(sizes, colours, prices.Count > 0 ? prices.Min() / 100 : 0, prices.Count > 0 ? (int)Math.Ceiling(prices.Max() / 100.0) : 0));
    }

    public async Task<ProductDto?> GetBySlugAsync(string slug, CancellationToken ct)
    {
        var p = await db.Products.AsNoTracking().Include(x => x.Category).Include(x => x.Variants)
            .FirstOrDefaultAsync(x => x.Slug == slug && x.Status == ProductStatus.Published, ct);
        return p?.ToDto();
    }

    private static int SizeRank(string size)
    {
        var i = Array.IndexOf(SizeOrder, size);
        return i < 0 ? 999 : i;
    }

    private static HashSet<string> Split(string? s) => string.IsNullOrWhiteSpace(s) ? [] : s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet();
}

public static class CatalogEndpoints
{
    public static void MapCatalog(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api").WithTags("Catalogue").AllowAnonymous();

        g.MapGet("/categories", async (StoreDbContext db, CancellationToken ct) =>
            (await db.Categories.AsNoTracking().Where(c => !c.IsArchived).OrderBy(c => c.SortOrder).ThenBy(c => c.Name).ToListAsync(ct)).Select(c => c.ToDto()));

        g.MapGet("/products", ([AsParameters] CatalogQuery q, CatalogService svc, CancellationToken ct) => svc.SearchAsync(q, ct));

        g.MapGet("/products/{slug}", async (string slug, CatalogService svc, CancellationToken ct) =>
            await svc.GetBySlugAsync(slug, ct) is { } p ? Results.Ok(p) : Results.NotFound());

        g.MapGet("/search/suggest", async (string? q, CatalogService svc, StoreDbContext db, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(q) || q.Trim().Length < 2) return Results.Ok(new { products = Array.Empty<object>(), categories = Array.Empty<object>() });
            var page = await svc.SearchAsync(new CatalogQuery(q, null, null, null, null, null, null, null, null, null, null, null, 1), ct);
            var like = $"%{q.Trim()}%";
            var cats = await db.Categories.AsNoTracking().Where(c => EF.Functions.ILike(c.Name, like)).Take(3).Select(c => new { c.Slug, c.Name }).ToListAsync(ct);
            return Results.Ok(new
            {
                products = page.Items.Take(6).Select(p => new { p.Slug, p.Name, image = p.Images.FirstOrDefault() ?? "", priceCents = p.Variants.Min(v => v.PriceCents) }),
                categories = cats,
            });
        });
    }
}
