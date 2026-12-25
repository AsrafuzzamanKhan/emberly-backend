using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Store.Api.Auth;
using Store.Api.Data;
using Store.Api.Domain;
using Store.Api.Features.Checkout;

namespace Store.Api.Infrastructure;

// ---------------------------------------------------------------- email
public interface IEmailSender
{
    Task SendAsync(string to, string subject, string html, CancellationToken ct = default);
}

public class EmailSettings
{
    public string? ResendApiKey { get; set; }
    public string From { get; set; } = "Store <orders@example.com>";
    public string? OwnerEmail { get; set; }
}

/// <summary>Resend (https://resend.com) over HTTPS. Swap for SendGrid by implementing IEmailSender.</summary>
public class ResendEmailSender(HttpClient http, EmailSettings opt, ILogger<ResendEmailSender> log) : IEmailSender
{
    public async Task SendAsync(string to, string subject, string html, CancellationToken ct = default)
    {
        using var res = await http.PostAsJsonAsync("emails", new { from = opt.From, to = new[] { to }, subject, html }, ct);
        if (!res.IsSuccessStatusCode) log.LogError("Email '{Subject}' failed with {Status}", subject, res.StatusCode);
    }
}

/// <summary>Development fallback: logs the subject only (never addresses or bodies, plan 8.2 "log privacy").</summary>
public class LoggingEmailSender(ILogger<LoggingEmailSender> log) : IEmailSender
{
    public Task SendAsync(string to, string subject, string html, CancellationToken ct = default)
    {
        log.LogInformation("Email (not sent, no provider configured) to {To}: {Subject}", Redact.Email(to), subject);
        return Task.CompletedTask;
    }
}

public static class Redact
{
    public static string Email(string? e) => string.IsNullOrEmpty(e) || !e.Contains('@') ? "***" : $"{e[0]}***@{e.Split('@')[1]}";
}

public static class EmailTemplates
{
    private static string E(string s) => WebUtility.HtmlEncode(s);
    private static string Money(int c) => $"${c / 100m:0.00}";
    private static string Wrap(string title, string body) =>
        $"<div style=\"font-family:system-ui,sans-serif;max-width:560px;margin:auto;color:#1f1a1c\"><div style=\"height:6px;background:#7a1f3d\"></div><h1 style=\"font-size:22px\">{E(title)}</h1>{body}<p style=\"color:#776e72;font-size:12px\">You're receiving this because you placed an order. This is not a marketing email.</p></div>";

    public static string OrderConfirmed(Order o) => Wrap($"Thanks {o.CustomerName.Split(' ')[0]}, your order is confirmed",
        $"<p>Order <b>{E(o.OrderNumber)}</b></p><table style=\"width:100%;border-collapse:collapse\">" +
        string.Concat(o.Lines.Select(l => $"<tr><td style=\"padding:6px 0;border-bottom:1px solid #eee\">{E(l.ProductName)}<br><small>{E(l.Colour)} / {E(l.Size)} × {l.Quantity}</small></td><td style=\"text-align:right\">{Money(l.UnitPriceCents * l.Quantity)}</td></tr>")) +
        $"</table><p>Delivery ({E(o.ShippingMethod)}): {Money(o.ShippingCents)}<br>{(o.DiscountCents > 0 ? $"Discount: -{Money(o.DiscountCents)}<br>" : "")}<b>Total: {Money(o.TotalCents)}</b></p>" +
        $"<p>We'll email you an Australia Post tracking link when it ships.</p>");

    public static string OrderApproved(Order o) => Wrap("Good news: your order is approved",
        $"<p>Hi {E(o.CustomerName.Split(' ')[0])}, we've checked stock and approved order <b>{E(o.OrderNumber)}</b>. It's being packed now.</p>" +
        $"<p>We'll email you an Australia Post tracking link as soon as it ships.</p>");

    public static string OrderCancelled(Order o, string? reason, int refundCents) => Wrap("Your order has been cancelled",
        $"<p>Hi {E(o.CustomerName.Split(' ')[0])}, we're sorry: we couldn't fulfil order <b>{E(o.OrderNumber)}</b> and have cancelled it.</p>" +
        (string.IsNullOrWhiteSpace(reason) ? "" : $"<p><b>Reason:</b> {E(reason)}</p>") +
        (refundCents > 0 ? $"<p>A full refund of <b>{Money(refundCents)}</b> has been issued to your original payment method. It usually arrives in 5–10 business days.</p>" : "<p>You haven't been charged for this order.</p>") +
        "<p>Reply to this email if you have any questions.</p>");

    public static string Shipped(Order o, string tracking) => Wrap("Your order is on its way",
        $"<p>Order <b>{E(o.OrderNumber)}</b> has shipped with Australia Post.</p><p><a href=\"https://auspost.com.au/mypost/track/details/{Uri.EscapeDataString(tracking)}\">Track parcel {E(tracking)}</a></p>");

    public static string Refunded(Order o) => Wrap("Your refund is on its way",
        $"<p>We've refunded {Money(o.RefundedCents)} for order <b>{E(o.OrderNumber)}</b>. It usually reaches your account in 5–10 business days.</p>");

    public static string ConfirmEmail(string link) => Wrap("Confirm your email", $"<p><a href=\"{E(link)}\">Confirm my email address</a></p><p>The link expires in 24 hours.</p>");
    public static string ResetPassword(string link) => Wrap("Reset your password", $"<p><a href=\"{E(link)}\">Choose a new password</a></p><p>If you didn't ask for this, ignore this email.</p>");
}

// ---------------------------------------------------------------- SignalR
[Authorize(Policy = Policies.CanViewOrders)]
public class AdminHub : Hub { }

public class AdminNotifier(IHubContext<AdminHub> hub)
{
    public Task NewOrderAsync(Order o) =>
        hub.Clients.All.SendAsync("NewOrder", new { o.OrderNumber, o.TotalCents, o.CustomerName });
}

// ---------------------------------------------------------------- CSRF: origin check
/// <summary>
/// Cookie-authenticated state-changing requests must come from our own site (OWASP "verify origin").
/// Works with SameSite=Lax cookies as defence in depth. Stripe's webhook is exempt (it has its own signature).
/// </summary>
public class OriginCheckMiddleware(RequestDelegate next, IConfiguration cfg)
{
    private readonly HashSet<string> _allowed = (cfg.GetSection("Store:AllowedOrigins").Get<string[]>() ?? [])
        .Append(cfg["Store:SiteUrl"] ?? "").Where(s => s != "").Select(s => s.TrimEnd('/')).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public async Task InvokeAsync(HttpContext ctx)
    {
        var m = ctx.Request.Method;
        if (HttpMethods.IsGet(m) || HttpMethods.IsHead(m) || HttpMethods.IsOptions(m) || ctx.Request.Path.StartsWithSegments("/api/webhooks"))
        {
            await next(ctx);
            return;
        }
        var origin = ctx.Request.Headers.Origin.ToString();
        var site = ctx.Request.Headers["Sec-Fetch-Site"].ToString();
        var bad = (origin.Length > 0 && _allowed.Count > 0 && !_allowed.Contains(origin)) || site == "cross-site";
        if (bad)
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            await ctx.Response.WriteAsJsonAsync(new { title = "Request blocked: wrong origin", status = 403 });
            return;
        }
        await next(ctx);
    }
}

// ---------------------------------------------------------------- passwords
/// <summary>
/// Rejects passwords found in known breaches (NIST SP 800-63B-4) using the Have I Been Pwned range API.
/// Only the first 5 characters of the SHA-1 hash leave the server (k-anonymity). Fails open if HIBP is down.
/// </summary>
public class PwnedPasswordValidator(IHttpClientFactory http, ILogger<PwnedPasswordValidator> log) : IPasswordValidator<AppUser>
{
    public async Task<IdentityResult> ValidateAsync(UserManager<AppUser> manager, AppUser user, string? password)
    {
        if (string.IsNullOrEmpty(password)) return IdentityResult.Success;
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(password)));
        try
        {
            var client = http.CreateClient("hibp");
            var body = await client.GetStringAsync($"range/{hash[..5]}");
            var suffix = hash[5..];
            var found = body.Split('\n').Any(line => line.StartsWith(suffix, StringComparison.OrdinalIgnoreCase) && !line.TrimEnd().EndsWith(":0"));
            return found
                ? IdentityResult.Failed(new IdentityError { Code = "PwnedPassword", Description = "This password has appeared in a data breach. Choose another." })
                : IdentityResult.Success;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            log.LogWarning("Breached-password check unavailable; allowing password");
            return IdentityResult.Success;
        }
    }
}

// ---------------------------------------------------------------- background jobs
/// <summary>Backstop for Stripe's checkout.session.expired webhook: releases stock held by unpaid orders.</summary>
public class ReservationCleanupJob(IServiceScopeFactory scopes, ILogger<ReservationCleanupJob> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(ct))
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<StoreDbContext>();
                var now = DateTimeOffset.UtcNow;
                var stale = await db.Orders.Include(o => o.Lines).Include(o => o.History)
                    .Where(o => o.Status == OrderStatus.PendingPayment && o.ReservationExpiresAt < now).Take(50).ToListAsync(ct);
                foreach (var o in stale) await OrderStock.ReleaseAsync(db, o, "reservation-expiry", ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Reservation cleanup failed");
            }
        }
    }
}

/// <summary>Daily: low-stock email to the owner; purge old webhook ids (plan 8.2 "purge old carts and logs").</summary>
public class DailyJobs(IServiceScopeFactory scopes, ILogger<DailyJobs> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(24));
        do
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<StoreDbContext>();
                var email = scope.ServiceProvider.GetRequiredService<IEmailSender>();
                var opt = scope.ServiceProvider.GetRequiredService<EmailSettings>();
                var low = await db.Variants.Include(v => v.Product)
                    .Where(v => v.Active && v.Stock <= 3 && v.Product.Status == ProductStatus.Published && v.Product.Source != ProductSource.Dropship)
                    .OrderBy(v => v.Stock).Take(100).ToListAsync(ct);
                if (low.Count > 0 && !string.IsNullOrEmpty(opt.OwnerEmail))
                    await email.SendAsync(opt.OwnerEmail, $"{low.Count} items are low on stock",
                        "<ul>" + string.Concat(low.Select(v => $"<li>{WebUtility.HtmlEncode(v.Product.Name)} ({WebUtility.HtmlEncode(v.Sku)}): {v.Stock} left</li>")) + "</ul>", ct);

                var cutoff = DateTimeOffset.UtcNow.AddDays(-90);
                await db.ProcessedStripeEvents.Where(e => e.ProcessedAt < cutoff).ExecuteDeleteAsync(ct);
                var auditCutoff = DateTimeOffset.UtcNow.AddYears(-2);
                await db.AuditLogs.Where(a => a.At < auditCutoff).ExecuteDeleteAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Daily jobs failed");
            }
        } while (await timer.WaitForNextTickAsync(ct));
    }
}
