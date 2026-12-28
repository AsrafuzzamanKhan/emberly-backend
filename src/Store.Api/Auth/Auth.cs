using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Store.Api.Data;
using Store.Api.Domain;
using Store.Api.Features;
using Store.Api.Infrastructure;

namespace Store.Api.Auth;

/// <summary>Named policies (plan 7.1). Every admin policy also requires the "mfa" claim (signed in with 2FA).</summary>
public static class Policies
{
    public const string CanViewOrders = nameof(CanViewOrders);
    public const string CanManageOrders = nameof(CanManageOrders);
    public const string CanManageProducts = nameof(CanManageProducts);
    public const string CanManagePrices = nameof(CanManagePrices);
    public const string CanManageStock = nameof(CanManageStock);
    public const string CanRefund = nameof(CanRefund);
    public const string CanManageUsers = nameof(CanManageUsers);
    public const string CanManageSuppliers = nameof(CanManageSuppliers);
    public const string CanViewReports = nameof(CanViewReports);
    public const string SuperAdminOnly = nameof(SuperAdminOnly);
    public const string Customer = nameof(Customer);

    public const string MfaClaim = "amr";
    public const string MfaValue = "mfa";

    /// <summary>Auth:RequireStaffMfa: staff need an authenticator app unless this is set to false (demo only).</summary>
    public static bool StaffMfaRequired(IConfiguration cfg) => cfg.GetValue("Auth:RequireStaffMfa", true);

    public static void Add(AuthorizationOptions o, bool requireStaffMfa)
    {
        void Staff(string name, params string[] roles) =>
            o.AddPolicy(name, p =>
            {
                p.RequireAuthenticatedUser().RequireRole(roles);
                if (requireStaffMfa) p.RequireClaim(MfaClaim, MfaValue);
            });

        Staff(CanViewOrders, Roles.Staff, Roles.SuperAdmin);
        Staff(CanManageOrders, Roles.Staff, Roles.SuperAdmin);
        Staff(CanViewReports, Roles.Staff, Roles.SuperAdmin);
        Staff(CanManageProducts, Roles.SuperAdmin);
        Staff(CanManagePrices, Roles.SuperAdmin);
        Staff(CanManageStock, Roles.SuperAdmin);
        Staff(CanRefund, Roles.SuperAdmin);
        Staff(CanManageUsers, Roles.SuperAdmin);
        Staff(CanManageSuppliers, Roles.SuperAdmin);
        Staff(SuperAdminOnly, Roles.SuperAdmin);
        o.AddPolicy(Customer, p => p.RequireAuthenticatedUser());
        // deny by default: endpoints must opt out with AllowAnonymous
        o.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
    }
}

public static class UserExt
{
    public static string? Id(this ClaimsPrincipal u) => u.FindFirstValue(ClaimTypes.NameIdentifier);
    public static string Who(this ClaimsPrincipal u) => u.FindFirstValue(ClaimTypes.Email) ?? u.Identity?.Name ?? "unknown";
}

/// <summary>Portal: "admin" for the staff sign-in page (customers are refused there), anything else for the shop.</summary>
public record LoginRequest(string Email, string Password, string? Portal = null);
public record CodeRequest(string Code);
public record RegisterRequest(string Email, string Password, string FirstName, string LastName, bool MarketingOptIn);
public record EmailRequest(string Email);
public record ResetRequest(string UserId, string Token, string Password);

public static partial class AuthEndpoints
{
    [GeneratedRegex(@"\s|-")] private static partial Regex Spaces();

    private static bool IsStaff(IList<string> roles) => roles.Contains(Roles.Staff) || roles.Contains(Roles.SuperAdmin);

    private static async Task<SessionUserDto> Dto(UserManager<AppUser> um, AppUser u) =>
        new(u.Id, u.Email!, u.FirstName, u.LastName, await um.GetRolesAsync(u));

    public static void MapAuth(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/auth").WithTags("Auth").AllowAnonymous();
        var site = (IConfiguration cfg, HttpRequest r) => cfg["Store:SiteUrl"]?.TrimEnd('/') ?? $"{r.Scheme}://{r.Host}";

        g.MapPost("/login", async (LoginRequest req, HttpContext http, SignInManager<AppUser> sm, UserManager<AppUser> um, IConfiguration cfg) =>
        {
            var user = await um.FindByEmailAsync(req.Email?.Trim() ?? "");
            if (user is null || user.IsDeleted) return Problems.Bad("Email or password is incorrect.", 401);
            var res = await sm.PasswordSignInAsync(user, req.Password ?? "", isPersistent: true, lockoutOnFailure: true);
            if (res.IsLockedOut) return Problems.Bad("Too many attempts. Try again in 5 minutes.", 423);
            if (res.IsNotAllowed) return Problems.Bad("Confirm your email first. Check your inbox for the link.", 403);
            if (!res.Succeeded && !res.RequiresTwoFactor) return Problems.Bad("Email or password is incorrect.", 401);

            var roles = await um.GetRolesAsync(user);
            if (req.Portal == "admin" && !IsStaff(roles))
            {
                // right password, wrong door: don't leave a session behind on the admin sign-in
                await sm.SignOutAsync();
                await http.SignOutAsync(IdentityConstants.TwoFactorUserIdScheme);
                return Problems.Bad("This account doesn't have admin access. Sign in on the shop instead.", 403);
            }
            if (res.RequiresTwoFactor) return Results.Ok(new { requiresTwoFactor = true, user = (object?)null });

            if (IsStaff(roles) && !user.TwoFactorEnabled && Policies.StaffMfaRequired(cfg))
            {
                // staff must enrol an authenticator app before they can use the admin
                var key = await um.GetAuthenticatorKeyAsync(user);
                if (string.IsNullOrEmpty(key)) { await um.ResetAuthenticatorKeyAsync(user); key = await um.GetAuthenticatorKeyAsync(user); }
                var uri = $"otpauth://totp/{UrlEncoder.Default.Encode("Store admin")}:{UrlEncoder.Default.Encode(user.Email!)}?secret={key}&issuer={UrlEncoder.Default.Encode("Store admin")}&digits=6";
                return Results.Ok(new { requiresTwoFactorSetup = true, sharedKey = key, authenticatorUri = uri, user = await Dto(um, user) });
            }
            return Results.Ok(new { requiresTwoFactor = false, user = await Dto(um, user) });
        }).RequireRateLimiting("auth");

        // Second step: verify the authenticator code and sign in with an "mfa" claim the admin policies require.
        g.MapPost("/login-2fa", async (CodeRequest req, HttpContext http, SignInManager<AppUser> sm, UserManager<AppUser> um) =>
        {
            var user = await sm.GetTwoFactorAuthenticationUserAsync();
            if (user is null) return Problems.Bad("Sign in again.", 401);
            if (await um.IsLockedOutAsync(user)) return Problems.Bad("Too many attempts. Try again in 5 minutes.", 423);
            var code = Spaces().Replace(req.Code ?? "", "");
            if (!await um.VerifyTwoFactorTokenAsync(user, um.Options.Tokens.AuthenticatorTokenProvider, code))
            {
                await um.AccessFailedAsync(user);
                return Problems.Bad("That code is incorrect. Check your authenticator app.", 401);
            }
            await um.ResetAccessFailedCountAsync(user);
            await http.SignOutAsync(IdentityConstants.TwoFactorUserIdScheme);
            await sm.SignInWithClaimsAsync(user, isPersistent: false, [new Claim(Policies.MfaClaim, Policies.MfaValue)]);
            return Results.Ok(new { user = await Dto(um, user) });
        }).RequireRateLimiting("auth");

        // Staff enrolment: confirm the first code from the authenticator app, then turn 2FA on.
        g.MapPost("/2fa/enable", async (CodeRequest req, HttpContext http, SignInManager<AppUser> sm, UserManager<AppUser> um) =>
        {
            var user = await um.GetUserAsync(http.User);
            if (user is null) return Results.Unauthorized();
            var code = Spaces().Replace(req.Code ?? "", "");
            if (!await um.VerifyTwoFactorTokenAsync(user, um.Options.Tokens.AuthenticatorTokenProvider, code))
                return Problems.Bad("That code is incorrect. Check the time on your phone and try again.", 401);
            await um.SetTwoFactorEnabledAsync(user, true);
            await sm.SignOutAsync();
            await sm.SignInWithClaimsAsync(user, isPersistent: false, [new Claim(Policies.MfaClaim, Policies.MfaValue)]);
            return Results.Ok(new { user = await Dto(um, user) });
        }).RequireAuthorization().RequireRateLimiting("auth");

        g.MapPost("/register", async (RegisterRequest req, HttpRequest http, UserManager<AppUser> um, StoreDbContext db, IEmailSender email, IConfiguration cfg) =>
        {
            var errors = new Dictionary<string, string[]>();
            if (string.IsNullOrWhiteSpace(req.FirstName)) errors["firstName"] = ["Enter your first name."];
            if (string.IsNullOrWhiteSpace(req.LastName)) errors["lastName"] = ["Enter your last name."];
            var emailNorm = req.Email?.Trim().ToLowerInvariant() ?? "";
            if (errors.Count > 0) return Problems.Fields("Check the highlighted fields.", errors);

            var user = new AppUser { UserName = emailNorm, Email = emailNorm, FirstName = req.FirstName.Trim(), LastName = req.LastName.Trim(), MarketingOptIn = req.MarketingOptIn };
            var res = await um.CreateAsync(user, req.Password ?? "");
            if (!res.Succeeded)
            {
                // don't reveal whether an email is registered: duplicate emails get the same success response
                if (res.Errors.Any(e => e.Code is "DuplicateEmail" or "DuplicateUserName"))
                    return Results.Ok(new { emailConfirmationRequired = true });
                foreach (var e in res.Errors)
                {
                    var field = e.Code.StartsWith("Password") || e.Code == "PwnedPassword" ? "password" : "email";
                    errors[field] = (errors.TryGetValue(field, out var prev) ? prev : Array.Empty<string>()).Append(e.Description).ToArray();
                }
                return Problems.Fields("Check the highlighted fields.", errors);
            }
            await um.AddToRoleAsync(user, Roles.Customer);
            if (req.MarketingOptIn)
            {
                db.MarketingConsents.Add(new MarketingConsent { Email = emailNorm, OptIn = true, Source = "register", IpAddress = http.HttpContext.Connection.RemoteIpAddress?.ToString() });
                await db.SaveChangesAsync();
            }
            var token = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(await um.GenerateEmailConfirmationTokenAsync(user)));
            var link = $"{site(cfg, http)}/api/auth/confirm-email?userId={user.Id}&code={token}";
            await email.SendAsync(emailNorm, "Confirm your email", EmailTemplates.ConfirmEmail(link));
            return Results.Ok(new { emailConfirmationRequired = true });
        }).RequireRateLimiting("auth");

        g.MapGet("/confirm-email", async (string userId, string code, UserManager<AppUser> um, IConfiguration cfg, HttpRequest http) =>
        {
            var user = await um.FindByIdAsync(userId);
            if (user is null) return Results.Redirect($"{site(cfg, http)}/login?confirmed=0");
            var res = await um.ConfirmEmailAsync(user, Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(code)));
            return Results.Redirect($"{site(cfg, http)}/login?confirmed={(res.Succeeded ? 1 : 0)}");
        });

        g.MapPost("/forgot-password", async (EmailRequest req, UserManager<AppUser> um, IEmailSender email, IConfiguration cfg, HttpRequest http) =>
        {
            var user = await um.FindByEmailAsync(req.Email?.Trim() ?? "");
            if (user is not null && await um.IsEmailConfirmedAsync(user) && !user.IsDeleted)
            {
                var token = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(await um.GeneratePasswordResetTokenAsync(user)));
                await email.SendAsync(user.Email!, "Reset your password", EmailTemplates.ResetPassword($"{site(cfg, http)}/reset-password?userId={user.Id}&token={token}"));
            }
            return Results.Ok(new { ok = true }); // same answer either way: no account enumeration
        }).RequireRateLimiting("auth");

        g.MapPost("/reset-password", async (ResetRequest req, UserManager<AppUser> um) =>
        {
            var user = await um.FindByIdAsync(req.UserId);
            if (user is null) return Problems.Bad("This reset link is invalid or has expired.");
            var res = await um.ResetPasswordAsync(user, Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(req.Token)), req.Password);
            return res.Succeeded ? Results.Ok(new { ok = true }) : Problems.Fields("Check your new password.", new() { ["password"] = res.Errors.Select(e => e.Description).ToArray() });
        }).RequireRateLimiting("auth");

        g.MapPost("/logout", async (SignInManager<AppUser> sm) =>
        {
            await sm.SignOutAsync();
            return Results.Ok(new { ok = true });
        });

        g.MapGet("/me", async (HttpContext http, UserManager<AppUser> um, IConfiguration cfg) =>
        {
            if (http.User.Identity?.IsAuthenticated != true) return Results.Ok(new { user = (object?)null });
            var user = await um.GetUserAsync(http.User);
            if (user is null || user.IsDeleted) return Results.Ok(new { user = (object?)null });
            var dto = await Dto(um, user);
            // staff without a 2FA session are treated as signed out on the storefront admin
            if (IsStaff(dto.Roles) && Policies.StaffMfaRequired(cfg) && !http.User.HasClaim(Policies.MfaClaim, Policies.MfaValue))
                return Results.Ok(new { user = (object?)null, requiresTwoFactor = true });
            return Results.Ok(new { user = dto });
        });

        // ---- Google sign-in ----
        g.MapGet("/external/google", (string? returnUrl, SignInManager<AppUser> sm, IConfiguration cfg, HttpRequest http) =>
        {
            if (string.IsNullOrEmpty(cfg["Authentication:Google:ClientId"])) return Results.Redirect($"{site(cfg, http)}/login?error=google-unavailable");
            var props = sm.ConfigureExternalAuthenticationProperties("Google", "/api/auth/external/callback");
            return Results.Challenge(props, ["Google"]);
        });

        g.MapGet("/external/callback", async (SignInManager<AppUser> sm, UserManager<AppUser> um, IConfiguration cfg, HttpRequest http) =>
        {
            var to = site(cfg, http);
            var info = await sm.GetExternalLoginInfoAsync();
            if (info is null) return Results.Redirect($"{to}/login?error=google-failed");

            var signIn = await sm.ExternalLoginSignInAsync(info.LoginProvider, info.ProviderKey, isPersistent: true, bypassTwoFactor: false);
            if (signIn.Succeeded) return Results.Redirect($"{to}/account");
            if (signIn.RequiresTwoFactor) return Results.Redirect($"{to}/admin/login?step=2fa");

            var email = info.Principal.FindFirstValue(ClaimTypes.Email);
            var verified = info.Principal.FindFirstValue("email_verified");
            if (string.IsNullOrEmpty(email)) return Results.Redirect($"{to}/login?error=google-no-email");

            // Never merge a Google login into an existing password account automatically (plan 6.1).
            if (await um.FindByEmailAsync(email) is not null) return Results.Redirect($"{to}/login?error=link-required");

            var user = new AppUser
            {
                UserName = email.ToLowerInvariant(), Email = email.ToLowerInvariant(), EmailConfirmed = verified is null or "true" or "True",
                FirstName = info.Principal.FindFirstValue(ClaimTypes.GivenName) ?? "", LastName = info.Principal.FindFirstValue(ClaimTypes.Surname) ?? "",
            };
            var created = await um.CreateAsync(user);
            if (!created.Succeeded) return Results.Redirect($"{to}/login?error=google-failed");
            await um.AddToRoleAsync(user, Roles.Customer);
            await um.AddLoginAsync(user, info);
            await sm.SignInAsync(user, isPersistent: true);
            return Results.Redirect($"{to}/account");
        });
    }
}
