using System.Text.Json;
using Store.Api.Domain;
using Store.Api.Features;
using Store.Api.Features.Admin;
using Store.Api.Features.Checkout;
using Store.Api.Features.Suppliers;
using Store.Api.Infrastructure;
using Xunit;

namespace Store.Api.Tests;

public class PricingRules
{
    [Theory]
    [InlineData(1450, 110, 3095)]   // $14.50 + 110% = $30.45 -> round up to $30.95
    [InlineData(2000, 65, 3295)]    // $20.00 + 65%  = $33.00 -> $32.95
    [InlineData(999, 0, 995)]       // no markup: $9.99 -> $9.95 (rounds up to $10 then .95)
    public void Markup_rounds_to_95_cents(int cost, int markup, int expected) =>
        Assert.Equal(expected, ImportService.Sell(cost, markup));

    [Fact]
    public void Order_numbers_are_random_and_unambiguous()
    {
        var numbers = Enumerable.Range(0, 2000).Select(_ => CheckoutService.NewOrderNumber()).ToList();
        Assert.Equal(numbers.Count, numbers.Distinct().Count());
        Assert.All(numbers, n => Assert.Matches("^RC-[A-HJ-NP-Z2-9]{8}$", n));
    }
}

public class CheckoutValidation
{
    private static CheckoutRequest Valid() => new("a@b.com", null, "Asha", "Khan", new AddressDto("1 King William St", null, "Adelaide", "SA", "5000"),
        [new CartItemDto(1, 1)], "AUS_PARCEL_REGULAR", null, false);

    [Fact] public void Valid_request_has_no_errors() => Assert.Empty(CheckoutService.Validate(Valid()));

    [Fact]
    public void Bad_postcode_and_state_are_rejected()
    {
        var r = Valid() with { Address = new AddressDto("1 X St", null, "Adelaide", "XX", "50") };
        var e = CheckoutService.Validate(r);
        Assert.Contains("state", e.Keys);
        Assert.Contains("postcode", e.Keys);
    }
}

public class Workflow
{
    [Theory]
    [InlineData(OrderStatus.Paid, OrderStatus.Packing, true)]
    [InlineData(OrderStatus.Packing, OrderStatus.Shipped, true)]
    [InlineData(OrderStatus.Delivered, OrderStatus.Paid, false)]
    [InlineData(OrderStatus.Refunded, OrderStatus.Shipped, false)]
    [InlineData(OrderStatus.PendingPayment, OrderStatus.Shipped, false)]
    public void Status_moves_follow_the_workflow(OrderStatus from, OrderStatus to, bool ok) =>
        Assert.Equal(ok, OrderWorkflow.CanMove(from, to));
}

public class SupplierCsv
{
    [Fact]
    public void Parses_quotes_and_matches_columns()
    {
        var csv = "SKU,Title,Wholesale Price,Qty,Colour\n\"ab-1\",\"Tee, organic\",\"$12.50\",7,Black\r\nab-2,Plain tee,10,0,White\n";
        var items = Csv.ToItems(Csv.Parse(csv), out var error);
        Assert.Null(error);
        Assert.Equal(2, items.Count);
        Assert.Equal("AB-1", items[0].Sku);
        Assert.Equal("Tee, organic", items[0].Name);
        Assert.Equal(1250, items[0].CostCents);
        Assert.Equal(7, items[0].Stock);
    }

    [Fact]
    public void Missing_price_column_is_reported()
    {
        Csv.ToItems(Csv.Parse("sku,name\nx,y\n"), out var error);
        Assert.NotNull(error);
    }
}

public class Publishing
{
    private static Product P(string attrs, bool image = true, bool variant = true) => new()
    {
        Images = image ? ["https://img"] : [],
        Attributes = JsonDocument.Parse(attrs),
        Variants = variant ? [new Variant { Active = true, PriceCents = 100 }] : [],
    };

    [Fact] public void Cosmetics_need_ingredients() => Assert.Contains("the ingredients list", PublishRules.Missing(P("{}"), "beauty"));
    [Fact] public void Sunglasses_need_a_lens_category() => Assert.Contains("the lens category (0–4)", PublishRules.Missing(P("{\"lensCategory\": 7}"), "sunglasses"));
    [Fact] public void Clothing_needs_care_label() => Assert.Contains("care instructions", PublishRules.Missing(P("{}"), "t-shirts"));
    [Fact] public void Complete_tee_can_publish() => Assert.Empty(PublishRules.Missing(P("{\"care\": \"Cold wash\"}"), "t-shirts"));
    [Fact] public void Needs_photo_and_variant() => Assert.Equal(2, PublishRules.Missing(P("{\"care\":\"x\"}", image: false, variant: false), "t-shirts").Count);
}

public class OrderEmailTests
{
    private static Order O() => new() { OrderNumber = "RC-TEST1234", CustomerName = "Asha Rahman", Email = "a@example.com", TotalCents = 12900 };

    [Fact]
    public void Cancellation_email_states_the_refund_and_escapes_the_reason()
    {
        var html = EmailTemplates.OrderCancelled(O(), "<b>Out of stock</b>", 12900);
        Assert.Contains("$129.00", html);
        Assert.Contains("&lt;b&gt;Out of stock&lt;/b&gt;", html);
        Assert.DoesNotContain("<b>Out of stock</b>", html);
    }

    [Fact]
    public void Cancellation_without_payment_says_no_charge() =>
        Assert.Contains("haven't been charged", EmailTemplates.OrderCancelled(O(), null, 0));

    [Fact]
    public void Approval_email_names_the_order() =>
        Assert.Contains("RC-TEST1234", EmailTemplates.OrderApproved(O()));
}
