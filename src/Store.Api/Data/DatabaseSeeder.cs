using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Store.Api.Domain;

namespace Store.Api.Data;

/// <summary>
/// Creates roles, the owner account and (optionally) the starter catalogue from Data/Seed/seed.json.
/// Config:
///   Seed:Catalogue   true  -> load sample categories/products/variants/suppliers/discount codes into an empty database
///   Seed:AdminEmail / Seed:AdminPassword -> first SuperAdmin (must set up 2FA at first sign in)
/// </summary>
public static class DatabaseSeeder
{
    public static async Task RunAsync(IServiceProvider sp, IConfiguration cfg, ILogger log)
    {
        var db = sp.GetRequiredService<StoreDbContext>();
        var roles = sp.GetRequiredService<RoleManager<IdentityRole>>();
        var users = sp.GetRequiredService<UserManager<AppUser>>();

        if (cfg.GetValue("Database:MigrateOnStartup", true))
        {
            if (db.Database.GetMigrations().Any()) await db.Database.MigrateAsync();
            else await db.Database.EnsureCreatedAsync(); // before your first `dotnet ef migrations add Initial`
        }

        foreach (var r in Roles.All)
            if (!await roles.RoleExistsAsync(r)) await roles.CreateAsync(new IdentityRole(r));

        var adminEmail = cfg["Seed:AdminEmail"];
        var adminPassword = cfg["Seed:AdminPassword"];
        if (!string.IsNullOrWhiteSpace(adminEmail) && !string.IsNullOrWhiteSpace(adminPassword) && await users.FindByEmailAsync(adminEmail) is null)
        {
            var admin = new AppUser { UserName = adminEmail, Email = adminEmail, EmailConfirmed = true, FirstName = "Store", LastName = "Owner" };
            var res = await users.CreateAsync(admin, adminPassword);
            if (res.Succeeded) await users.AddToRolesAsync(admin, [Roles.SuperAdmin]);
            else log.LogWarning("Could not create seed admin: {Errors}", string.Join(", ", res.Errors.Select(e => e.Description)));
        }

        if (!cfg.GetValue("Seed:Catalogue", false) || await db.Products.AnyAsync()) return;

        var path = Path.Combine(AppContext.BaseDirectory, "Data", "Seed", "seed.json");
        if (!File.Exists(path)) { log.LogWarning("Seed file not found at {Path}", path); return; }
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        var root = doc.RootElement;
        log.LogInformation("Seeding starter catalogue from {Path}", path);

        foreach (var c in root.GetProperty("categories").EnumerateArray())
            db.Categories.Add(new Category { Slug = S(c, "slug"), Name = S(c, "name"), Group = S(c, "group"), Image = S(c, "image"), SortOrder = c.GetProperty("id").GetInt32() });
        foreach (var s in root.GetProperty("suppliers").EnumerateArray())
            db.Suppliers.Add(new Supplier { Name = S(s, "name"), Type = Src(S(s, "type")), ContactEmail = S(s, "contactEmail"), Connector = S(s, "connector"), MarkupPercent = s.GetProperty("markupPercent").GetDecimal() });
        await db.SaveChangesAsync();

        var cats = await db.Categories.ToDictionaryAsync(c => c.Slug);
        var sups = await db.Suppliers.OrderBy(s => s.Id).ToListAsync();
        foreach (var p in root.GetProperty("products").EnumerateArray())
        {
            var product = new Product
            {
                Slug = S(p, "slug"), Name = S(p, "name"), Brand = S(p, "brand"), CategoryId = cats[S(p, "categorySlug")].Id,
                Department = Enum.Parse<Department>(S(p, "department"), true), Description = S(p, "description"),
                Images = p.GetProperty("images").EnumerateArray().Select(i => i.GetString()!).ToList(),
                Attributes = JsonDocument.Parse(p.GetProperty("attributes").GetRawText()),
                CountryOfOrigin = S(p, "countryOfOrigin"), IsNew = p.GetProperty("isNew").GetBoolean(), IsBestSeller = p.GetProperty("isBestSeller").GetBoolean(),
                IsFestive = p.GetProperty("isFestive").GetBoolean(), HygieneFinalSale = p.GetProperty("hygieneFinalSale").GetBoolean(),
                Source = Src(S(p, "source")), SupplierId = sups[p.GetProperty("supplierId").GetInt32() - 1].Id, Status = ProductStatus.Published,
                Rating = p.GetProperty("rating").GetDecimal(), ReviewCount = p.GetProperty("reviewCount").GetInt32(), CreatedAt = p.GetProperty("createdAt").GetDateTimeOffset(),
                Variants = p.GetProperty("variants").EnumerateArray().Select(v => new Variant
                {
                    Sku = S(v, "sku"), Size = S(v, "size"), Colour = S(v, "colour"), ColourHex = S(v, "colourHex"), PriceCents = v.GetProperty("priceCents").GetInt32(),
                    CompareAtCents = v.GetProperty("compareAtCents").ValueKind == JsonValueKind.Number ? v.GetProperty("compareAtCents").GetInt32() : null,
                    Stock = v.GetProperty("stock").GetInt32(), WeightGrams = v.GetProperty("weightGrams").GetInt32(), Active = true,
                }).ToList(),
            };
            db.Products.Add(product);
        }
        foreach (var d in root.GetProperty("discounts").EnumerateArray())
            db.Discounts.Add(new Discount
            {
                Code = S(d, "code"), Type = S(d, "type") switch { "percent" => DiscountType.Percent, "fixed" => DiscountType.Fixed, _ => DiscountType.FreeShipping },
                Value = d.GetProperty("value").GetInt32(), MinSubtotalCents = d.GetProperty("minSubtotalCents").GetInt32(), Active = d.GetProperty("active").GetBoolean(),
                ExpiresAt = d.GetProperty("expiresAt").ValueKind == JsonValueKind.String ? d.GetProperty("expiresAt").GetDateTimeOffset() : null,
            });
        await db.SaveChangesAsync();
    }

    private static string S(JsonElement e, string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    private static int I(JsonElement e, string p) => e.GetProperty(p).GetInt32();
    private static ProductSource Src(string s) => Enum.Parse<ProductSource>(s, true);
}
