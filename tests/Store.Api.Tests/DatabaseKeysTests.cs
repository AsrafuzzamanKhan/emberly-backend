using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Store.Api.Data;
using Store.Api.Domain;
using Testcontainers.PostgreSql;
using Xunit;

namespace Store.Api.Tests;

/// <summary>Hosts without a disk: encrypted fields must stay readable after a restart.</summary>
public class DatabaseKeysTests
{
    [Fact]
    public async Task Encrypted_fields_survive_a_restart_when_keys_are_in_the_database()
    {
        await using var pg = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await pg.StartAsync();
        using var rsa = RSA.Create(2048);
        using var cert = new CertificateRequest("CN=store-test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var pfx = Convert.ToBase64String(cert.Export(X509ContentType.Pkcs12, "pw"));

        WebApplicationFactory<Program> Start() => new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Testing");
            b.UseSetting("ConnectionStrings:Store", pg.GetConnectionString());
            b.UseSetting("DataProtection:UseDatabase", "true");
            b.UseSetting("DataProtection:CertificateBase64", pfx);
            b.UseSetting("DataProtection:CertificatePassword", "pw");
        });

        await using (var first = Start())
        {
            using var scope = first.Services.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            var res = await users.CreateAsync(new AppUser { UserName = "a@example.com", Email = "a@example.com", FirstName = "A", LastName = "B", Phone = "0400000000" });
            Assert.True(res.Succeeded);
        }

        await using var second = Start();
        using var scope2 = second.Services.CreateScope();
        var db = scope2.ServiceProvider.GetRequiredService<StoreDbContext>();
        Assert.Equal("0400000000", (await db.Users.SingleAsync()).Phone);
        var key = Assert.Single(await db.DataProtectionKeys.ToListAsync());
        Assert.Contains("EncryptedData", key.Xml);
        Assert.DoesNotContain("<masterKey", key.Xml);
    }
}
