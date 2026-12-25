using System.Text.Json;
using Store.Api.Data;
using Store.Api.Domain;

namespace Store.Api.Features;

// JSON shapes match frontend/src/lib/types.ts exactly (camelCase by default).

public record CategoryDto(int Id, string Slug, string Name, string Group, string Image);
public record VariantDto(int Id, string Sku, string Size, string Colour, string ColourHex, int PriceCents, int? CompareAtCents, int Stock, int WeightGrams, bool Active);
public record ProductDto(
    int Id, string Slug, string Name, string Brand, int CategoryId, string CategorySlug, string Department, string Description,
    List<string> Images, Dictionary<string, JsonElement> Attributes, string CountryOfOrigin, bool IsNew, bool IsBestSeller, bool IsFestive,
    bool HygieneFinalSale, string Source, int SupplierId, string Status, decimal Rating, int ReviewCount, DateTimeOffset CreatedAt, List<VariantDto> Variants);
public record FacetsDto(List<string> Sizes, List<ColourFacet> Colours, int PriceMin, int PriceMax);
public record ColourFacet(string Name, string Hex);
public record ProductPageDto(List<ProductDto> Items, int Total, int Page, int PageSize, FacetsDto Facets);

public record AddressDto(string Line1, string? Line2, string Suburb, string State, string Postcode, string Country = "AU");
public record OrderLineDto(int ProductId, int VariantId, string ProductName, string Sku, string Size, string Colour, string Image, int UnitPriceCents, int Quantity, string Source, string SupplierName);
public record OrderHistoryDto(string Status, DateTimeOffset At, string By, string? Note);
public record OrderDto(
    int Id, string OrderNumber, string? CustomerId, string CustomerName, string Email, string Phone, AddressDto ShippingAddress, string Status,
    List<OrderLineDto> Lines, int SubtotalCents, int DiscountCents, string? DiscountCode, int ShippingCents, string ShippingMethod, int TotalCents,
    int GstCents, int RefundedCents, string? TrackingNumber, string? Carrier, string? StripePaymentIntentId, DateTimeOffset PlacedAt, List<OrderHistoryDto> History);

public record SessionUserDto(string Id, string Email, string FirstName, string LastName, IList<string> Roles);
public record ShippingOptionDto(string Code, string Name, int Cents, string Eta, string Description);
public record CartItemDto(int VariantId, int Quantity);

public static class Map
{
    public static string Lower<T>(T e) where T : struct, Enum => e.ToString().ToLowerInvariant();

    public static CategoryDto ToDto(this Category c) => new(c.Id, c.Slug, c.Name, c.Group, c.Image);

    public static VariantDto ToDto(this Variant v) => new(v.Id, v.Sku, v.Size, v.Colour, v.ColourHex, v.PriceCents, v.CompareAtCents, v.Stock, v.WeightGrams, v.Active);

    public static ProductDto ToDto(this Product p, bool includeInactiveVariants = false) => new(
        p.Id, p.Slug, p.Name, p.Brand, p.CategoryId, p.Category?.Slug ?? "", Lower(p.Department), p.Description, p.Images,
        JsonAttr.ToDict(p.Attributes), p.CountryOfOrigin, p.IsNew, p.IsBestSeller, p.IsFestive, p.HygieneFinalSale, Lower(p.Source), p.SupplierId,
        p.Status.ToString(), p.Rating, p.ReviewCount, p.CreatedAt,
        p.Variants.Where(v => includeInactiveVariants || v.Active).OrderBy(v => v.Id).Select(v => v.ToDto()).ToList());

    public static OrderDto ToDto(this Order o)
    {
        var shipment = o.Shipments.Where(s => s.TrackingNumber != null).OrderByDescending(s => s.ShippedAt).FirstOrDefault();
        return new OrderDto(
            o.Id, o.OrderNumber, o.CustomerId, o.CustomerName, o.Email, o.Phone ?? "",
            new AddressDto(o.ShipLine1, o.ShipLine2, o.ShipSuburb, o.ShipState, o.ShipPostcode), o.Status.ToString(),
            o.Lines.Select(l => new OrderLineDto(l.ProductId, l.VariantId, l.ProductName, l.Sku, l.Size, l.Colour, l.Image, l.UnitPriceCents, l.Quantity, Lower(l.Source), l.SupplierName)).ToList(),
            o.SubtotalCents, o.DiscountCents, o.DiscountCode, o.ShippingCents, o.ShippingMethod, o.TotalCents, o.GstCents, o.RefundedCents,
            shipment?.TrackingNumber, shipment?.Carrier, o.StripePaymentIntentId, o.PlacedAt,
            o.History.OrderBy(h => h.At).Select(h => new OrderHistoryDto(h.Status.ToString(), h.At, h.ChangedBy, h.Note)).ToList());
    }
}

/// <summary>Consistent problem responses the web app understands ({ title, errors }).</summary>
public static class Problems
{
    public static IResult Bad(string title, int status = 422) => Results.Problem(title: title, statusCode: status);
    public static IResult Fields(string title, Dictionary<string, string[]> errors) => Results.ValidationProblem(errors, title: title, statusCode: 422);
}
