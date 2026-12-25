using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Store.Api.Auth;
using Store.Api.Data;
using Store.Api.Domain;
using Store.Api.Features.Checkout;
using Store.Api.Features.Shipping;

namespace Store.Api.Features;

public record CartRequest(List<CartItemDto> Items);
public record DiscountRequest(string Code, int SubtotalCents);
public record QuoteRequest(string Postcode, List<CartItemDto> Items);
public record NewsletterRequest(string Email, bool Consent);
public record ReturnRequestBody(string Reason, List<int> VariantIds);
public record ProfileBody(string? FirstName, string? LastName, string? Phone, AddressDto? Address);
public record MarketingBody(bool OptIn);

public static class StoreEndpoints
{
    public static void MapStorefront(this IEndpointRouteBuilder app)
    {
        var pub = app.MapGroup("/api").AllowAnonymous().WithTags("Public");
        // The bag and checkout need a signed-in customer (adding to the bag asks the shopper to sign in first).
        var cart = app.MapGroup("/api").RequireAuthorization(Policies.Customer).WithTags("Cart and checkout");

        cart.MapPost("/cart/validate", async (CartRequest req, PricingService pricing, CancellationToken ct) =>
        {
            var priced = await pricing.PriceAsync(req.Items, ct);
            return Results.Ok(new
            {
                lines = priced.Lines.Select(l => new { variantId = l.Variant.Id, priceCents = l.Variant.PriceCents, stock = l.Variant.Stock, quantity = l.Quantity }),
                subtotalCents = priced.SubtotalCents,
                problems = priced.Problems,
            });
        });

        cart.MapPost("/cart/discount", async (DiscountRequest req, PricingService pricing, CancellationToken ct) =>
        {
            var r = await pricing.ApplyDiscountAsync(req.Code, req.SubtotalCents, ct);
            return r.Error != null ? Problems.Bad(r.Error) : Results.Ok(new { code = r.Discount!.Code, discountCents = r.DiscountCents, freeShipping = r.FreeShipping });
        }).RequireRateLimiting("checkout");

        cart.MapPost("/shipping/quote", async (QuoteRequest req, PricingService pricing, IShippingProvider shipping, CancellationToken ct) =>
        {
            if (req.Postcode is null || req.Postcode.Length != 4 || !req.Postcode.All(char.IsDigit)) return Problems.Bad("Enter a 4-digit Australian postcode.");
            var priced = await pricing.PriceAsync(req.Items, ct);
            var parcel = ParcelPacker.Pack(priced.Lines.Select(l => (l.Variant, l.Quantity)));
            return Results.Ok(await shipping.QuoteAsync(req.Postcode, parcel, priced.SubtotalCents, ct));
        });

        cart.MapPost("/checkout/session", (CheckoutRequest req, HttpContext http, CheckoutService svc, CancellationToken ct) => svc.CreateSessionAsync(req, http, ct))
            .RequireRateLimiting("checkout");

        // Order summary for the confirmation page: only the signed-in customer who placed it (anyone else gets 404).
        // If Stripe's webhook hasn't arrived yet, ask Stripe directly so the order (and its email) still confirm.
        cart.MapGet("/checkout/result", async (string order, HttpContext http, StoreDbContext db, StripeSettings stripe, OrderPayments payments, ILoggerFactory lf, CancellationToken ct) =>
        {
            var uid = http.User.Id();
            var o = await db.Orders.Include(x => x.Lines).Include(x => x.History).Include(x => x.Shipments).AsSplitQuery()
                .FirstOrDefaultAsync(x => x.OrderNumber == order && x.CustomerId == uid, ct);
            if (o is null) return Results.NotFound();
            if (o.Status == OrderStatus.PendingPayment && o.StripeSessionId is { } sid && !string.IsNullOrEmpty(stripe.SecretKey))
            {
                try
                {
                    var s = await new Stripe.Checkout.SessionService().GetAsync(sid, cancellationToken: ct);
                    if (s.PaymentStatus == "paid" && !await payments.MarkPaidAsync(o, s.AmountTotal, s.PaymentIntentId, "checkout-return", ct))
                        o = await db.Orders.AsNoTracking().Include(x => x.Lines).Include(x => x.History).Include(x => x.Shipments).AsSplitQuery().FirstAsync(x => x.Id == o.Id, ct);
                }
                catch (Stripe.StripeException ex)
                {
                    lf.CreateLogger("Checkout").LogWarning(ex, "Couldn't check Stripe session for {Order}", o.OrderNumber);
                }
            }
            return Results.Ok(o.ToDto());
        });

        pub.MapPost("/webhooks/stripe", (HttpRequest req, StripeWebhookHandler h, CancellationToken ct) => h.HandleAsync(req, ct));

        pub.MapPost("/newsletter", async (NewsletterRequest req, HttpContext http, StoreDbContext db) =>
        {
            if (string.IsNullOrWhiteSpace(req.Email) || !req.Email.Contains('@')) return Problems.Bad("Enter a valid email address.");
            if (!req.Consent) return Problems.Bad("Tick the box to agree to receive emails.");
            db.MarketingConsents.Add(new MarketingConsent { Email = req.Email.Trim().ToLowerInvariant(), OptIn = true, Source = "newsletter", IpAddress = http.Connection.RemoteIpAddress?.ToString() });
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true });
        }).RequireRateLimiting("checkout");

        // ---------------- customer (own data only) ----------------
        var me = app.MapGroup("/api").RequireAuthorization(Policies.Customer).WithTags("Customer");

        me.MapGet("/orders", async (HttpContext http, StoreDbContext db, CancellationToken ct) =>
        {
            var uid = http.User.Id();
            return (await db.Orders.AsNoTracking().Include(o => o.Lines).Include(o => o.History).Include(o => o.Shipments)
                .Where(o => o.CustomerId == uid).OrderByDescending(o => o.PlacedAt).Take(100).ToListAsync(ct)).Select(o => o.ToDto());
        });

        me.MapGet("/orders/{orderNumber}", async (string orderNumber, HttpContext http, StoreDbContext db, CancellationToken ct) =>
        {
            var uid = http.User.Id();
            var o = await db.Orders.AsNoTracking().Include(x => x.Lines).Include(x => x.History).Include(x => x.Shipments)
                .FirstOrDefaultAsync(x => x.OrderNumber == orderNumber && x.CustomerId == uid, ct);
            return o is null ? Results.NotFound() : Results.Ok(o.ToDto()); // someone else's order -> 404, never 403
        });

        me.MapPost("/orders/{orderNumber}/returns", async (string orderNumber, ReturnRequestBody body, HttpContext http, StoreDbContext db, CancellationToken ct) =>
        {
            var uid = http.User.Id();
            var o = await db.Orders.Include(x => x.Lines).Include(x => x.History).Include(x => x.Shipments)
                .FirstOrDefaultAsync(x => x.OrderNumber == orderNumber && x.CustomerId == uid, ct);
            if (o is null) return Results.NotFound();
            if (o.Status is not (OrderStatus.Delivered or OrderStatus.Shipped)) return Problems.Bad("Returns can be requested once your order has been delivered.", 409);
            var lines = o.Lines.Where(l => body.VariantIds.Contains(l.VariantId)).ToList();
            if (lines.Count == 0) return Problems.Bad("Choose at least one item to return.");
            var hygiene = lines.FirstOrDefault(l => l.HygieneFinalSale);
            if (body.Reason == "change-of-mind" && hygiene != null)
                return Problems.Bad($"{hygiene.ProductName} is a hygiene item and can't be returned for change of mind. Faulty items can always be returned.");
            db.ReturnRequests.Add(new ReturnRequest { OrderId = o.Id, Reason = body.Reason, VariantIds = lines.Select(l => l.VariantId).ToList() });
            o.Status = OrderStatus.ReturnRequested;
            o.History.Add(new OrderStatusHistory { Status = OrderStatus.ReturnRequested, ChangedBy = http.User.Who(), Note = $"Reason: {body.Reason}" });
            await db.SaveChangesAsync(ct);
            return Results.Ok(o.ToDto());
        });

        me.MapGet("/account/profile", async (HttpContext http, UserManager<AppUser> um, StoreDbContext db, CancellationToken ct) =>
        {
            var u = await um.GetUserAsync(http.User);
            if (u is null) return Results.Unauthorized();
            var a = await db.SavedAddresses.AsNoTracking().Where(x => x.UserId == u.Id).OrderByDescending(x => x.IsDefault).FirstOrDefaultAsync(ct);
            return Results.Ok(new
            {
                u.Id, u.Email, u.FirstName, u.LastName, phone = u.Phone ?? "", u.MarketingOptIn,
                address = a is null ? null : new AddressDto(a.Line1, a.Line2, a.Suburb, a.State, a.Postcode),
            });
        });

        me.MapPut("/account/profile", async (ProfileBody body, HttpContext http, UserManager<AppUser> um, StoreDbContext db, CancellationToken ct) =>
        {
            var u = await um.GetUserAsync(http.User);
            if (u is null) return Results.Unauthorized();
            u.FirstName = body.FirstName?.Trim() ?? u.FirstName;
            u.LastName = body.LastName?.Trim() ?? u.LastName;
            u.Phone = string.IsNullOrWhiteSpace(body.Phone) ? null : body.Phone.Trim();
            await um.UpdateAsync(u);
            if (body.Address is { } a && !string.IsNullOrWhiteSpace(a.Line1))
            {
                var saved = await db.SavedAddresses.FirstOrDefaultAsync(x => x.UserId == u.Id && x.IsDefault, ct);
                if (saved is null) db.SavedAddresses.Add(saved = new SavedAddress { UserId = u.Id, IsDefault = true });
                saved.Line1 = a.Line1.Trim(); saved.Line2 = a.Line2; saved.Suburb = a.Suburb; saved.State = a.State; saved.Postcode = a.Postcode;
                await db.SaveChangesAsync(ct);
            }
            return Results.Ok(new { ok = true });
        });

        me.MapPut("/account/marketing", async (MarketingBody body, HttpContext http, UserManager<AppUser> um, StoreDbContext db) =>
        {
            var u = await um.GetUserAsync(http.User);
            if (u is null) return Results.Unauthorized();
            u.MarketingOptIn = body.OptIn;
            db.MarketingConsents.Add(new MarketingConsent { Email = u.Email!, OptIn = body.OptIn, Source = "account", IpAddress = http.Connection.RemoteIpAddress?.ToString() });
            await um.UpdateAsync(u);
            await db.SaveChangesAsync();
            return Results.Ok(new { marketingOptIn = u.MarketingOptIn });
        });

        me.MapGet("/account/export", async (HttpContext http, UserManager<AppUser> um, StoreDbContext db, CancellationToken ct) =>
        {
            var u = await um.GetUserAsync(http.User);
            if (u is null) return Results.Unauthorized();
            var data = new
            {
                exportedAt = DateTimeOffset.UtcNow,
                profile = new { u.Email, u.FirstName, u.LastName, u.Phone, u.MarketingOptIn, u.CreatedAt },
                addresses = await db.SavedAddresses.AsNoTracking().Where(a => a.UserId == u.Id).Select(a => new { a.Line1, a.Line2, a.Suburb, a.State, a.Postcode }).ToListAsync(ct),
                orders = (await db.Orders.AsNoTracking().Include(o => o.Lines).Include(o => o.History).Include(o => o.Shipments).Where(o => o.CustomerId == u.Id).ToListAsync(ct)).Select(o => o.ToDto()),
                marketingConsents = await db.MarketingConsents.AsNoTracking().Where(c => c.Email == u.Email).Select(c => new { c.OptIn, c.Source, c.At }).ToListAsync(ct),
                logins = await um.GetLoginsAsync(u),
            };
            return Results.File(JsonSerializer.SerializeToUtf8Bytes(data, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }), "application/json", "my-data.json");
        });

        // Delete and anonymise: orders are kept (tax records) without name, email, phone or street (plan 8.2).
        me.MapPost("/account/delete", async (HttpContext http, UserManager<AppUser> um, SignInManager<AppUser> sm, StoreDbContext db, CancellationToken ct) =>
        {
            var u = await um.GetUserAsync(http.User);
            if (u is null) return Results.Unauthorized();
            var roles = await um.GetRolesAsync(u);
            if (roles.Contains(Roles.SuperAdmin)) return Problems.Bad("The owner account can't be deleted here.", 409);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            foreach (var o in await db.Orders.Where(o => o.CustomerId == u.Id).ToListAsync(ct))
            {
                o.CustomerId = null; o.CustomerName = "Deleted customer"; o.Email = $"deleted+{o.Id}@invalid"; o.Phone = null; o.ShipLine1 = "[removed]"; o.ShipLine2 = null;
            }
            db.SavedAddresses.RemoveRange(db.SavedAddresses.Where(a => a.UserId == u.Id));
            await db.MarketingConsents.Where(c => c.Email == u.Email).ExecuteDeleteAsync(ct);
            await db.SaveChangesAsync(ct);
            await um.DeleteAsync(u);
            await tx.CommitAsync(ct);
            await sm.SignOutAsync();
            return Results.Ok(new { ok = true });
        });
    }
}
