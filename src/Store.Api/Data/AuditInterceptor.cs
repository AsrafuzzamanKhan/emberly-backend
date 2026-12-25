using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Store.Api.Domain;

namespace Store.Api.Data;

/// <summary>
/// Writes who changed what and when for every IAuditable entity (plan 6.5 step 7 / 8.2).
/// Personal fields (phone, address lines, password hashes) are never copied into the log.
/// </summary>
public sealed class AuditInterceptor(IHttpContextAccessor http) : SaveChangesInterceptor
{
    private static readonly HashSet<string> Hidden = new(StringComparer.OrdinalIgnoreCase)
    {
        "Phone", "ShipLine1", "ShipLine2", "Line1", "Line2", "PasswordHash", "SecurityStamp", "ConcurrencyStamp",
        "Version", "SearchVector", "Attributes", "Description", "Email", "NormalizedEmail", "PhoneNumber",
    };

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
    {
        if (eventData.Context is StoreDbContext db) AddAuditRows(db);
        return base.SavingChangesAsync(eventData, result, ct);
    }

    private void AddAuditRows(StoreDbContext db)
    {
        var ctx = http.HttpContext;
        var user = ctx?.User.FindFirstValue(ClaimTypes.Email) ?? ctx?.User.Identity?.Name ?? "system";
        var ip = ctx?.Connection.RemoteIpAddress?.ToString();

        var rows = new List<AuditLog>();
        foreach (var entry in db.ChangeTracker.Entries().Where(e => e.Entity is IAuditable && e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted))
        {
            var name = entry.Entity.GetType().Name;
            var action = $"{name}.{entry.State switch { EntityState.Added => "Created", EntityState.Deleted => "Deleted", _ => "Updated" }}";
            rows.Add(new AuditLog { User = user, Ip = ip, Action = action, Detail = Describe(entry) });
        }
        if (rows.Count > 0) db.AuditLogs.AddRange(rows);
    }

    private static string Describe(EntityEntry e)
    {
        var key = e.Metadata.FindPrimaryKey()?.Properties.Select(p => e.Property(p.Name).CurrentValue?.ToString()).FirstOrDefault();
        var label = e.Entity switch
        {
            Product p => p.Name,
            Variant v => v.Sku,
            Category c => c.Name,
            Order o => o.OrderNumber,
            Discount d => d.Code,
            Supplier s => s.Name,
            AppUser u => u.Id,
            _ => key,
        };
        if (e.State != EntityState.Modified) return label ?? "";
        var changes = e.Properties
            .Where(p => p.IsModified && !Hidden.Contains(p.Metadata.Name) && !Equals(p.OriginalValue, p.CurrentValue))
            .Select(p => $"{p.Metadata.Name}: {Short(p.OriginalValue)} -> {Short(p.CurrentValue)}")
            .ToList();
        return changes.Count == 0 ? label ?? "" : $"{label}: {string.Join("; ", changes)}";
    }

    private static string Short(object? v) => v switch
    {
        null => "null",
        string s when s.Length > 60 => s[..57] + "...",
        _ => v.ToString() ?? "",
    };
}
