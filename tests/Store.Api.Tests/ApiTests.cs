using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Store.Api.Domain;
using Testcontainers.PostgreSql;
using Xunit;

namespace Store.Api.Tests;

/// <summary>Runs the real API against a throwaway PostgreSQL in Docker (Testcontainers).</summary>
public class ApiFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _db = new PostgreSqlBuilder("postgres:17-alpine").Build();
    public WebApplicationFactory<Program> Factory { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _db.StartAsync();
        Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Testing");
            b.UseSetting("ConnectionStrings:Store", _db.GetConnectionString());
            b.UseSetting("Seed:Catalogue", "true");
            b.UseSetting("Store:SiteUrl", "http://localhost");
            b.UseSetting("DataProtection:KeysPath", Path.Combine(Path.GetTempPath(), "store-test-keys"));
        });
    }

    public const string CustomerEmail = "tester@example.com";
    public const string CustomerPassword = "a long test password for customers";

    /// <summary>A client signed in as a confirmed customer (cookies are kept by the test client).</summary>
    public async Task<HttpClient> CustomerClientAsync()
    {
        using (var scope = Factory.Services.CreateScope())
        {
            var um = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            if (await um.FindByEmailAsync(CustomerEmail) is null)
            {
                var u = new AppUser { UserName = CustomerEmail, Email = CustomerEmail, EmailConfirmed = true, FirstName = "Test", LastName = "Customer" };
                // bypass the breached-password HTTP check by creating without a password, then adding one through the hasher
                await um.CreateAsync(u);
                u.PasswordHash = um.PasswordHasher.HashPassword(u, CustomerPassword);
                await um.UpdateAsync(u);
                await um.AddToRoleAsync(u, Roles.Customer);
            }
        }
        // HTTPS: outside Development the sign-in cookie is Secure, so a plain-http client would drop it
        var client = Factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var res = await client.PostAsJsonAsync("/api/auth/login", new { email = CustomerEmail, password = CustomerPassword });
        res.EnsureSuccessStatusCode();
        return client;
    }

    public async Task DisposeAsync()
    {
        await Factory.DisposeAsync();
        await _db.DisposeAsync();
    }
}

public class ApiTests(ApiFixture fx) : IClassFixture<ApiFixture>
{
    [Fact]
    public async Task Catalogue_is_public_and_seeded()
    {
        var page = await fx.Factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/products?category=sarees");
        Assert.True(page.GetProperty("total").GetInt32() > 0);
        Assert.All(page.GetProperty("items").EnumerateArray(), p => Assert.Equal("sarees", p.GetProperty("categorySlug").GetString()));
    }

    [Fact]
    public async Task Full_text_search_finds_products()
    {
        var page = await fx.Factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/products?q=silk");
        Assert.True(page.GetProperty("total").GetInt32() > 0);
    }

    [Theory]
    [InlineData("/api/admin/orders")]
    [InlineData("/api/admin/products")]
    [InlineData("/api/orders")]
    [InlineData("/api/account/export")]
    public async Task Private_endpoints_need_sign_in(string url)
    {
        var res = await fx.Factory.CreateClient().GetAsync(url);
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task Cart_prices_come_from_the_database()
    {
        var client = await fx.CustomerClientAsync();
        var page = await client.GetFromJsonAsync<JsonElement>("/api/products?category=t-shirts");
        var v = page.GetProperty("items")[0].GetProperty("variants").EnumerateArray().First(x => x.GetProperty("stock").GetInt32() > 0);
        var res = await client.PostAsJsonAsync("/api/cart/validate", new { items = new[] { new { variantId = v.GetProperty("id").GetInt32(), quantity = 1, priceCents = 1 } } });
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(v.GetProperty("priceCents").GetInt32(), body.GetProperty("subtotalCents").GetInt32());
    }

    [Theory]
    [InlineData("/api/cart/validate")]
    [InlineData("/api/shipping/quote")]
    [InlineData("/api/checkout/session")]
    public async Task Bag_and_checkout_need_sign_in(string url)
    {
        var res = await fx.Factory.CreateClient().PostAsJsonAsync(url, new { items = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task Customers_are_refused_on_the_admin_sign_in()
    {
        await fx.CustomerClientAsync(); // makes sure the account exists
        var client = fx.Factory.CreateClient();
        var res = await client.PostAsJsonAsync("/api/auth/login", new { email = ApiFixture.CustomerEmail, password = ApiFixture.CustomerPassword, portal = "admin" });
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        var me = await client.GetFromJsonAsync<JsonElement>("/api/auth/me");
        Assert.Equal(JsonValueKind.Null, me.GetProperty("user").ValueKind); // no session left behind
    }

    private const string AdminEmail = "owner@example.com";
    private const string AdminPassword = "a long test password for the owner";

    private static async Task<(HttpClient Client, JsonElement Login)> AdminSignInAsync(WebApplicationFactory<Program> factory)
    {
        using (var scope = factory.Services.CreateScope())
        {
            var um = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            if (await um.FindByEmailAsync(AdminEmail) is null)
            {
                var u = new AppUser { UserName = AdminEmail, Email = AdminEmail, EmailConfirmed = true, FirstName = "Test", LastName = "Owner" };
                await um.CreateAsync(u);
                u.PasswordHash = um.PasswordHasher.HashPassword(u, AdminPassword);
                await um.UpdateAsync(u);
                await um.AddToRoleAsync(u, Roles.SuperAdmin);
            }
        }
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var res = await client.PostAsJsonAsync("/api/auth/login", new { email = AdminEmail, password = AdminPassword, portal = "admin" });
        res.EnsureSuccessStatusCode();
        return (client, await res.Content.ReadFromJsonAsync<JsonElement>());
    }

    [Fact]
    public async Task Admin_needs_an_authenticator_app_by_default()
    {
        var (client, login) = await AdminSignInAsync(fx.Factory);
        Assert.True(login.GetProperty("requiresTwoFactorSetup").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/admin/orders")).StatusCode);
    }

    [Fact]
    public async Task Admin_can_sign_in_with_a_password_when_staff_mfa_is_switched_off()
    {
        await using var factory = fx.Factory.WithWebHostBuilder(b => b.UseSetting("Auth:RequireStaffMfa", "false"));
        var (client, login) = await AdminSignInAsync(factory);
        Assert.False(login.TryGetProperty("requiresTwoFactorSetup", out _));
        var me = await client.GetFromJsonAsync<JsonElement>("/api/auth/me");
        Assert.Equal(AdminEmail, me.GetProperty("user").GetProperty("email").GetString());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/admin/orders")).StatusCode);
    }

    [Fact]
    public async Task Customers_stay_out_of_the_admin_when_staff_mfa_is_switched_off()
    {
        await fx.CustomerClientAsync(); // makes sure the account exists
        await using var factory = fx.Factory.WithWebHostBuilder(b => b.UseSetting("Auth:RequireStaffMfa", "false"));
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        (await client.PostAsJsonAsync("/api/auth/login", new { email = ApiFixture.CustomerEmail, password = ApiFixture.CustomerPassword })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/admin/orders")).StatusCode);
    }

    [Fact]
    public async Task Customers_cannot_see_other_peoples_order_results()
    {
        var client = await fx.CustomerClientAsync();
        var res = await client.GetAsync("/api/checkout/result?order=RC-NOTMINE1");
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    [Fact]
    public async Task Cross_site_posts_are_blocked()
    {
        var client = fx.Factory.CreateClient();
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/newsletter") { Content = JsonContent.Create(new { email = "a@b.com", consent = true }) };
        req.Headers.Add("Origin", "https://evil.example");
        var res = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }
}
