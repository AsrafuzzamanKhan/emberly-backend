using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Store.Api.Auth;
using Store.Api.Data;
using Store.Api.Domain;
using Store.Api.Features.Checkout;
using Store.Api.Features.Suppliers;
using Store.Api.Infrastructure;

namespace Store.Api.Features.Admin;

public record StatusBody(string Status, string? Note);
public record TrackingBody(string TrackingNumber, string? Carrier);
public record RefundBody(int AmountCents, string? Reason);
public record ProductBody(string? Name, string? Brand, string? Description, string? CategorySlug, string? Department, Dictionary<string, JsonElement>? Attributes,
    bool? HygieneFinalSale, bool? IsFestive, string? CountryOfOrigin, List<string>? Images);
public record VariantBody(string Sku, string Size, string Colour, string? ColourHex, int PriceCents, int Stock, int? WeightGrams);
public record VariantPriceBody(int? PriceCents, int? CompareAtCents, bool? Active);
public record StockBody(int Stock, string? Reason);
public record CategoryBody(string Name, string? Group, string? Image);
public record LockBody(bool Locked);
public record RolesBody(List<string> Roles);
public record CsvBody(string Csv);
public record DiscountBody(string Code, string Type, int Value, int MinSubtotalCents, DateTimeOffset? ExpiresAt);
public record DiscountToggle(bool Active);

public class CloudinarySettings
{
    public string? CloudName { get; set; }
    public string? ApiKey { get; set; }
    public string? ApiSecret { get; set; }
    public string Folder { get; set; } = "store/products";
}

/// <summary>Order status workflow (plan 6.3). Every change is logged with who and when.</summary>
public static class OrderWorkflow
{
    public static readonly Dictionary<OrderStatus, OrderStatus[]> Allowed = new()
    {
        [OrderStatus.PendingPayment] = [OrderStatus.Cancelled],
        [OrderStatus.Paid] = [OrderStatus.Packing, OrderStatus.Cancelled],
        [OrderStatus.Packing] = [OrderStatus.Shipped, OrderStatus.Cancelled],
        [OrderStatus.Shipped] = [OrderStatus.Delivered, OrderStatus.ReturnRequested],
        [OrderStatus.Delivered] = [OrderStatus.ReturnRequested],
        [OrderStatus.ReturnRequested] = [OrderStatus.Refunded, OrderStatus.PartiallyRefunded, OrderStatus.Delivered],
        [OrderStatus.PartiallyRefunded] = [OrderStatus.Refunded],
        [OrderStatus.Cancelled] = [],
        [OrderStatus.Refunded] = [],
    };

    public static bool CanMove(OrderStatus from, OrderStatus to) => Allowed.TryGetValue(from, out var next) && next.Contains(to);
}

/// <summary>Required legal fields before a product can be published (plan 9.2).</summary>
public static class PublishRules
{
    public static List<string> Missing(Product p, string categorySlug)
    {
        var missing = new List<string>();
        if (!p.Variants.Any(v => v.Active)) missing.Add("at least one active variant");
        if (p.Images.Count == 0) missing.Add("a photo");
        if (categorySlug == "beauty" && string.IsNullOrWhiteSpace(JsonAttr.GetString(p.Attributes, "ingredients"))) missing.Add("the ingredients list");
        if (categorySlug == "sunglasses" && !int.TryParse(JsonAttr.GetString(p.Attributes, "lensCategory"), out var lens) | lens is < 0 or > 4) missing.Add("the lens category (0–4)");
        if (categorySlug is not ("beauty" or "sunglasses") && string.IsNullOrWhiteSpace(JsonAttr.GetString(p.Attributes, "care"))) missing.Add("care instructions");
        return missing;
    }
}

public static partial class AdminEndpoints
{
    [GeneratedRegex("[^a-z0-9]+")] private static partial Regex NonSlug();
    public static string Slugify(string s) => NonSlug().Replace(s.ToLowerInvariant().Replace("&", "and"), "-").Trim('-');

    private static IQueryable<Order> OrdersWithAll(StoreDbContext db) =>
        db.Orders.Include(o => o.Lines).Include(o => o.History).Include(o => o.Shipments).AsSplitQuery();

    public static void MapAdmin(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/admin").WithTags("Admin");

        // ---------------- dashboard ----------------
        g.MapGet("/dashboard", async (StoreDbContext db, CancellationToken ct) =>
        {
            var since = DateTimeOffset.UtcNow.AddDays(-30);
            var paid = await db.Orders.AsNoTracking().Where(o => o.PlacedAt >= since && o.Status != OrderStatus.PendingPayment && o.Status != OrderStatus.Cancelled)
                .Select(o => new { o.PlacedAt, o.TotalCents, o.RefundedCents }).ToListAsync(ct);
            var byDay = Enumerable.Range(0, 14).Select(i => DateTime.UtcNow.Date.AddDays(-13 + i)).ToList();
            return Results.Ok(new
            {
                revenue30dCents = paid.Sum(o => o.TotalCents - o.RefundedCents),
                orders30d = paid.Count,
                toPack = await db.Orders.CountAsync(o => o.Status == OrderStatus.Paid || o.Status == OrderStatus.Packing, ct),
                returnsOpen = await db.Orders.CountAsync(o => o.Status == OrderStatus.ReturnRequested, ct),
                averageOrderCents = paid.Count > 0 ? (int)paid.Average(o => o.TotalCents) : 0,
                salesByDay = byDay.Select(d => new { date = d.ToString("yyyy-MM-dd"), cents = paid.Where(o => o.PlacedAt.UtcDateTime.Date == d).Sum(o => o.TotalCents - o.RefundedCents) }),
                lowStock = await db.Variants.AsNoTracking().Where(v => v.Active && v.Stock > 0 && v.Stock <= 3 && v.Product.Status == ProductStatus.Published)
                    .OrderBy(v => v.Stock).Take(8).Select(v => new { v.ProductId, name = v.Product.Name, sku = v.Sku, stock = v.Stock }).ToListAsync(ct),
                customers = await db.Users.CountAsync(u => !u.IsDeleted, ct),
            });
        }).RequireAuthorization(Policies.CanViewReports);

        // ---------------- orders ----------------
        g.MapGet("/orders", async (string? status, string? q, StoreDbContext db, CancellationToken ct) =>
        {
            var query = OrdersWithAll(db).AsNoTracking();
            if (status == "ToPack") query = query.Where(o => o.Status == OrderStatus.Paid || o.Status == OrderStatus.Packing);
            else if (Enum.TryParse<OrderStatus>(status, out var st)) query = query.Where(o => o.Status == st);
            if (!string.IsNullOrWhiteSpace(q))
            {
                var like = $"%{q.Trim()}%";
                query = query.Where(o => EF.Functions.ILike(o.OrderNumber, like) || EF.Functions.ILike(o.CustomerName, like) || EF.Functions.ILike(o.Email, like));
            }
            var total = await query.CountAsync(ct);
            var items = await query.OrderByDescending(o => o.PlacedAt).Take(100).ToListAsync(ct);
            var counts = await db.Orders.GroupBy(o => o.Status).Select(x => new { x.Key, n = x.Count() }).ToListAsync(ct);
            var dict = counts.ToDictionary(c => c.Key.ToString(), c => c.n);
            dict["All"] = counts.Sum(c => c.n);
            dict["ToPack"] = counts.Where(c => c.Key is OrderStatus.Paid or OrderStatus.Packing).Sum(c => c.n);
            return Results.Ok(new { items = items.Select(o => o.ToDto()), total, counts = dict });
        }).RequireAuthorization(Policies.CanViewOrders);

        g.MapGet("/orders/{id:int}", async (int id, StoreDbContext db, CancellationToken ct) =>
            await OrdersWithAll(db).AsNoTracking().FirstOrDefaultAsync(o => o.Id == id, ct) is { } o ? Results.Ok(o.ToDto()) : Results.NotFound())
            .RequireAuthorization(Policies.CanViewOrders);

        // Approve (Paid -> Packing) or reject (-> Cancelled) and the rest of the workflow. The customer is emailed about
        // approvals and rejections. Rejecting a paid order puts the stock back and refunds the full amount through Stripe.
        g.MapPost("/orders/{id:int}/status", async (int id, StatusBody body, HttpContext http, StoreDbContext db, IEmailSender email, StripeSettings stripe, CancellationToken ct) =>
        {
            var o = await OrdersWithAll(db).FirstOrDefaultAsync(x => x.Id == id, ct);
            if (o is null) return Results.NotFound();
            if (!Enum.TryParse<OrderStatus>(body.Status, out var to) || !OrderWorkflow.CanMove(o.Status, to))
                return Problems.Bad($"An order can't move from {o.Status} to {body.Status}.", 409);
            if (to is OrderStatus.Refunded or OrderStatus.PartiallyRefunded) return Problems.Bad("Use Refund; the status updates when Stripe confirms.", 409);
            var note = string.IsNullOrWhiteSpace(body.Note) ? null : body.Note.Trim()[..Math.Min(body.Note.Trim().Length, 500)];

            if (to == OrderStatus.Cancelled && o.Status == OrderStatus.PendingPayment)
            {
                await OrderStock.ReleaseAsync(db, o, http.User.Who(), ct);
                return Results.Ok(o.ToDto());
            }

            var refundCents = 0;
            if (to == OrderStatus.Cancelled)
            {
                // refund first: never cancel a paid order and keep the customer's money
                refundCents = o.TotalCents - o.RefundedCents;
                var realPayment = !string.IsNullOrEmpty(o.StripePaymentIntentId); // orders that never reached Stripe have nothing to refund
                if (refundCents > 0 && realPayment)
                {
                    if (string.IsNullOrEmpty(stripe.SecretKey)) return Problems.Bad("Stripe isn't configured, so this paid order can't be refunded. Add the Stripe keys first.", 503);
                    try
                    {
                        await new Stripe.RefundService().CreateAsync(new Stripe.RefundCreateOptions
                        {
                            PaymentIntent = o.StripePaymentIntentId,
                            Amount = refundCents,
                            Reason = "requested_by_customer",
                            Metadata = new Dictionary<string, string> { ["orderNumber"] = o.OrderNumber, ["by"] = http.User.Who(), ["reason"] = note ?? "Order rejected" },
                        }, new Stripe.RequestOptions { IdempotencyKey = $"reject-{o.OrderNumber}" }, ct);
                    }
                    catch (Stripe.StripeException ex)
                    {
                        return Problems.Bad($"Stripe refused the refund, so the order was not cancelled: {ex.StripeError?.Message ?? ex.Message}", 502);
                    }
                }
                var ids = o.Lines.Select(l => l.VariantId).ToList();
                foreach (var v in await db.Variants.Where(v => ids.Contains(v.Id)).ToListAsync(ct))
                    v.Stock += o.Lines.Where(l => l.VariantId == v.Id).Sum(l => l.Quantity);
            }

            o.Status = to;
            o.History.Add(new OrderStatusHistory
            {
                Status = to, ChangedBy = http.User.Who(),
                Note = to == OrderStatus.Cancelled && refundCents > 0 ? $"Rejected; full refund ${refundCents / 100m:0.00} issued. {note}".Trim() : note,
            });
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateConcurrencyException) { return Problems.Bad("Someone else just changed this order. Reload and try again.", 409); }

            if (to == OrderStatus.Packing)
                await email.SendAsync(o.Email, $"Order {o.OrderNumber} approved", EmailTemplates.OrderApproved(o), ct);
            else if (to == OrderStatus.Cancelled)
                await email.SendAsync(o.Email, $"Order {o.OrderNumber} cancelled", EmailTemplates.OrderCancelled(o, note, refundCents), ct);
            return Results.Ok(o.ToDto());
        }).RequireAuthorization(Policies.CanManageOrders);

        g.MapPost("/orders/{id:int}/tracking", async (int id, TrackingBody body, HttpContext http, StoreDbContext db, IEmailSender email, CancellationToken ct) =>
        {
            var tn = body.TrackingNumber?.Trim() ?? "";
            if (tn.Length < 8 || tn.Length > 40) return Problems.Bad("Enter the tracking number from MyPost Business.");
            var o = await OrdersWithAll(db).FirstOrDefaultAsync(x => x.Id == id, ct);
            if (o is null) return Results.NotFound();
            var shipment = o.Shipments.FirstOrDefault(s => !s.IsDropship && s.TrackingNumber == null) ?? o.Shipments.FirstOrDefault(s => s.TrackingNumber == null);
            if (shipment is null) o.Shipments.Add(shipment = new Shipment { SupplierId = o.Lines.First().SupplierId });
            shipment.TrackingNumber = tn;
            shipment.Carrier = body.Carrier ?? "Australia Post";
            shipment.ShippedAt = DateTimeOffset.UtcNow;
            if (o.Status is OrderStatus.Paid or OrderStatus.Packing)
            {
                o.Status = OrderStatus.Shipped;
                o.History.Add(new OrderStatusHistory { Status = OrderStatus.Shipped, ChangedBy = http.User.Who(), Note = $"Tracking {tn}" });
            }
            await db.SaveChangesAsync(ct);
            await email.SendAsync(o.Email, $"Order {o.OrderNumber} has shipped", EmailTemplates.Shipped(o, tn), ct);
            return Results.Ok(o.ToDto());
        }).RequireAuthorization(Policies.CanManageOrders);

        // Refund through Stripe; the order's refunded amount/status is set by the charge.refunded webhook.
        g.MapPost("/orders/{id:int}/refunds", async (int id, RefundBody body, HttpContext http, StoreDbContext db, CancellationToken ct) =>
        {
            var o = await OrdersWithAll(db).FirstOrDefaultAsync(x => x.Id == id, ct);
            if (o is null) return Results.NotFound();
            if (o.StripePaymentIntentId is null) return Problems.Bad("This order was never paid.", 409);
            var left = o.TotalCents - o.RefundedCents;
            if (body.AmountCents <= 0 || body.AmountCents > left) return Problems.Bad($"Refund must be between $0.01 and ${left / 100m:0.00}.");
            try
            {
                await new Stripe.RefundService().CreateAsync(new Stripe.RefundCreateOptions
                {
                    PaymentIntent = o.StripePaymentIntentId,
                    Amount = body.AmountCents,
                    Metadata = new Dictionary<string, string> { ["orderNumber"] = o.OrderNumber, ["by"] = http.User.Who(), ["reason"] = body.Reason ?? "" },
                }, new Stripe.RequestOptions { IdempotencyKey = $"refund-{o.OrderNumber}-{o.RefundedCents}-{body.AmountCents}" }, ct);
            }
            catch (Stripe.StripeException ex)
            {
                return Problems.Bad($"Stripe refused the refund: {ex.StripeError?.Message ?? ex.Message}", 502);
            }
            db.AuditLogs.Add(new AuditLog { User = http.User.Who(), Action = "Order.RefundRequested", Detail = $"{o.OrderNumber}: ${body.AmountCents / 100m:0.00} {body.Reason}", Ip = http.Connection.RemoteIpAddress?.ToString() });
            await db.SaveChangesAsync(ct);
            return Results.Ok(o.ToDto());
        }).RequireAuthorization(Policies.CanRefund);

        // ---------------- products ----------------
        g.MapGet("/products", async (string? q, string? status, StoreDbContext db, CancellationToken ct) =>
        {
            var query = db.Products.AsNoTracking().Include(p => p.Category).Include(p => p.Variants).AsSplitQuery();
            if (Enum.TryParse<ProductStatus>(status, out var st)) query = query.Where(p => p.Status == st);
            if (!string.IsNullOrWhiteSpace(q))
            {
                var like = $"%{q.Trim()}%";
                query = query.Where(p => EF.Functions.ILike(p.Name, like) || p.Variants.Any(v => EF.Functions.ILike(v.Sku, like)));
            }
            return (await query.OrderByDescending(p => p.CreatedAt).Take(500).ToListAsync(ct)).Select(p => p.ToDto(includeInactiveVariants: true));
        }).RequireAuthorization(Policies.CanManageProducts);

        g.MapGet("/products/{id:int}", async (int id, StoreDbContext db, CancellationToken ct) =>
            await db.Products.AsNoTracking().Include(p => p.Category).Include(p => p.Variants).FirstOrDefaultAsync(p => p.Id == id, ct) is { } p
                ? Results.Ok(p.ToDto(true)) : Results.NotFound())
            .RequireAuthorization(Policies.CanManageProducts);

        g.MapPost("/products", async (ProductBody body, StoreDbContext db, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.Name)) return Problems.Fields("Enter a product name.", new() { ["name"] = ["Enter a product name."] });
            var cat = await db.Categories.FirstOrDefaultAsync(c => c.Slug == body.CategorySlug, ct) ?? await db.Categories.OrderBy(c => c.Id).FirstAsync(ct);
            var own = await db.Suppliers.OrderBy(s => s.Id).FirstAsync(s => s.Type == ProductSource.Own, ct);
            var slug = Slugify(body.Name);
            if (await db.Products.AnyAsync(p => p.Slug == slug, ct)) slug = $"{slug}-{RandomNumberGenerator.GetInt32(1000, 9999)}";
            var p = new Product
            {
                Name = body.Name.Trim(), Slug = slug, Brand = body.Brand ?? "", Description = body.Description ?? "", CategoryId = cat.Id,
                Department = Enum.TryParse<Department>(body.Department, true, out var d) ? d : Department.Unisex,
                Attributes = JsonAttr.From(body.Attributes), HygieneFinalSale = body.HygieneFinalSale ?? false, IsFestive = body.IsFestive ?? false,
                CountryOfOrigin = body.CountryOfOrigin ?? "", Images = body.Images ?? new List<string>(), Source = ProductSource.Own, SupplierId = own.Id, IsNew = true,
                Status = ProductStatus.Draft,
            };
            db.Products.Add(p);
            await db.SaveChangesAsync(ct);
            p.Category = cat;
            return Results.Created($"/api/admin/products/{p.Id}", p.ToDto(true));
        }).RequireAuthorization(Policies.CanManageProducts);

        g.MapPut("/products/{id:int}", async (int id, ProductBody body, StoreDbContext db, CancellationToken ct) =>
        {
            var p = await db.Products.Include(x => x.Category).Include(x => x.Variants).FirstOrDefaultAsync(x => x.Id == id, ct);
            if (p is null) return Results.NotFound();
            if (body.Name is { Length: > 0 }) p.Name = body.Name.Trim();
            if (body.Brand != null) p.Brand = body.Brand;
            if (body.Description != null) p.Description = body.Description;
            if (body.CountryOfOrigin != null) p.CountryOfOrigin = body.CountryOfOrigin;
            if (body.Images != null) p.Images = body.Images.Where(u => u.StartsWith("https://")).Take(12).ToList();
            if (body.Attributes != null) p.Attributes = JsonAttr.From(body.Attributes);
            if (body.HygieneFinalSale is bool h) p.HygieneFinalSale = h;
            if (body.IsFestive is bool f) p.IsFestive = f;
            if (Enum.TryParse<Department>(body.Department, true, out var d)) p.Department = d;
            if (body.CategorySlug != null && await db.Categories.FirstOrDefaultAsync(c => c.Slug == body.CategorySlug, ct) is { } cat) { p.CategoryId = cat.Id; p.Category = cat; }
            if (p.Status == ProductStatus.Published && PublishRules.Missing(p, p.Category.Slug) is { Count: > 0 } missing)
                return Problems.Bad($"A live product needs {string.Join(", ", missing)}.");
            await db.SaveChangesAsync(ct);
            return Results.Ok(p.ToDto(true));
        }).RequireAuthorization(Policies.CanManageProducts);

        g.MapPost("/products/{id:int}/publish", async (int id, StoreDbContext db, CancellationToken ct) =>
        {
            var p = await db.Products.Include(x => x.Category).Include(x => x.Variants).FirstOrDefaultAsync(x => x.Id == id, ct);
            if (p is null) return Results.NotFound();
            var missing = PublishRules.Missing(p, p.Category.Slug);
            if (missing.Count > 0) return Problems.Bad($"Can't publish yet. Add {string.Join(", ", missing)}.");
            p.Status = ProductStatus.Published;
            await db.SaveChangesAsync(ct);
            return Results.Ok(p.ToDto(true));
        }).RequireAuthorization(Policies.CanManageProducts);

        // "Delete" archives: past orders keep their history (plan 2.2)
        g.MapPost("/products/{id:int}/archive", async (int id, StoreDbContext db, CancellationToken ct) =>
        {
            var p = await db.Products.Include(x => x.Category).Include(x => x.Variants).FirstOrDefaultAsync(x => x.Id == id, ct);
            if (p is null) return Results.NotFound();
            p.Status = ProductStatus.Archived;
            await db.SaveChangesAsync(ct);
            return Results.Ok(p.ToDto(true));
        }).RequireAuthorization(Policies.CanManageProducts);

        g.MapPost("/products/{id:int}/variants", async (int id, VariantBody body, StoreDbContext db, CancellationToken ct) =>
        {
            var p = await db.Products.Include(x => x.Category).Include(x => x.Variants).FirstOrDefaultAsync(x => x.Id == id, ct);
            if (p is null) return Results.NotFound();
            var sku = body.Sku?.Trim().ToUpperInvariant() ?? "";
            if (sku.Length < 3 || await db.Variants.AnyAsync(v => v.Sku == sku, ct)) return Problems.Bad("Enter a unique SKU.");
            if (body.PriceCents <= 0) return Problems.Bad("Enter a price above $0.");
            p.Variants.Add(new Variant
            {
                Sku = sku, Size = body.Size?.Trim() ?? "One size", Colour = body.Colour?.Trim() ?? "", ColourHex = body.ColourHex ?? "#999999",
                PriceCents = body.PriceCents, Stock = Math.Max(0, body.Stock), WeightGrams = body.WeightGrams ?? 300, PriceLocked = true,
            });
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/admin/products/{p.Id}", p.ToDto(true));
        }).RequireAuthorization(Policies.CanManageProducts);

        g.MapPut("/variants/{id:int}", async (int id, VariantPriceBody body, HttpContext http, StoreDbContext db, CancellationToken ct) =>
        {
            var v = await db.Variants.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (v is null) return Results.NotFound();
            if (body.PriceCents is int price && price != v.PriceCents)
            {
                if (price <= 0) return Problems.Bad("Enter a price above $0.");
                db.PriceHistory.Add(new PriceHistory { VariantId = v.Id, OldPriceCents = v.PriceCents, NewPriceCents = price, ChangedBy = http.User.Who() });
                v.PriceCents = price;
                v.PriceLocked = true;
            }
            v.CompareAtCents = body.CompareAtCents is > 0 ? body.CompareAtCents : null;
            if (body.Active is bool a) v.Active = a;
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateConcurrencyException) { return Problems.Bad("Someone else changed this variant. Reload and try again.", 409); }
            var p = await db.Products.AsNoTracking().Include(x => x.Category).Include(x => x.Variants).FirstAsync(x => x.Id == v.ProductId, ct);
            return Results.Ok(p.ToDto(true));
        }).RequireAuthorization(Policies.CanManagePrices);

        g.MapPut("/variants/{id:int}/stock", async (int id, StockBody body, StoreDbContext db, CancellationToken ct) =>
        {
            var v = await db.Variants.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (v is null) return Results.NotFound();
            v.Stock = Math.Max(0, body.Stock);
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateConcurrencyException) { return Problems.Bad("Stock changed (maybe a sale just happened). Reload and try again.", 409); }
            var p = await db.Products.AsNoTracking().Include(x => x.Category).Include(x => x.Variants).FirstAsync(x => x.Id == v.ProductId, ct);
            return Results.Ok(p.ToDto(true));
        }).RequireAuthorization(Policies.CanManageStock);

        // ---------------- categories ----------------
        g.MapGet("/categories", async (StoreDbContext db, CancellationToken ct) =>
            await db.Categories.AsNoTracking().Where(c => !c.IsArchived).OrderBy(c => c.SortOrder)
                .Select(c => new { c.Id, c.Slug, c.Name, c.Group, c.Image, productCount = db.Products.Count(p => p.CategoryId == c.Id && p.Status != ProductStatus.Archived) })
                .ToListAsync(ct))
            .RequireAuthorization(Policies.CanManageProducts);

        g.MapPost("/categories", async (CategoryBody body, StoreDbContext db, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.Name)) return Problems.Bad("Enter a category name.");
            var slug = Slugify(body.Name);
            if (await db.Categories.AnyAsync(c => c.Slug == slug, ct)) return Problems.Bad("A category with that name already exists.");
            var c = new Category { Name = body.Name.Trim(), Slug = slug, Group = body.Group ?? "Clothing", Image = body.Image ?? "", SortOrder = 100 };
            db.Categories.Add(c);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/categories", c.ToDto());
        }).RequireAuthorization(Policies.CanManageProducts);

        // ---------------- users ----------------
        g.MapGet("/users", async (string? q, StoreDbContext db, CancellationToken ct) =>
        {
            var query = db.Users.AsNoTracking().Where(u => !u.IsDeleted);
            if (!string.IsNullOrWhiteSpace(q))
            {
                var like = $"%{q.Trim()}%";
                query = query.Where(u => EF.Functions.ILike(u.Email!, like) || EF.Functions.ILike(u.FirstName, like) || EF.Functions.ILike(u.LastName, like));
            }
            var users = await query.OrderByDescending(u => u.CreatedAt).Take(200).ToListAsync(ct);
            var ids = users.Select(u => u.Id).ToList();
            var roles = await (from ur in db.UserRoles join r in db.Roles on ur.RoleId equals r.Id where ids.Contains(ur.UserId) select new { ur.UserId, r.Name }).ToListAsync(ct);
            var orderCounts = await db.Orders.Where(o => o.CustomerId != null && ids.Contains(o.CustomerId)).GroupBy(o => o.CustomerId!).Select(x => new { x.Key, n = x.Count() }).ToDictionaryAsync(x => x.Key, x => x.n, ct);
            return Results.Ok(users.Select(u => new
            {
                u.Id, u.Email, u.FirstName, u.LastName,
                roles = roles.Where(r => r.UserId == u.Id).Select(r => r.Name).ToList(),
                locked = u.LockoutEnd > DateTimeOffset.UtcNow, u.CreatedAt, u.MarketingOptIn, twoFactorEnabled = u.TwoFactorEnabled,
                orderCount = orderCounts.GetValueOrDefault(u.Id),
            }));
        }).RequireAuthorization(Policies.CanManageUsers);

        g.MapPut("/users/{id}/lock", async (string id, LockBody body, HttpContext http, UserManager<AppUser> um) =>
        {
            if (id == http.User.Id()) return Problems.Bad("You can't change your own account here.", 409);
            var u = await um.FindByIdAsync(id);
            if (u is null) return Results.NotFound();
            await um.SetLockoutEnabledAsync(u, true);
            await um.SetLockoutEndDateAsync(u, body.Locked ? DateTimeOffset.MaxValue : null);
            await um.UpdateSecurityStampAsync(u); // signs them out everywhere
            return Results.Ok(new { ok = true });
        }).RequireAuthorization(Policies.CanManageUsers);

        g.MapPut("/users/{id}/roles", async (string id, RolesBody body, HttpContext http, UserManager<AppUser> um) =>
        {
            if (id == http.User.Id()) return Problems.Bad("You can't change your own roles.", 409);
            var u = await um.FindByIdAsync(id);
            if (u is null) return Results.NotFound();
            var wanted = body.Roles.Where(r => Roles.All.Contains(r)).Distinct().ToList();
            if (wanted.Count == 0) wanted.Add(Roles.Customer);
            var current = await um.GetRolesAsync(u);
            await um.RemoveFromRolesAsync(u, current.Except(wanted));
            await um.AddToRolesAsync(u, wanted.Except(current));
            await um.UpdateSecurityStampAsync(u);
            return Results.Ok(new { ok = true });
        }).RequireAuthorization(Policies.SuperAdminOnly);

        // ---------------- suppliers & imports ----------------
        g.MapGet("/suppliers", async (StoreDbContext db, CancellationToken ct) =>
            await db.Suppliers.AsNoTracking().OrderBy(s => s.Id).Select(s => new
            {
                s.Id, s.Name, type = s.Type.ToString().ToLower(), s.ContactEmail, s.Connector, s.MarkupPercent, s.LastSyncAt, s.Active,
                productCount = db.Products.Count(p => p.SupplierId == s.Id),
            }).ToListAsync(ct))
            .RequireAuthorization(Policies.CanManageSuppliers);

        g.MapPost("/suppliers/{id:int}/imports/preview", async (int id, CsvBody body, HttpContext http, ImportService imports, CancellationToken ct) =>
            await imports.PreviewAsync(id, body.Csv, http.User.Who(), ct))
            .RequireAuthorization(Policies.CanManageSuppliers);

        g.MapPost("/suppliers/{id:int}/imports/commit", async (int id, HttpContext http, ImportService imports, CancellationToken ct) =>
            await imports.CommitAsync(id, http.User.Who(), ct))
            .RequireAuthorization(Policies.CanManageSuppliers);

        g.MapPost("/suppliers/{id:int}/sync", async (int id, SupplierSyncService sync, CancellationToken ct) =>
        {
            var r = await sync.SyncAsync(id, ct);
            return r is null ? Problems.Bad("This supplier has no feed or API connection set up.") : Results.Ok(r);
        }).RequireAuthorization(Policies.CanManageSuppliers);

        // ---------------- discounts ----------------
        g.MapGet("/discounts", async (StoreDbContext db, CancellationToken ct) =>
            (await db.Discounts.AsNoTracking().OrderBy(d => d.Id).ToListAsync(ct)).Select(d => new
            {
                d.Id, d.Code, type = d.Type switch { DiscountType.Percent => "percent", DiscountType.Fixed => "fixed", _ => "free_shipping" },
                d.Value, d.MinSubtotalCents, d.Active, d.ExpiresAt, d.UsageCount,
            }))
            .RequireAuthorization(Policies.CanManagePrices);

        g.MapPost("/discounts", async (DiscountBody body, StoreDbContext db, CancellationToken ct) =>
        {
            var code = body.Code?.Trim().ToUpperInvariant() ?? "";
            if (!Regex.IsMatch(code, "^[A-Z0-9]{3,20}$")) return Problems.Bad("Codes are 3–20 letters or numbers.");
            if (await db.Discounts.AnyAsync(d => d.Code == code, ct)) return Problems.Bad("That code already exists.");
            var type = body.Type switch { "fixed" => DiscountType.Fixed, "free_shipping" => DiscountType.FreeShipping, _ => DiscountType.Percent };
            if (type == DiscountType.Percent && body.Value is < 1 or > 90) return Problems.Bad("Percent discounts must be between 1 and 90.");
            var d = new Discount { Code = code, Type = type, Value = body.Value, MinSubtotalCents = Math.Max(0, body.MinSubtotalCents), ExpiresAt = body.ExpiresAt };
            db.Discounts.Add(d);
            await db.SaveChangesAsync(ct);
            return Results.Created("/api/admin/discounts", new { d.Id, d.Code });
        }).RequireAuthorization(Policies.CanManagePrices);

        g.MapPut("/discounts/{id:int}", async (int id, DiscountToggle body, StoreDbContext db, CancellationToken ct) =>
        {
            var d = await db.Discounts.FindAsync([id], ct);
            if (d is null) return Results.NotFound();
            d.Active = body.Active;
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { d.Id, d.Active });
        }).RequireAuthorization(Policies.CanManagePrices);

        // ---------------- audit ----------------
        g.MapGet("/audit", async (StoreDbContext db, CancellationToken ct) =>
            await db.AuditLogs.AsNoTracking().OrderByDescending(a => a.At).Take(200)
                .Select(a => new { a.Id, a.At, a.User, a.Action, a.Detail, ip = a.Ip }).ToListAsync(ct))
            .RequireAuthorization(Policies.SuperAdminOnly);

        // ---------------- media: signed Cloudinary upload ----------------
        g.MapGet("/media/signature", (CloudinarySettings c) =>
        {
            if (string.IsNullOrEmpty(c.CloudName) || string.IsNullOrEmpty(c.ApiKey) || string.IsNullOrEmpty(c.ApiSecret))
                return Problems.Bad("Photo uploads need Cloudinary keys in the API settings.", 503);
            var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            // Cloudinary signature: SHA-1 of the sorted params + API secret
            var toSign = $"folder={c.Folder}&timestamp={ts}{c.ApiSecret}";
            var sig = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(toSign))).ToLowerInvariant();
            return Results.Ok(new { cloudName = c.CloudName, apiKey = c.ApiKey, timestamp = ts, signature = sig, folder = c.Folder });
        }).RequireAuthorization(Policies.CanManageProducts);
    }
}
