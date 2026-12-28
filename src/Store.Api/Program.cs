using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Azure.Identity;
using Azure.Monitor.OpenTelemetry.AspNetCore;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Store.Api.Auth;
using Store.Api.Data;
using Store.Api.Domain;
using Store.Api.Features;
using Store.Api.Features.Admin;
using Store.Api.Features.Catalog;
using Store.Api.Features.Checkout;
using Store.Api.Features.Shipping;
using Store.Api.Features.Suppliers;
using Store.Api.Infrastructure;

var builder = WebApplication.CreateBuilder(args);
var cfg = builder.Configuration;

// ---------- secrets: Azure Key Vault via managed identity (nothing in code or images) ----------
if (cfg["KeyVault:Uri"] is { Length: > 0 } vault)
    cfg.AddAzureKeyVault(new Uri(vault), new DefaultAzureCredential());

// ---------- monitoring ----------
if (!string.IsNullOrEmpty(cfg["APPLICATIONINSIGHTS_CONNECTION_STRING"]))
    builder.Services.AddOpenTelemetry().UseAzureMonitor();

// ---------- data protection keys (also encrypt phone/address fields: losing these keys = losing that data) ----------
var dp = builder.Services.AddDataProtection().SetApplicationName("store");
if (cfg["DataProtection:BlobUri"] is { Length: > 0 } blob && cfg["DataProtection:KeyVaultKeyId"] is { Length: > 0 } kvKey)
    dp.PersistKeysToAzureBlobStorage(new Uri(blob), new DefaultAzureCredential()).ProtectKeysWithAzureKeyVault(new Uri(kvKey), new DefaultAzureCredential());
else if (cfg.GetValue("DataProtection:UseDatabase", false))
{
    // Hosts without a persistent disk: keys live in PostgreSQL, encrypted with a certificate that is kept outside the database.
    var pfx = cfg["DataProtection:CertificateBase64"];
    if (string.IsNullOrWhiteSpace(pfx))
        throw new InvalidOperationException("DataProtection:UseDatabase needs DataProtection:CertificateBase64 (a base64 PFX), otherwise the keys would sit unencrypted beside the data they protect.");
    dp.PersistKeysToDbContext<StoreDbContext>()
      .ProtectKeysWithCertificate(X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(pfx), cfg["DataProtection:CertificatePassword"]));
}
else
    dp.PersistKeysToFileSystem(new DirectoryInfo(cfg["DataProtection:KeysPath"] is { Length: > 0 } keysPath ? keysPath : Path.Combine(builder.Environment.ContentRootPath, "keys")));

// ---------- database ----------
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<AuditInterceptor>();
builder.Services.AddDbContext<StoreDbContext>((sp, o) =>
    o.UseNpgsql(cfg.GetConnectionString("Store"), npg => npg.EnableRetryOnFailure(3))
     .AddInterceptors(sp.GetRequiredService<AuditInterceptor>()));

// ---------- identity (plan 8.1: change the defaults) ----------
builder.Services.AddIdentity<AppUser, IdentityRole>(o =>
    {
        o.Password.RequiredLength = 15;            // NIST SP 800-63B-4: length over complexity rules
        o.Password.RequireDigit = false;
        o.Password.RequireLowercase = false;
        o.Password.RequireUppercase = false;
        o.Password.RequireNonAlphanumeric = false;
        o.Password.RequiredUniqueChars = 4;
        o.SignIn.RequireConfirmedEmail = true;
        o.User.RequireUniqueEmail = true;
        o.Lockout.MaxFailedAccessAttempts = 5;
        o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
        o.Lockout.AllowedForNewUsers = true;
    })
    .AddEntityFrameworkStores<StoreDbContext>()
    .AddDefaultTokenProviders()
    .AddPasswordValidator<PwnedPasswordValidator>();

builder.Services.ConfigureApplicationCookie(o =>
{
    o.Cookie.Name = "store_auth";
    o.Cookie.HttpOnly = true;
    o.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
    o.Cookie.SameSite = SameSiteMode.Lax;
    o.ExpireTimeSpan = TimeSpan.FromDays(14);
    o.SlidingExpiration = true;
    // API: answer 401/403 instead of redirecting to a login page
    o.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = 401; return Task.CompletedTask; };
    o.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = 403; return Task.CompletedTask; };
});
builder.Services.Configure<SecurityStampValidatorOptions>(o => o.ValidationInterval = TimeSpan.FromMinutes(5));

var auth = builder.Services.AddAuthentication();
if (cfg["Authentication:Google:ClientId"] is { Length: > 0 } googleId)
    auth.AddGoogle(o =>
    {
        o.ClientId = googleId;
        o.ClientSecret = cfg["Authentication:Google:ClientSecret"]!;
        o.CallbackPath = "/api/auth/signin-google"; // reaches the API through the website's /api proxy
        o.SignInScheme = IdentityConstants.ExternalScheme;
    });
builder.Services.AddAuthorization(o => Policies.Add(o, Policies.StaffMfaRequired(cfg)));

// ---------- rate limiting (plan 8.1) ----------
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    string Ip(HttpContext c) => c.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    o.AddPolicy("auth", c => RateLimitPartition.GetFixedWindowLimiter(Ip(c), _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
    o.AddPolicy("checkout", c => RateLimitPartition.GetFixedWindowLimiter(Ip(c), _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1) }));
});

// ---------- app services ----------
builder.Services.AddMemoryCache();
builder.Services.AddProblemDetails();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.Never);
builder.Services.AddSignalR();
builder.Services.AddHealthChecks().AddDbContextCheck<StoreDbContext>();

var stripe = cfg.GetSection("Stripe").Get<StripeSettings>() ?? new();
Stripe.StripeConfiguration.ApiKey = stripe.SecretKey;
builder.Services.AddSingleton(stripe);
builder.Services.AddSingleton(cfg.GetSection("Shipping").Get<ShippingOptions>() ?? new());
builder.Services.AddSingleton(cfg.GetSection("Email").Get<EmailSettings>() ?? new());
builder.Services.AddSingleton(cfg.GetSection("Cloudinary").Get<CloudinarySettings>() ?? new());
builder.Services.AddSingleton(cfg.GetSection("Dropshipzone").Get<DropshipzoneOptions>() ?? new());

builder.Services.AddHttpClient("hibp", c => { c.BaseAddress = new Uri("https://api.pwnedpasswords.com/"); c.Timeout = TimeSpan.FromSeconds(3); c.DefaultRequestHeaders.Add("Add-Padding", "true"); });
builder.Services.AddHttpClient("suppliers", c => c.Timeout = TimeSpan.FromSeconds(60));

if (!string.IsNullOrEmpty(cfg["Shipping:AusPostApiKey"]))
    builder.Services.AddHttpClient<IShippingProvider, AusPostPacProvider>(c =>
    {
        c.BaseAddress = new Uri("https://digitalapi.auspost.com.au/");
        c.DefaultRequestHeaders.Add("AUTH-KEY", cfg["Shipping:AusPostApiKey"]);
        c.Timeout = TimeSpan.FromSeconds(5);
    });
else
    builder.Services.AddSingleton<IShippingProvider, FlatRateShippingProvider>();

if (!string.IsNullOrEmpty(cfg["Email:ResendApiKey"]))
    builder.Services.AddHttpClient<IEmailSender, ResendEmailSender>(c =>
    {
        c.BaseAddress = new Uri("https://api.resend.com/");
        c.DefaultRequestHeaders.Authorization = new("Bearer", cfg["Email:ResendApiKey"]);
    });
else
    builder.Services.AddSingleton<IEmailSender, LoggingEmailSender>();

builder.Services.AddScoped<CatalogService>();
builder.Services.AddScoped<PricingService>();
builder.Services.AddScoped<CheckoutService>();
builder.Services.AddScoped<OrderPayments>();
builder.Services.AddScoped<StripeWebhookHandler>();
builder.Services.AddScoped<ImportService>();
builder.Services.AddScoped<SupplierSyncService>();
builder.Services.AddScoped<ISupplierConnector, FeedUrlConnector>();
builder.Services.AddScoped<ISupplierConnector, DropshipzoneConnector>();
builder.Services.AddSingleton<AdminNotifier>();
builder.Services.AddHostedService<ReservationCleanupJob>();
builder.Services.AddHostedService<DailyJobs>();
builder.Services.AddHostedService<SupplierSyncJob>();

// behind Azure Container Apps ingress + the Next.js /api proxy
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
    var hosts = cfg.GetSection("Store:AllowedHosts").Get<string[]>();
    if (hosts is { Length: > 0 }) o.AllowedHosts = hosts;
});

var app = builder.Build();

app.UseForwardedHeaders();
app.UseExceptionHandler();
app.UseStatusCodePages();
if (!app.Environment.IsDevelopment()) app.UseHsts();
app.Use(async (ctx, next) =>
{
    var h = ctx.Response.Headers;
    h.XContentTypeOptions = "nosniff";
    h.XFrameOptions = "DENY";
    h["Referrer-Policy"] = "no-referrer";
    h.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'";
    await next();
});
app.UseMiddleware<OriginCheckMiddleware>();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapHealthChecks("/healthz").AllowAnonymous();
app.MapCatalog();
app.MapStorefront();
app.MapAuth();
app.MapAdmin();
app.MapHub<AdminHub>("/hubs/admin");

using (var scope = app.Services.CreateScope())
{
    var log = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Seed");
    await DatabaseSeeder.RunAsync(scope.ServiceProvider, cfg, log);
}

app.Run();

public partial class Program { } // for WebApplicationFactory in tests
