using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Store.Api.Data;
using Store.Api.Domain;
using Store.Api.Features.Shipping;
using Store.Api.Infrastructure;
using Stripe.Checkout;

namespace Store.Api.Features.Checkout;

public class StripeSettings
{
    public string? SecretKey { get; set; }
    /// <summary>pk_test_… / pk_live_…: safe to send to the browser, which needs it to show the card form.</summary>
    public string? PublishableKey { get; set; }
    public string? WebhookSecret { get; set; }
}

public record PricedLine(Product Product, Variant Variant, int Quantity);
public record PricedCart(List<PricedLine> Lines, int SubtotalCents, List<string> Problems);
public record DiscountResult(Discount? Discount, int DiscountCents, bool FreeShipping, string? Error);

/// <summary>Prices always come from the database, never from the browser (plan 8.2 "price tampering").</summary>
public class PricingService(StoreDbContext db)
{
    public async Task<PricedCart> PriceAsync(IEnumerable<CartItemDto> items, CancellationToken ct, bool track = false)
    {
        var wanted = (items ?? []).GroupBy(i => i.VariantId).Select(g => (id: g.Key, qty: Math.Clamp(g.Sum(x => x.Quantity), 1, 10))).Take(50).ToList();
        var ids = wanted.Select(w => w.id).ToList();
        var q = db.Variants.Include(v => v.Product).ThenInclude(p => p.Supplier).Where(v => ids.Contains(v.Id));
        var variants = await (track ? q : q.AsNoTracking()).ToDictionaryAsync(v => v.Id, ct);

        var lines = new List<PricedLine>();
        var problems = new List<string>();
        foreach (var (id, qty) in wanted)
        {
            if (!variants.TryGetValue(id, out var v) || !v.Active || v.Product.Status != ProductStatus.Published)
            {
                problems.Add("An item in your bag is no longer available.");
                continue;
            }
            if (v.Stock < qty) problems.Add($"Only {v.Stock} left of {v.Product.Name} ({v.Colour}, {v.Size}).");
            var take = Math.Min(qty, v.Stock);
            if (take > 0) lines.Add(new PricedLine(v.Product, v, take));
        }
        return new PricedCart(lines, lines.Sum(l => l.Variant.PriceCents * l.Quantity), problems);
    }

    public async Task<DiscountResult> ApplyDiscountAsync(string? code, int subtotalCents, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(code)) return new(null, 0, false, null);
        var norm = code.Trim().ToUpperInvariant();
        var now = DateTimeOffset.UtcNow;
        var d = await db.Discounts.FirstOrDefaultAsync(x => x.Code == norm && x.Active && (x.ExpiresAt == null || x.ExpiresAt > now), ct);
        if (d is null) return new(null, 0, false, "That code isn't valid or has expired.");
        if (subtotalCents < d.MinSubtotalCents) return new(null, 0, false, $"This code needs a minimum spend of ${d.MinSubtotalCents / 100m:0.00}.");
        var cents = d.Type switch
        {
            DiscountType.Percent => (int)Math.Round(subtotalCents * d.Value / 100m),
            DiscountType.Fixed => Math.Min(subtotalCents, d.Value),
            _ => 0,
        };
        return new(d, cents, d.Type == DiscountType.FreeShipping, null);
    }
}

public record CheckoutRequest(string Email, string? Phone, string FirstName, string LastName, AddressDto Address, List<CartItemDto> Items, string ShippingCode, string? DiscountCode, bool MarketingOptIn);

public partial class CheckoutService(
    StoreDbContext db, PricingService pricing, IShippingProvider shipping, StripeSettings stripe, IConfiguration cfg,
    ILogger<CheckoutService> log)
{
    private static readonly string[] States = ["ACT", "NSW", "NT", "QLD", "SA", "TAS", "VIC", "WA"];

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")] private static partial Regex EmailRx();
    [GeneratedRegex(@"^\d{4}$")] private static partial Regex PostcodeRx();

    public static Dictionary<string, string[]> Validate(CheckoutRequest r)
    {
        var e = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(r.Email) || !EmailRx().IsMatch(r.Email.Trim())) e["email"] = ["Enter a valid email address."];
        if (string.IsNullOrWhiteSpace(r.FirstName)) e["firstName"] = ["Enter your first name."];
        if (string.IsNullOrWhiteSpace(r.LastName)) e["lastName"] = ["Enter your last name."];
        if (string.IsNullOrWhiteSpace(r.Address?.Line1)) e["line1"] = ["Enter your street address."];
        if (string.IsNullOrWhiteSpace(r.Address?.Suburb)) e["suburb"] = ["Enter your suburb."];
        if (!States.Contains(r.Address?.State)) e["state"] = ["Choose a state."];
        if (r.Address?.Postcode is null || !PostcodeRx().IsMatch(r.Address.Postcode)) e["postcode"] = ["Enter a 4-digit postcode."];
        return e;
    }

    /// <summary>
    /// Reserves stock (decrements it, protected by optimistic concurrency) and creates a PendingPayment order,
    /// then an embedded Stripe Checkout session: the card form is shown on our checkout page, but card details
    /// go straight to Stripe in its own frame and never touch this server. The order only becomes Paid once
    /// Stripe confirms it (webhook, or the confirmation page asking Stripe directly).
    /// </summary>
    public async Task<IResult> CreateSessionAsync(CheckoutRequest r, HttpContext http, CancellationToken ct)
    {
        var userId = http.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId is null) return Problems.Bad("Sign in to check out.", 401);
        var errors = Validate(r);
        if (errors.Count > 0) return Problems.Fields("Check the highlighted fields.", errors);
        if (string.IsNullOrEmpty(stripe.SecretKey) || string.IsNullOrEmpty(stripe.PublishableKey))
            return Problems.Bad("Payments are temporarily unavailable. Please try again shortly.", 503);

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var priced = await pricing.PriceAsync(r.Items, ct, track: true);
            if (priced.Lines.Count == 0) return Problems.Bad("Your bag is empty.");
            if (priced.Problems.Count > 0) return Problems.Bad(priced.Problems[0], 409);

            var disc = await pricing.ApplyDiscountAsync(r.DiscountCode, priced.SubtotalCents, ct);
            if (disc.Error != null) return Problems.Bad(disc.Error);
            var parcel = ParcelPacker.Pack(priced.Lines.Select(l => (l.Variant, l.Quantity)));
            var options = await shipping.QuoteAsync(r.Address.Postcode, parcel, priced.SubtotalCents, ct);
            var ship = options.FirstOrDefault(o => o.Code == r.ShippingCode);
            if (ship is null) return Problems.Bad("Choose a delivery option.");
            var shippingCents = disc.FreeShipping ? 0 : ship.Cents;
            var total = priced.SubtotalCents - disc.DiscountCents + shippingCents;
            var minutes = cfg.GetValue("Store:StockReservationMinutes", 30);

            var order = new Order
            {
                OrderNumber = NewOrderNumber(),
                CustomerId = userId,
                CustomerName = $"{r.FirstName.Trim()} {r.LastName.Trim()}",
                Email = r.Email.Trim().ToLowerInvariant(),
                Phone = string.IsNullOrWhiteSpace(r.Phone) ? null : r.Phone.Trim(),
                ShipLine1 = r.Address.Line1.Trim(), ShipLine2 = r.Address.Line2?.Trim(), ShipSuburb = r.Address.Suburb.Trim(),
                ShipState = r.Address.State, ShipPostcode = r.Address.Postcode,
                SubtotalCents = priced.SubtotalCents, DiscountCents = disc.DiscountCents, DiscountCode = disc.Discount?.Code,
                ShippingCents = shippingCents, ShippingMethod = ship.Name, ShippingCode = ship.Code, TotalCents = total,
                GstCents = cfg.GetValue("Store:GstRegistered", false) ? (int)Math.Round(total / 11m) : 0,
                MarketingOptIn = r.MarketingOptIn,
                ReservationExpiresAt = DateTimeOffset.UtcNow.AddMinutes(minutes + 5),
                History = [new OrderStatusHistory { Status = OrderStatus.PendingPayment, ChangedBy = "checkout" }],
            };
            foreach (var l in priced.Lines)
            {
                l.Variant.Stock -= l.Quantity; // reservation; restored if payment expires or is cancelled
                order.Lines.Add(new OrderLine
                {
                    ProductId = l.Product.Id, VariantId = l.Variant.Id, ProductName = l.Product.Name, Sku = l.Variant.Sku, Size = l.Variant.Size,
                    Colour = l.Variant.Colour, Image = l.Product.Images.FirstOrDefault() ?? "", UnitPriceCents = l.Variant.PriceCents, Quantity = l.Quantity,
                    Source = l.Product.Source, SupplierId = l.Product.SupplierId, SupplierName = l.Product.Supplier.Name, HygieneFinalSale = l.Product.HygieneFinalSale,
                });
            }
            db.Orders.Add(order);
            if (r.MarketingOptIn)
                db.MarketingConsents.Add(new MarketingConsent { Email = order.Email, OptIn = true, Source = "checkout", IpAddress = http.Connection.RemoteIpAddress?.ToString() });

            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                // someone else bought the same variant at the same moment: re-read stock and try again
                db.ChangeTracker.Clear();
                continue;
            }

            try
            {
                var session = await CreateStripeSessionAsync(order, http, ct);
                order.StripeSessionId = session.Id;
                await db.SaveChangesAsync(ct);
                return Results.Ok(new { clientSecret = session.ClientSecret, publishableKey = stripe.PublishableKey, orderNumber = order.OrderNumber, totalCents = order.TotalCents });
            }
            catch (Stripe.StripeException ex)
            {
                log.LogError(ex, "Stripe session creation failed for {Order}", order.OrderNumber);
                await OrderStock.ReleaseAsync(db, order, "stripe-error", ct);
                return Problems.Bad("Couldn't start payment. Try again in a moment.", 502);
            }
        }
        return Problems.Bad("Stock changed while you were checking out. Review your bag and try again.", 409);
    }

    private async Task<Session> CreateStripeSessionAsync(Order o, HttpContext http, CancellationToken ct)
    {
        var site = cfg["Store:SiteUrl"]?.TrimEnd('/') ?? $"{http.Request.Scheme}://{http.Request.Host}";
        var lineItems = o.Lines.Select(l => new SessionLineItemOptions
        {
            Quantity = l.Quantity,
            PriceData = new SessionLineItemPriceDataOptions
            {
                Currency = "aud",
                UnitAmount = l.UnitPriceCents,
                ProductData = new SessionLineItemPriceDataProductDataOptions
                {
                    Name = l.ProductName,
                    Description = $"{l.Colour} / {l.Size}",
                    Images = string.IsNullOrEmpty(l.Image) ? null : new List<string> { l.Image },
                },
            },
        }).ToList();
        if (o.ShippingCents > 0)
            lineItems.Add(new SessionLineItemOptions
            {
                Quantity = 1,
                PriceData = new SessionLineItemPriceDataOptions { Currency = "aud", UnitAmount = o.ShippingCents, ProductData = new SessionLineItemPriceDataProductDataOptions { Name = $"Delivery: {o.ShippingMethod}" } },
            });

        var opts = new SessionCreateOptions
        {
            Mode = "payment",
            UiMode = "embedded_page", // card form rendered inside our checkout page (Stripe-hosted iframe)
            CustomerEmail = o.Email,
            ClientReferenceId = o.OrderNumber,
            LineItems = lineItems,
            ReturnUrl = $"{site}/checkout/success?order={o.OrderNumber}",
            ExpiresAt = DateTime.UtcNow.AddMinutes(31), // Stripe minimum is 30 minutes
            Metadata = new Dictionary<string, string> { ["orderId"] = o.Id.ToString(), ["orderNumber"] = o.OrderNumber },
            PaymentIntentData = new SessionPaymentIntentDataOptions
            {
                Metadata = new Dictionary<string, string> { ["orderNumber"] = o.OrderNumber },
                Description = $"Order {o.OrderNumber}",
            },
        };

        if (o.DiscountCents > 0)
        {
            // one-off coupon so Stripe's total matches ours exactly
            var coupon = await new Stripe.CouponService().CreateAsync(new Stripe.CouponCreateOptions
            {
                AmountOff = o.DiscountCents, Currency = "aud", Duration = "once", MaxRedemptions = 1, Name = o.DiscountCode ?? "Discount",
            }, cancellationToken: ct);
            opts.Discounts = [new SessionDiscountOptions { Coupon = coupon.Id }];
        }

        return await new SessionService().CreateAsync(opts, new Stripe.RequestOptions { IdempotencyKey = $"checkout-{o.OrderNumber}" }, ct);
    }

    internal static string NewOrderNumber()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // no 0/O/1/I
        Span<char> c = stackalloc char[8];
        for (var i = 0; i < c.Length; i++) c[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        return $"RC-{new string(c)}";
    }
}

public static class OrderStock
{
    /// <summary>Puts reserved stock back and cancels an unpaid order.</summary>
    public static async Task ReleaseAsync(StoreDbContext db, Order order, string by, CancellationToken ct)
    {
        if (order.Status != OrderStatus.PendingPayment) return;
        var ids = order.Lines.Select(l => l.VariantId).ToList();
        var variants = await db.Variants.Where(v => ids.Contains(v.Id)).ToDictionaryAsync(v => v.Id, ct);
        foreach (var l in order.Lines)
            if (variants.TryGetValue(l.VariantId, out var v)) v.Stock += l.Quantity;
        order.Status = OrderStatus.Cancelled;
        order.History.Add(new OrderStatusHistory { Status = OrderStatus.Cancelled, ChangedBy = by, Note = "Payment not completed; stock released" });
        await db.SaveChangesAsync(ct);
    }
}

/// <summary>
/// Turns a PendingPayment order into Paid once Stripe says the money is in. Called from the webhook and from the
/// confirmation page (which asks Stripe directly, so orders still confirm if a webhook is slow or not forwarded locally).
/// Safe to call twice at once: the order row version makes the second save fail, and only the winner sends the email.
/// </summary>
public class OrderPayments(StoreDbContext db, IEmailSender email, AdminNotifier notifier, ILogger<OrderPayments> log)
{
    public Task<Order?> LoadBySessionAsync(string sessionId, CancellationToken ct) =>
        db.Orders.Include(o => o.Lines).Include(o => o.History).Include(o => o.Shipments).AsSplitQuery()
            .FirstOrDefaultAsync(o => o.StripeSessionId == sessionId, ct);

    public async Task<bool> MarkPaidAsync(Order o, long? amountTotal, string? paymentIntentId, string by, CancellationToken ct)
    {
        if (o.Status != OrderStatus.PendingPayment && o.Status != OrderStatus.Cancelled) return false;
        // only resurrect orders the system cancelled (payment timed out); never one staff cancelled on purpose
        if (o.Status == OrderStatus.Cancelled && o.History.Any(h => h.Status == OrderStatus.Cancelled && h.ChangedBy is not ("stripe-webhook" or "reservation-expiry" or "stripe-error")))
            return false;

        if (o.Status == OrderStatus.Cancelled)
        {
            // paid after the reservation expired: take the stock again
            var ids = o.Lines.Select(l => l.VariantId).ToList();
            foreach (var v in await db.Variants.Where(v => ids.Contains(v.Id)).ToListAsync(ct))
                v.Stock = Math.Max(0, v.Stock - o.Lines.Where(l => l.VariantId == v.Id).Sum(l => l.Quantity));
        }
        if (amountTotal is long paid && paid != o.TotalCents)
            log.LogError("Amount mismatch on {Order}: Stripe {Paid} vs order {Total}", o.OrderNumber, paid, o.TotalCents);

        o.Status = OrderStatus.Paid;
        o.PaidAt = DateTimeOffset.UtcNow;
        o.StripePaymentIntentId = paymentIntentId;
        o.History.Add(new OrderStatusHistory { Status = OrderStatus.Paid, ChangedBy = by, Note = "Payment confirmed by Stripe. Waiting for approval." });

        // one shipment per source: our stock, or each dropship supplier (plan 6.3)
        foreach (var grp in o.Lines.GroupBy(l => l.Source == ProductSource.Dropship ? l.SupplierId : 0))
            o.Shipments.Add(new Shipment { SupplierId = grp.First().SupplierId, IsDropship = grp.Key != 0 });

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear(); // someone else (webhook or confirmation page) got there first
            return false;
        }

        if (o.DiscountCode != null)
            await db.Discounts.Where(d => d.Code == o.DiscountCode).ExecuteUpdateAsync(u => u.SetProperty(d => d.UsageCount, d => d.UsageCount + 1), ct);
        await notifier.NewOrderAsync(o);
        await email.SendAsync(o.Email, $"Order {o.OrderNumber} confirmed", EmailTemplates.OrderConfirmed(o), ct);
        return true;
    }
}

/// <summary>Stripe webhooks are the main source of truth for payment status (plan 6.2).</summary>
public class StripeWebhookHandler(StoreDbContext db, StripeSettings stripe, IEmailSender email, OrderPayments payments, ILogger<StripeWebhookHandler> log)
{
    public async Task<IResult> HandleAsync(HttpRequest req, CancellationToken ct)
    {
        string json;
        using (var reader = new StreamReader(req.Body)) json = await reader.ReadToEndAsync(ct);
        Stripe.Event ev;
        try
        {
            ev = Stripe.EventUtility.ConstructEvent(json, req.Headers["Stripe-Signature"], stripe.WebhookSecret, throwOnApiVersionMismatch: false);
        }
        catch (Stripe.StripeException)
        {
            return Results.BadRequest(); // bad signature: ignore
        }

        if (await db.ProcessedStripeEvents.AnyAsync(e => e.Id == ev.Id, ct)) return Results.Ok(); // duplicate delivery

        switch (ev.Type)
        {
            case "checkout.session.completed":
            case "checkout.session.async_payment_succeeded":
                if (ev.Data.Object is Session s && s.PaymentStatus == "paid")
                {
                    var o = await payments.LoadBySessionAsync(s.Id, ct);
                    if (o is null) log.LogWarning("Paid session {Session} has no order", s.Id);
                    else await payments.MarkPaidAsync(o, s.AmountTotal, s.PaymentIntentId, "stripe-webhook", ct);
                }
                break;
            case "checkout.session.expired":
            case "checkout.session.async_payment_failed":
                if (ev.Data.Object is Session x)
                {
                    var o = await payments.LoadBySessionAsync(x.Id, ct);
                    if (o != null) await OrderStock.ReleaseAsync(db, o, "stripe-webhook", ct);
                }
                break;
            case "charge.refunded":
                if (ev.Data.Object is Stripe.Charge ch) await ApplyRefundAsync(ch, ct);
                break;
        }

        db.ProcessedStripeEvents.Add(new ProcessedStripeEvent { Id = ev.Id, Type = ev.Type });
        await db.SaveChangesAsync(ct);
        return Results.Ok();
    }

    private async Task ApplyRefundAsync(Stripe.Charge ch, CancellationToken ct)
    {
        var o = await db.Orders.Include(x => x.History).FirstOrDefaultAsync(x => x.StripePaymentIntentId == ch.PaymentIntentId, ct);
        if (o is null) return;
        o.RefundedCents = (int)ch.AmountRefunded;
        // a rejected (cancelled) order keeps its status; the customer already got the cancellation email saying a refund is coming
        if (o.Status == OrderStatus.Cancelled) { await db.SaveChangesAsync(ct); return; }
        var status = o.RefundedCents >= o.TotalCents ? OrderStatus.Refunded : OrderStatus.PartiallyRefunded;
        if (o.Status != status)
        {
            o.Status = status;
            o.History.Add(new OrderStatusHistory { Status = status, ChangedBy = "stripe-webhook", Note = $"Refunded ${o.RefundedCents / 100m:0.00}" });
        }
        await db.SaveChangesAsync(ct);
        await email.SendAsync(o.Email, $"Refund for order {o.OrderNumber}", EmailTemplates.Refunded(o), ct);
    }
}
