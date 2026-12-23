using System.Security.Claims;
using IncrelutionAutomationEditor.Api.Models;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.EntityFrameworkCore;

namespace IncrelutionAutomationEditor.Api.Endpoints;

public static class EndpointHelpers
{
    public static int GetUserId(ClaimsPrincipal user) =>
        int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public const string SharedCacheTag = "shared-loadouts";
    public static readonly TimeSpan SharedCacheDuration = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Clears cached share responses after the endpoint succeeds. Apply to anything that changes
    /// what a share link shows, or whether it works. Evicts all shares, as they share one tag.
    /// </summary>
    public static RouteHandlerBuilder EvictsSharedCache(this RouteHandlerBuilder builder) =>
        builder.AddEndpointFilter(async (context, next) =>
        {
            var result = await next(context);
            if (result is IStatusCodeHttpResult { StatusCode: >= 200 and < 300 })
            {
                var cacheStore = context.HttpContext.RequestServices.GetRequiredService<IOutputCacheStore>();
                await cacheStore.EvictByTagAsync(SharedCacheTag, default);
            }
            return result;
        });

    /// <summary>
    /// Stops the cached response from outliving the share itself.
    /// </summary>
    public static void LimitCacheToShareExpiry(HttpContext httpContext, DateTime? expiresAt)
    {
        var cacheContext = httpContext.Features.Get<IOutputCacheFeature>()?.Context;
        if (cacheContext == null || expiresAt == null)
            return;

        var remaining = expiresAt.Value - DateTime.UtcNow;
        if (remaining < SharedCacheDuration)
            cacheContext.ResponseExpirationTimeSpan = remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    /// <summary>
    /// Excludes saved shares whose link has expired, so savers lose access when everyone else does.
    /// </summary>
    public static IQueryable<SavedShare> WhereNotExpired(this IQueryable<SavedShare> savedShares, DateTime now) =>
        savedShares.Where(s =>
            (s.LoadoutShare != null && (s.LoadoutShare.ExpiresAt == null || s.LoadoutShare.ExpiresAt >= now)) ||
            (s.FolderShare != null && (s.FolderShare.ExpiresAt == null || s.FolderShare.ExpiresAt >= now)));

    /// <summary>
    /// Projects loadouts without their Data column, for listings that only need names.
    /// </summary>
    public static Task<List<LoadoutListing>> ToListingsAsync(this IQueryable<Loadout> loadouts) =>
        loadouts
            .Select(l => new LoadoutListing(l.Id, l.Name, l.FolderId, l.UserId, l.UpdatedAt, l.SortOrder, l.IsProtected))
            .ToListAsync();
}
