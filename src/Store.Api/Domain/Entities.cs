using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using NpgsqlTypes;

namespace Store.Api.Domain;

/// <summary>Marker for entities whose changes are written to audit_log by the AuditInterceptor.</summary>
public interface IAuditable { }

public static class Roles
{
    public const string Customer = "Customer";
    public const string Staff = "Staff";
    public const string SuperAdmin = "SuperAdmin";
    public static readonly string[] All = [Customer, Staff, SuperAdmin];
}

public enum ProductStatus { Draft, Published, Archived }
public enum ProductSource { Own, Wholesale, Dropship }
public enum Department { Women, Men, Kids, Unisex }

public enum OrderStatus
{
    PendingPayment, Paid, Packing, Shipped, Delivered, Cancelled, ReturnRequested, Refunded, PartiallyRefunded,
}

public class AppUser : IdentityUser, IAuditable
{
    public string FirstName { get; set; } = "";
    public string LastName { get; set; } = "";
    /// <summary>Encrypted at field level (EncryptedStringConverter).</summary>
    public string? Phone { get; set; }
    public bool MarketingOptIn { get; set; }
    public bool IsDeleted { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<SavedAddress> Addresses { get; set; } = [];
}

/// <summary>Address fields are encrypted at field level; suburb/state/postcode kept plain for shipping reports.</summary>
public class SavedAddress
{
    public int Id { get; set; }
    public string UserId { get; set; } = "";
    public string Line1 { get; set; } = "";
    public string? Line2 { get; set; }
    public string Suburb { get; set; } = "";
    public string State { get; set; } = "";
    public string Postcode { get; set; } = "";
    public bool IsDefault { get; set; }
}

public class Category : IAuditable
{
    public int Id { get; set; }
    public string Slug { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Menu group: Clothing, Ethnic wear, Activewear, Beauty, Accessories, Kids.</summary>
    public string Group { get; set; } = "Clothing";
    public string Image { get; set; } = "";
    public int SortOrder { get; set; }
    public bool IsArchived { get; set; }
}

public class Supplier : IAuditable
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public ProductSource Type { get; set; }
    public string ContactEmail { get; set; } = "";
    /// <summary>manual | csv | feed-url | dropshipzone-api</summary>
    public string Connector { get; set; } = "manual";
    public string? FeedUrl { get; set; }
    public decimal MarkupPercent { get; set; }
    public DateTimeOffset? LastSyncAt { get; set; }
    public bool Active { get; set; } = true;
}

public class Product : IAuditable
{
    public int Id { get; set; }
    public string Slug { get; set; } = "";
    public string Name { get; set; } = "";
    public string Brand { get; set; } = "";
    public int CategoryId { get; set; }
    public Category Category { get; set; } = null!;
    public Department Department { get; set; }
    public string Description { get; set; } = "";
    public List<string> Images { get; set; } = [];
    /// <summary>Category-specific details (saree length, ingredients, lens category...). JSONB, validated per category.</summary>
    public JsonDocument Attributes { get; set; } = JsonDocument.Parse("{}");
    public string CountryOfOrigin { get; set; } = "";
    public bool IsNew { get; set; }
    public bool IsBestSeller { get; set; }
    public bool IsFestive { get; set; }
    public bool HygieneFinalSale { get; set; }
    public ProductSource Source { get; set; }
    public int SupplierId { get; set; }
    public Supplier Supplier { get; set; } = null!;
    public ProductStatus Status { get; set; } = ProductStatus.Draft;
    public decimal Rating { get; set; }
    public int ReviewCount { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<Variant> Variants { get; set; } = [];
    public NpgsqlTsVector SearchVector { get; set; } = null!;
}

/// <summary>One size x colour. Stock and price live here (plan 2.2).</summary>
public class Variant : IAuditable
{
    public int Id { get; set; }
    public int ProductId { get; set; }
    public Product Product { get; set; } = null!;
    public string Sku { get; set; } = "";
    public string Size { get; set; } = "";
    public string Colour { get; set; } = "";
    public string ColourHex { get; set; } = "#999999";
    /// <summary>Cents, GST inclusive.</summary>
    public int PriceCents { get; set; }
    public int? CompareAtCents { get; set; }
    public int? CostCents { get; set; }
    public int Stock { get; set; }
    public int WeightGrams { get; set; } = 300;
    public int LengthCm { get; set; } = 30;
    public int WidthCm { get; set; } = 22;
    public int HeightCm { get; set; } = 5;
    public bool Active { get; set; } = true;
    /// <summary>Set when an admin edits the price, so supplier sync never overwrites it.</summary>
    public bool PriceLocked { get; set; }
    /// <summary>PostgreSQL xmin - optimistic concurrency so two admins (or two shoppers) can't overwrite each other.</summary>
    public uint Version { get; set; }
}

public class PriceHistory
{
    public long Id { get; set; }
    public int VariantId { get; set; }
    public int OldPriceCents { get; set; }
    public int NewPriceCents { get; set; }
    public string ChangedBy { get; set; } = "";
    public DateTimeOffset ChangedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class Order : IAuditable
{
    public int Id { get; set; }
    /// <summary>Random, not sequential, so numbers can't be guessed (plan 8.2).</summary>
    public string OrderNumber { get; set; } = "";
    public string? CustomerId { get; set; }
    public string CustomerName { get; set; } = "";
    public string Email { get; set; } = "";
    public string? Phone { get; set; }               // encrypted
    public string ShipLine1 { get; set; } = "";       // encrypted
    public string? ShipLine2 { get; set; }            // encrypted
    public string ShipSuburb { get; set; } = "";
    public string ShipState { get; set; } = "";
    public string ShipPostcode { get; set; } = "";
    public OrderStatus Status { get; set; } = OrderStatus.PendingPayment;
    public int SubtotalCents { get; set; }
    public int DiscountCents { get; set; }
    public string? DiscountCode { get; set; }
    public int ShippingCents { get; set; }
    public string ShippingMethod { get; set; } = "";
    public string ShippingCode { get; set; } = "";
    public int TotalCents { get; set; }
    public int GstCents { get; set; }
    public int RefundedCents { get; set; }
    public string? StripeSessionId { get; set; }
    public string? StripePaymentIntentId { get; set; }
    public DateTimeOffset PlacedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? PaidAt { get; set; }
    public DateTimeOffset ReservationExpiresAt { get; set; }
    public bool MarketingOptIn { get; set; }
    public List<OrderLine> Lines { get; set; } = [];
    public List<OrderStatusHistory> History { get; set; } = [];
    public List<Shipment> Shipments { get; set; } = [];
    public uint Version { get; set; }
}

/// <summary>Copies name and price at the time of sale so later product edits never rewrite history.</summary>
public class OrderLine
{
    public int Id { get; set; }
    public int OrderId { get; set; }
    public int ProductId { get; set; }
    public int VariantId { get; set; }
    public string ProductName { get; set; } = "";
    public string Sku { get; set; } = "";
    public string Size { get; set; } = "";
    public string Colour { get; set; } = "";
    public string Image { get; set; } = "";
    public int UnitPriceCents { get; set; }
    public int Quantity { get; set; }
    public ProductSource Source { get; set; }
    public int SupplierId { get; set; }
    public string SupplierName { get; set; } = "";
    public bool HygieneFinalSale { get; set; }
    public int? ShipmentId { get; set; }
}

public class OrderStatusHistory
{
    public long Id { get; set; }
    public int OrderId { get; set; }
    public OrderStatus Status { get; set; }
    public string ChangedBy { get; set; } = "";
    public string? Note { get; set; }
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A paid order is split into one shipment per source: own stock, or each dropship supplier.</summary>
public class Shipment
{
    public int Id { get; set; }
    public int OrderId { get; set; }
    public int SupplierId { get; set; }
    public bool IsDropship { get; set; }
    public string Carrier { get; set; } = "Australia Post";
    public string? TrackingNumber { get; set; }
    public string? SupplierOrderRef { get; set; }
    public DateTimeOffset? ShippedAt { get; set; }
}

public class ReturnRequest
{
    public int Id { get; set; }
    public int OrderId { get; set; }
    public string Reason { get; set; } = "";
    public List<int> VariantIds { get; set; } = [];
    public string Status { get; set; } = "Requested";
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
}

public enum DiscountType { Percent, Fixed, FreeShipping }

public class Discount : IAuditable
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public DiscountType Type { get; set; }
    /// <summary>Percent (10 = 10%) or cents for Fixed.</summary>
    public int Value { get; set; }
    public int MinSubtotalCents { get; set; }
    public bool Active { get; set; } = true;
    public DateTimeOffset? ExpiresAt { get; set; }
    public int UsageCount { get; set; }
}

public class ProcessedStripeEvent
{
    public string Id { get; set; } = "";
    public string Type { get; set; } = "";
    public DateTimeOffset ProcessedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Spam Act: proof of consent (who, when, where).</summary>
public class MarketingConsent
{
    public long Id { get; set; }
    public string Email { get; set; } = "";
    public bool OptIn { get; set; }
    public string Source { get; set; } = "";
    public string? IpAddress { get; set; }
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
}

public class AuditLog
{
    public long Id { get; set; }
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
    public string User { get; set; } = "system";
    public string Action { get; set; } = "";
    public string Detail { get; set; } = "";
    public string? Ip { get; set; }
}
