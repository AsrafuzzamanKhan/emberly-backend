using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Store.Api.Domain;

namespace Store.Api.Data;

public class StoreDbContext(DbContextOptions<StoreDbContext> options, IDataProtectionProvider dataProtection)
    : IdentityDbContext<AppUser>(options), IDataProtectionKeyContext
{
    public DbSet<Category> Categories => Set<Category>();
    public DbSet<Supplier> Suppliers => Set<Supplier>();
    public DbSet<Product> Products => Set<Product>();
    public DbSet<Variant> Variants => Set<Variant>();
    public DbSet<PriceHistory> PriceHistory => Set<PriceHistory>();
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<OrderLine> OrderLines => Set<OrderLine>();
    public DbSet<OrderStatusHistory> OrderStatusHistory => Set<OrderStatusHistory>();
    public DbSet<Shipment> Shipments => Set<Shipment>();
    public DbSet<ReturnRequest> ReturnRequests => Set<ReturnRequest>();
    public DbSet<Discount> Discounts => Set<Discount>();
    public DbSet<SavedAddress> SavedAddresses => Set<SavedAddress>();
    public DbSet<ProcessedStripeEvent> ProcessedStripeEvents => Set<ProcessedStripeEvent>();
    public DbSet<MarketingConsent> MarketingConsents => Set<MarketingConsent>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);

        // Layer 3 of "encrypted in the database" (plan 8): personal fields encrypted with ASP.NET Data Protection.
        var enc = new EncryptedStringConverter(dataProtection.CreateProtector("Store.PersonalData.v1"));
        var encNullable = new NullableEncryptedStringConverter(dataProtection.CreateProtector("Store.PersonalData.v1"));

        b.Entity<AppUser>(e =>
        {
            e.Property(u => u.Phone).HasConversion(encNullable);
            e.HasMany(u => u.Addresses).WithOne().HasForeignKey(a => a.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<SavedAddress>(e =>
        {
            e.Property(a => a.Line1).HasConversion(enc);
            e.Property(a => a.Line2).HasConversion(encNullable);
        });

        b.Entity<Category>(e =>
        {
            e.HasIndex(c => c.Slug).IsUnique();
            e.Property(c => c.Name).HasMaxLength(80);
        });

        b.Entity<Supplier>(e => e.Property(s => s.MarkupPercent).HasPrecision(6, 2));

        b.Entity<Product>(e =>
        {
            e.HasIndex(p => p.Slug).IsUnique();
            e.HasIndex(p => new { p.Status, p.CategoryId });
            e.Property(p => p.Name).HasMaxLength(200);
            e.Property(p => p.Rating).HasPrecision(3, 1);
            e.Property(p => p.Attributes).HasColumnType("jsonb");
            e.Property(p => p.Department).HasConversion<string>().HasMaxLength(10);
            e.Property(p => p.Source).HasConversion<string>().HasMaxLength(10);
            e.Property(p => p.Status).HasConversion<string>().HasMaxLength(10);
            // PostgreSQL full-text search (plan 7.2 SearchService)
            e.HasGeneratedTsVectorColumn(p => p.SearchVector, "english", p => new { p.Name, p.Brand, p.Description })
             .HasIndex(p => p.SearchVector).HasMethod("GIN");
            e.HasOne(p => p.Category).WithMany().HasForeignKey(p => p.CategoryId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(p => p.Supplier).WithMany().HasForeignKey(p => p.SupplierId).OnDelete(DeleteBehavior.Restrict);
            e.HasMany(p => p.Variants).WithOne(v => v.Product).HasForeignKey(v => v.ProductId);
        });

        b.Entity<Variant>(e =>
        {
            e.HasIndex(v => v.Sku).IsUnique();
            e.Property(v => v.Version).IsRowVersion(); // maps to xmin
            e.ToTable(t => t.HasCheckConstraint("ck_variant_stock_nonnegative", "\"Stock\" >= 0"));
            e.ToTable(t => t.HasCheckConstraint("ck_variant_price_positive", "\"PriceCents\" > 0"));
        });

        b.Entity<Order>(e =>
        {
            e.HasIndex(o => o.OrderNumber).IsUnique();
            e.HasIndex(o => o.CustomerId);
            e.HasIndex(o => new { o.Status, o.PlacedAt });
            e.HasIndex(o => o.StripeSessionId);
            e.Property(o => o.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(o => o.Version).IsRowVersion();
            e.Property(o => o.Phone).HasConversion(encNullable);
            e.Property(o => o.ShipLine1).HasConversion(enc);
            e.Property(o => o.ShipLine2).HasConversion(encNullable);
            e.HasMany(o => o.Lines).WithOne().HasForeignKey(l => l.OrderId);
            e.HasMany(o => o.History).WithOne().HasForeignKey(h => h.OrderId);
            e.HasMany(o => o.Shipments).WithOne().HasForeignKey(s => s.OrderId);
        });

        b.Entity<OrderLine>(e => e.Property(l => l.Source).HasConversion<string>().HasMaxLength(10));
        b.Entity<OrderStatusHistory>(e => e.Property(h => h.Status).HasConversion<string>().HasMaxLength(20));
        b.Entity<Discount>(e =>
        {
            e.HasIndex(d => d.Code).IsUnique();
            e.Property(d => d.Type).HasConversion<string>().HasMaxLength(15);
        });
        b.Entity<ProcessedStripeEvent>(e => e.HasKey(x => x.Id));
        b.Entity<MarketingConsent>(e => e.HasIndex(c => c.Email));
        b.Entity<AuditLog>(e => e.HasIndex(a => a.At));
        b.Entity<PriceHistory>(e => e.HasIndex(p => p.VariantId));
    }
}

public sealed class EncryptedStringConverter(IDataProtector protector)
    : ValueConverter<string, string>(v => protector.Protect(v), v => protector.Unprotect(v));

public sealed class NullableEncryptedStringConverter(IDataProtector protector)
    : ValueConverter<string?, string?>(
        v => v == null ? null : protector.Protect(v),
        v => v == null ? null : protector.Unprotect(v));

public static class JsonAttr
{
    public static JsonDocument From(object? o) => JsonDocument.Parse(JsonSerializer.Serialize(o ?? new { }));
    public static Dictionary<string, JsonElement> ToDict(JsonDocument d) =>
        d.RootElement.ValueKind == JsonValueKind.Object
            ? d.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone())
            : [];
    public static string? GetString(JsonDocument d, string key) =>
        d.RootElement.ValueKind == JsonValueKind.Object && d.RootElement.TryGetProperty(key, out var v)
            ? v.ValueKind switch { JsonValueKind.String => v.GetString(), JsonValueKind.Null => null, _ => v.ToString() }
            : null;
}
