using System.Security.Claims;
using IncrelutionAutomationEditor.Api.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;

namespace IncrelutionAutomationEditor.Api.Services;

/// <summary>
/// Ties cookie sessions to the user's security stamp, so that logging out or deleting
/// the account invalidates every cookie already issued to that user.
/// </summary>
public static class SessionService
{
    public const string SecurityStampClaim = "SecurityStamp";

    public static async Task SignInAsync(HttpContext httpContext, IdentityAppDbContext identityDb, ApplicationUser user)
    {
        if (string.IsNullOrEmpty(user.SecurityStamp))
            await RevokeSessionsAsync(identityDb, user);

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new("DiscordId", user.DiscordId),
            new("DiscordUsername", user.DiscordUsername ?? ""),
            new(SecurityStampClaim, user.SecurityStamp!)
        };

        await httpContext.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme)),
            new AuthenticationProperties { IsPersistent = true });
    }

    /// <summary>
    /// Invalidates all cookies previously issued to the user, on every device.
    /// </summary>
    public static async Task RevokeSessionsAsync(IdentityAppDbContext identityDb, ApplicationUser user)
    {
        user.SecurityStamp = Guid.NewGuid().ToString();
        await identityDb.SaveChangesAsync();
    }

    /// <summary>
    /// Rejects cookies whose user no longer exists or whose stamp is missing or out of date.
    /// </summary>
    public static async Task ValidatePrincipalAsync(CookieValidatePrincipalContext context)
    {
        var stamp = context.Principal?.FindFirstValue(SecurityStampClaim);

        if (!string.IsNullOrEmpty(stamp) &&
            int.TryParse(context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            var identityDb = context.HttpContext.RequestServices.GetRequiredService<IdentityAppDbContext>();
            var currentStamp = await identityDb.Users
                .Where(u => u.Id == userId)
                .Select(u => u.SecurityStamp)
                .FirstOrDefaultAsync();

            if (currentStamp == stamp)
                return;
        }

        context.RejectPrincipal();
        await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    }
}
