using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace Store.Api.Features.Shipping;

public record Parcel(int WeightGrams, int LengthCm, int WidthCm, int HeightCm);

/// <summary>
/// Phase 1: Australia Post Postage Assessment Calculator (PAC) for live prices; labels printed in MyPost Business.
/// Phase 2: swap in an eParcel provider for automatic labels and tracking without touching checkout (plan 10.2).
/// </summary>
public interface IShippingProvider
{
    Task<IReadOnlyList<ShippingOptionDto>> QuoteAsync(string toPostcode, Parcel parcel, int subtotalCents, CancellationToken ct);
}

public class ShippingOptions
{
    public string FromPostcode { get; set; } = "5000";
    public int FreeShippingThresholdCents { get; set; } = 9900;
    public string? AusPostApiKey { get; set; }
}

internal static class ShippingCopy
{
    public const string Regular = "AUS_PARCEL_REGULAR";
    public const string Express = "AUS_PARCEL_EXPRESS";
    public const string Locker = "AUS_PARCEL_LOCKER";
}

/// <summary>https://developers.auspost.com.au/apis/pac/reference/domestic-parcel-calculate</summary>
public class AusPostPacProvider(HttpClient http, ShippingOptions opt, IMemoryCache cache, ILogger<AusPostPacProvider> log) : IShippingProvider
{
    public async Task<IReadOnlyList<ShippingOptionDto>> QuoteAsync(string toPostcode, Parcel parcel, int subtotalCents, CancellationToken ct)
    {
        var free = subtotalCents >= opt.FreeShippingThresholdCents;
        var regular = await PriceAsync(ShippingCopy.Regular, toPostcode, parcel, ct);
        var express = await PriceAsync(ShippingCopy.Express, toPostcode, parcel, ct);
        if (regular is null || express is null) return await new FlatRateShippingProvider(opt).QuoteAsync(toPostcode, parcel, subtotalCents, ct);

        return
        [
            new(ShippingCopy.Regular, "Parcel Post", free ? 0 : regular.Value.cents, regular.Value.eta, free ? "Free on orders over $99" : "Tracked delivery to your door"),
            new(ShippingCopy.Express, "Express Post", express.Value.cents, express.Value.eta, "Next business day within the Express network"),
            new(ShippingCopy.Locker, "Parcel Locker", free ? 0 : regular.Value.cents, regular.Value.eta, "Collect from a 24/7 Parcel Locker near you"),
        ];
    }

    private async Task<(int cents, string eta)?> PriceAsync(string service, string to, Parcel p, CancellationToken ct)
    {
        var kg = Math.Max(0.1, p.WeightGrams / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
        var key = $"pac:{service}:{opt.FromPostcode}:{to}:{kg}:{p.LengthCm}x{p.WidthCm}x{p.HeightCm}";
        if (cache.TryGetValue(key, out (int, string) hit)) return hit;
        try
        {
            var url = $"postage/parcel/domestic/calculate.json?from_postcode={opt.FromPostcode}&to_postcode={Uri.EscapeDataString(to)}" +
                      $"&length={p.LengthCm}&width={p.WidthCm}&height={p.HeightCm}&weight={kg}&service_code={service}";
            using var res = await http.GetAsync(url, ct);
            if (!res.IsSuccessStatusCode) { log.LogWarning("Australia Post PAC returned {Status}", res.StatusCode); return null; }
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            var r = doc.RootElement.GetProperty("postage_result");
            var cents = (int)Math.Round(decimal.Parse(r.GetProperty("total_cost").GetString()!, CultureInfo.InvariantCulture) * 100);
            var eta = r.TryGetProperty("delivery_time", out var d) ? d.GetString() ?? "" : "";
            var value = (cents, eta);
            cache.Set(key, value, TimeSpan.FromHours(6));
            return value;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or FormatException)
        {
            log.LogWarning(ex, "Australia Post PAC failed; falling back to flat rates");
            return null;
        }
    }
}

/// <summary>Used when no Australia Post key is configured, or the PAC API is down.</summary>
public class FlatRateShippingProvider(ShippingOptions opt) : IShippingProvider
{
    public Task<IReadOnlyList<ShippingOptionDto>> QuoteAsync(string to, Parcel parcel, int subtotalCents, CancellationToken ct)
    {
        var zone = to.StartsWith('5') ? 0 : to[0] is '0' or '6' or '7' ? 2 : 1;
        var kg = Math.Max(0.5, parcel.WeightGrams / 1000.0);
        var baseCents = 895 + zone * 200 + (int)Math.Ceiling(kg - 0.5) * 150;
        var free = subtotalCents >= opt.FreeShippingThresholdCents;
        IReadOnlyList<ShippingOptionDto> list =
        [
            new(ShippingCopy.Regular, "Parcel Post", free ? 0 : baseCents + 100, zone == 0 ? "2–4 business days" : zone == 1 ? "3–6 business days" : "5–8 business days", free ? "Free on orders over $99" : "Tracked delivery to your door"),
            new(ShippingCopy.Express, "Express Post", baseCents + 600, zone == 0 ? "Next business day" : "1–3 business days", "Next business day within the Express network"),
            new(ShippingCopy.Locker, "Parcel Locker", free ? 0 : baseCents, zone == 0 ? "2–4 business days" : "3–6 business days", "Collect from a 24/7 Parcel Locker near you"),
        ];
        return Task.FromResult(list);
    }
}

/// <summary>Packs cart lines into one parcel estimate (sum of weights, largest footprint, stacked height).</summary>
public static class ParcelPacker
{
    public static Parcel Pack(IEnumerable<(Domain.Variant v, int qty)> lines)
    {
        var list = lines.ToList();
        if (list.Count == 0) return new Parcel(250, 22, 16, 4);
        return new Parcel(
            list.Sum(l => l.v.WeightGrams * l.qty) + 50,
            list.Max(l => l.v.LengthCm),
            list.Max(l => l.v.WidthCm),
            Math.Min(60, list.Sum(l => l.v.HeightCm * l.qty)));
    }
}
