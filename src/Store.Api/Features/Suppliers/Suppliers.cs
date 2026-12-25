using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Store.Api.Data;
using Store.Api.Domain;
using Store.Api.Features.Admin;

namespace Store.Api.Features.Suppliers;

/// <summary>One row from any supplier source (CSV file, feed URL or API).</summary>
public record SupplierItem(string Sku, string Name, int CostCents, int Stock, string Size, string Colour, string Category, string? ImageUrl = null, string? Description = null);

/// <summary>Plan 11.1: one interface, with CSV, feed-URL and API versions.</summary>
public interface ISupplierConnector
{
    string Key { get; }
    Task<IReadOnlyList<SupplierItem>> FetchAsync(Supplier supplier, CancellationToken ct);
}

public static class Csv
{
    /// <summary>RFC 4180-ish parser: quoted fields, escaped quotes, CRLF.</summary>
    public static List<string[]> Parse(string text)
    {
        var rows = new List<string[]>();
        var row = new List<string>();
        var cell = new System.Text.StringBuilder();
        var q = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (q)
            {
                if (ch == '"' && i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                else if (ch == '"') q = false;
                else cell.Append(ch);
            }
            else if (ch == '"') q = true;
            else if (ch == ',') { row.Add(cell.ToString().Trim()); cell.Clear(); }
            else if (ch is '\n' or '\r')
            {
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                row.Add(cell.ToString().Trim()); cell.Clear();
                if (row.Any(c => c.Length > 0)) rows.Add([.. row]);
                row.Clear();
            }
            else cell.Append(ch);
        }
        if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString().Trim()); if (row.Any(c => c.Length > 0)) rows.Add([.. row]); }
        return rows;
    }

    /// <summary>Matches common supplier header names to our fields (plan 11.1 "column matching").</summary>
    public static List<SupplierItem> ToItems(List<string[]> rows, out string? error)
    {
        error = null;
        if (rows.Count < 2) { error = "The file needs a header row and at least one product row."; return []; }
        var head = rows[0].Select(h => h.Trim().ToLowerInvariant()).ToArray();
        int Col(params string[] names) => Array.FindIndex(head, h => names.Contains(h));
        var sku = Col("sku", "code", "product code");
        var name = Col("name", "title", "product name");
        var price = Col("price", "cost", "wholesale price", "wholesale", "rrp");
        var stock = Col("stock", "qty", "quantity", "stock_qty");
        var size = Col("size");
        var colour = Col("colour", "color");
        var cat = Col("category");
        var image = Col("image", "image url", "image_url");
        if (sku < 0 || name < 0 || price < 0) { error = "Couldn't find SKU, name and price columns. Rename the headers and try again."; return []; }
        string At(string[] r, int i) => i >= 0 && i < r.Length ? r[i] : "";
        return rows.Skip(1).Take(5000).Select(r => new SupplierItem(
            At(r, sku).ToUpperInvariant(), At(r, name),
            decimal.TryParse(At(r, price).TrimStart('$'), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var p) ? (int)Math.Round(p * 100) : -1,
            int.TryParse(At(r, stock), out var s) ? Math.Max(0, s) : 0,
            size >= 0 ? At(r, size) : "One size", colour >= 0 ? At(r, colour) : "", At(r, cat), image >= 0 ? At(r, image) : null)).ToList();
    }
}

public class FeedUrlConnector(IHttpClientFactory http) : ISupplierConnector
{
    public string Key => "feed-url";
    public async Task<IReadOnlyList<SupplierItem>> FetchAsync(Supplier s, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(s.FeedUrl)) return [];
        var text = await http.CreateClient("suppliers").GetStringAsync(s.FeedUrl, ct);
        return Csv.ToItems(Csv.Parse(text), out _);
    }
}

public class DropshipzoneOptions
{
    public string BaseUrl { get; set; } = "https://api.dropshipzone.com.au";
    public string? Email { get; set; }
    public string? Password { get; set; }
}

/// <summary>
/// Dropshipzone retailer API (Australian dropship marketplace). Needs an API account from your Dropshipzone
/// account manager. VERIFY the endpoint paths and field names against their current API docs before going live:
/// they are configured here from public integration guides, not tested against a live account.
/// </summary>
public class DropshipzoneConnector(IHttpClientFactory http, DropshipzoneOptions opt, ILogger<DropshipzoneConnector> log) : ISupplierConnector
{
    public string Key => "dropshipzone-api";

    public async Task<IReadOnlyList<SupplierItem>> FetchAsync(Supplier s, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(opt.Email) || string.IsNullOrEmpty(opt.Password)) return [];
        var client = http.CreateClient("suppliers");
        client.BaseAddress = new Uri(opt.BaseUrl);
        using var auth = await client.PostAsJsonAsync("auth", new { email = opt.Email, password = opt.Password }, ct);
        auth.EnsureSuccessStatusCode();
        var token = (await auth.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("token").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("jwt", token);

        var items = new List<SupplierItem>();
        for (var page = 1; page <= 50; page++)
        {
            var json = await client.GetFromJsonAsync<JsonElement>($"v2/products?page_no={page}&limit=200", ct);
            if (!json.TryGetProperty("result", out var result) || result.GetArrayLength() == 0) break;
            foreach (var p in result.EnumerateArray())
            {
                string Str(string k) => p.TryGetProperty(k, out var v) ? v.ToString() : "";
                var cost = decimal.TryParse(Str("price"), System.Globalization.CultureInfo.InvariantCulture, out var c) ? (int)Math.Round(c * 100) : -1;
                items.Add(new SupplierItem(Str("sku").ToUpperInvariant(), Str("title"), cost, int.TryParse(Str("stock_qty"), out var q) ? q : 0, "One size", "", Str("category")));
            }
        }
        log.LogInformation("Dropshipzone returned {Count} products", items.Count);
        return items;
    }
}

public record ImportPreviewRow(string Sku, string Name, int CostCents, int SellCents, int Stock, string Size, string Colour, string Category, string Action, bool Valid);

/// <summary>Supplier products always arrive as Drafts that you review and price before they go live (plan 6.6).</summary>
public class ImportService(StoreDbContext db, IMemoryCache cache)
{
    public static int Sell(int costCents, decimal markupPercent)
    {
        var raw = costCents * (1 + markupPercent / 100m);
        return (int)(Math.Ceiling(raw / 100m) * 100) - 5; // round up to .95
    }

    public async Task<IResult> PreviewAsync(int supplierId, string csv, string user, CancellationToken ct)
    {
        var sup = await db.Suppliers.FindAsync([supplierId], ct);
        if (sup is null) return Results.NotFound();
        var items = Csv.ToItems(Csv.Parse(csv ?? ""), out var error);
        if (error != null) return Problems.Bad(error);
        var skus = items.Select(i => i.Sku).ToList();
        var existing = await db.Variants.Where(v => skus.Contains(v.Sku)).Select(v => v.Sku).ToListAsync(ct);
        var rows = items.Select(i => new ImportPreviewRow(i.Sku, i.Name, i.CostCents, i.CostCents > 0 ? Sell(i.CostCents, sup.MarkupPercent) : 0, i.Stock, i.Size, i.Colour, i.Category,
            existing.Contains(i.Sku) ? "update stock" : "new draft", i.CostCents > 0 && i.Sku.Length >= 3 && i.Name.Length > 0)).ToList();
        cache.Set($"import:{user}:{supplierId}", (rows, items), TimeSpan.FromMinutes(30));
        return Results.Ok(new { rows });
    }

    public async Task<IResult> CommitAsync(int supplierId, string user, CancellationToken ct)
    {
        if (!cache.TryGetValue($"import:{user}:{supplierId}", out (List<ImportPreviewRow> rows, List<SupplierItem> items) data))
            return Problems.Bad("The preview expired. Upload the file again.", 409);
        var sup = await db.Suppliers.FindAsync([supplierId], ct);
        if (sup is null) return Results.NotFound();
        var (created, updated) = await UpsertAsync(sup, data.items.Where(i => i.CostCents > 0 && i.Sku.Length >= 3).ToList(), ct);
        sup.LastSyncAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        cache.Remove($"import:{user}:{supplierId}");
        return Results.Ok(new { created, updated });
    }

    /// <summary>Updates stock (and cost-based price unless an admin locked it); creates drafts for new SKUs.</summary>
    public async Task<(int created, int updated)> UpsertAsync(Supplier sup, List<SupplierItem> items, CancellationToken ct)
    {
        var skus = items.Select(i => i.Sku).ToList();
        var existing = await db.Variants.Where(v => skus.Contains(v.Sku)).ToDictionaryAsync(v => v.Sku, ct);
        var cats = await db.Categories.ToListAsync(ct);
        var fallbackCat = cats.OrderBy(c => c.SortOrder).First();
        int created = 0, updated = 0;
        foreach (var group in items.GroupBy(i => i.Name))
        {
            Product? draft = null;
            foreach (var i in group)
            {
                if (existing.TryGetValue(i.Sku, out var v))
                {
                    v.Stock = i.Stock;
                    v.CostCents = i.CostCents;
                    if (!v.PriceLocked) v.PriceCents = Sell(i.CostCents, sup.MarkupPercent);
                    updated++;
                    continue;
                }
                if (draft is null)
                {
                    var cat = cats.FirstOrDefault(c => c.Slug == i.Category || c.Name.Equals(i.Category, StringComparison.OrdinalIgnoreCase)) ?? fallbackCat;
                    draft = new Product
                    {
                        Name = i.Name, Slug = $"{AdminEndpoints.Slugify(i.Name)}-{Guid.NewGuid().ToString("N")[..5]}", Brand = sup.Name, CategoryId = cat.Id,
                        Department = Department.Unisex, Description = i.Description ?? "", Source = sup.Type, SupplierId = sup.Id, Status = ProductStatus.Draft, IsNew = true,
                        Images = i.ImageUrl is { Length: > 0 } img && img.StartsWith("https://") ? new List<string> { img } : new List<string>(),
                    };
                    db.Products.Add(draft);
                }
                draft.Variants.Add(new Variant { Sku = i.Sku, Size = i.Size, Colour = i.Colour, PriceCents = Sell(i.CostCents, sup.MarkupPercent), CostCents = i.CostCents, Stock = i.Stock });
                created++;
            }
        }
        return (created, updated);
    }
}

/// <summary>Scheduled + on-demand stock sync for dropship suppliers (plan 6.6).</summary>
public class SupplierSyncService(StoreDbContext db, IEnumerable<ISupplierConnector> connectors, ImportService imports, ILogger<SupplierSyncService> log)
{
    public async Task<object?> SyncAsync(int supplierId, CancellationToken ct)
    {
        var sup = await db.Suppliers.FindAsync([supplierId], ct);
        var connector = connectors.FirstOrDefault(c => c.Key == sup?.Connector);
        if (sup is null || connector is null) return null;
        var items = await connector.FetchAsync(sup, ct);
        // existing SKUs only: new products come in through a reviewed import, never straight from a feed
        var skus = items.Select(i => i.Sku).ToList();
        var known = await db.Variants.Where(v => skus.Contains(v.Sku)).Select(v => v.Sku).ToListAsync(ct);
        var (_, updated) = await imports.UpsertAsync(sup, items.Where(i => known.Contains(i.Sku) && i.CostCents > 0).ToList(), ct);
        sup.LastSyncAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        log.LogInformation("Synced {Supplier}: {Updated} variants", sup.Name, updated);
        return new { changed = updated, lastSyncAt = sup.LastSyncAt };
    }
}

public class SupplierSyncJob(IServiceScopeFactory scopes, IConfiguration cfg, ILogger<SupplierSyncJob> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(cfg.GetValue("Suppliers:SyncEveryHours", 6)));
        while (await timer.WaitForNextTickAsync(ct))
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<StoreDbContext>();
                var ids = await db.Suppliers.Where(s => s.Active && (s.Connector == "feed-url" || s.Connector == "dropshipzone-api")).Select(s => s.Id).ToListAsync(ct);
                foreach (var id in ids)
                    await scope.ServiceProvider.GetRequiredService<SupplierSyncService>().SyncAsync(id, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Supplier sync failed");
            }
        }
    }
}
