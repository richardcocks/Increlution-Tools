using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using IncrelutionAutomationEditor.Api.Configuration;
using IncrelutionAutomationEditor.Api.Data;
using IncrelutionAutomationEditor.Api.Endpoints;
using IncrelutionAutomationEditor.Api.Services;
using IncrelutionAutomationEditor.Api.Utils;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

// Configure request body size limits (1MB max)
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = 1_048_576; // 1 MB
});

// Add services to the container
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlite(builder.Configuration.GetConnectionString("DefaultConnection")));

// Add Identity DbContext (separate database)
builder.Services.AddDbContext<IdentityAppDbContext>(options =>
    options.UseSqlite(builder.Configuration.GetConnectionString("IdentityConnection")));

// Configure Discord OAuth
builder.Services.Configure<DiscordOptions>(
    builder.Configuration.GetSection(DiscordOptions.SectionName));
builder.Services.AddSingleton(sp =>
    sp.GetRequiredService<IOptions<DiscordOptions>>().Value);

// Add HttpClient for Discord API calls
builder.Services.AddHttpClient();

// Configure DataProtection to persist keys (for session cookies to survive restarts)
var keysDirectory = builder.Configuration["DataProtection:KeysDirectory"];
if (!string.IsNullOrEmpty(keysDirectory))
{
    builder.Services.AddDataProtection()
        .PersistKeysToFileSystem(new DirectoryInfo(keysDirectory))
        .SetApplicationName("IncrelutionAutomationEditor");
}

// Caddy runs on the same host and passes the real client address in X-Forwarded-For.
// The default options only trust that header from loopback connections.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor);

// Enforce the DataAnnotations on request DTOs
builder.Services.AddValidation();

// Configure cookie authentication (replaces Identity)
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.HttpOnly = true;
        // The dev frontend runs on a different scheme and port, which needs None. Deployed
        // builds are same-origin, so Lax stops other sites from sending the session cookie.
        options.Cookie.SameSite = builder.Environment.IsDevelopment() ? SameSiteMode.None : SameSiteMode.Lax;
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        options.ExpireTimeSpan = TimeSpan.FromDays(30);
        options.SlidingExpiration = true;
        options.Events.OnValidatePrincipal = SessionService.ValidatePrincipalAsync;
        options.Events.OnRedirectToLogin = context =>
        {
            context.Response.StatusCode = 401;
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = context =>
        {
            context.Response.StatusCode = 403;
            return Task.CompletedTask;
        };
    });

// Add game data service (loads JSON files into memory)
builder.Services.AddSingleton<GameDataService>();

// Add application services
builder.Services.AddSingleton<SettingsService>();
builder.Services.AddSingleton<ShareService>();
builder.Services.AddSingleton<FolderService>();
builder.Services.AddSingleton<LoadoutService>();

// Configure AppLimits
builder.Services.Configure<AppLimits>(
    builder.Configuration.GetSection(AppLimits.SectionName));
builder.Services.AddSingleton(sp =>
    sp.GetRequiredService<IOptions<AppLimits>>().Value);

// Configure rate limiting
var rateLimitConfig = builder.Configuration.GetSection(AppLimits.SectionName).Get<AppLimits>() ?? new AppLimits();

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    // Auth endpoints - strict limit, per user or per client IP
    options.AddPolicy("auth", context =>
        RateLimitPartition.GetFixedWindowLimiter(RateLimitKeys.ForUserOrClient(context), _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = rateLimitConfig.AuthRateLimitPermitCount,
            Window = TimeSpan.FromSeconds(rateLimitConfig.AuthRateLimitWindowSeconds),
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            QueueLimit = rateLimitConfig.AuthRateLimitQueueLimit
        }));

    // Public-or-API: Uses "api" limits for authenticated users, "public" limits for anonymous
    options.AddPolicy("public-or-api", context =>
    {
        var isAuthenticated = context.User?.Identity?.IsAuthenticated ?? false;
        if (isAuthenticated)
        {
            // Authenticated users get generous token bucket limits
            return RateLimitPartition.GetTokenBucketLimiter(RateLimitKeys.ForUserOrClient(context), _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = rateLimitConfig.ApiRateLimitTokenLimit,
                TokensPerPeriod = rateLimitConfig.ApiRateLimitTokensPerPeriod,
                ReplenishmentPeriod = TimeSpan.FromSeconds(rateLimitConfig.ApiRateLimitReplenishSeconds),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = rateLimitConfig.ApiRateLimitQueueLimit,
                AutoReplenishment = true
            });
        }
        else
        {
            // Anonymous users get tighter sliding window limits by IP
            return RateLimitPartition.GetSlidingWindowLimiter(RateLimitKeys.ForClient(context), _ => new SlidingWindowRateLimiterOptions
            {
                PermitLimit = rateLimitConfig.PublicRateLimitPermitCount,
                Window = TimeSpan.FromSeconds(rateLimitConfig.PublicRateLimitWindowSeconds),
                SegmentsPerWindow = 4,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = rateLimitConfig.PublicRateLimitQueueLimit
            });
        }
    });

    // Global fallback policy using client IP (token bucket for burst tolerance)
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
    {
        return RateLimitPartition.GetTokenBucketLimiter(RateLimitKeys.ForClient(context), _ => new TokenBucketRateLimiterOptions
        {
            TokenLimit = rateLimitConfig.ApiRateLimitTokenLimit,
            TokensPerPeriod = rateLimitConfig.ApiRateLimitTokensPerPeriod,
            ReplenishmentPeriod = TimeSpan.FromSeconds(rateLimitConfig.ApiRateLimitReplenishSeconds),
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            QueueLimit = rateLimitConfig.ApiRateLimitQueueLimit,
            AutoReplenishment = true
        });
    });

    options.OnRejected = async (context, cancellationToken) =>
    {
        context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.HttpContext.Response.ContentType = "application/json";

        var retryAfter = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfterValue)
            ? retryAfterValue.TotalSeconds
            : 60;

        context.HttpContext.Response.Headers.RetryAfter = ((int)retryAfter).ToString();

        await context.HttpContext.Response.WriteAsJsonAsync(new
        {
            error = "Too many requests. Please try again later.",
            retryAfterSeconds = (int)retryAfter
        }, cancellationToken);
    };
});

// Configure JSON options to handle circular references
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.ReferenceHandler = ReferenceHandler.IgnoreCycles;
});

// Add CORS for frontend
var frontendUrl = builder.Configuration.GetSection("Discord")["FrontendUrl"] ?? "http://localhost:5173";
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowFrontend", policy =>
    {
        policy.WithOrigins(frontendUrl)
              .AllowAnyMethod()
              .AllowAnyHeader()
              .AllowCredentials();
    });
});

builder.Services.AddOpenApi();
builder.Services.AddAuthorization();

// Add output caching for static game data and shared loadouts
builder.Services.AddOutputCache(options =>
{
    // Cache game data for 1 hour (it never changes at runtime)
    options.AddPolicy("GameData", policy => policy
        .Expire(TimeSpan.FromHours(1))
        .Tag("gamedata"));

    // Cache shared loadouts for 5 minutes
    // Tagged for bulk eviction when loadouts, folders or shares change (see EvictsSharedCache).
    // The query string is ignored, otherwise "?x=1" would bypass the cache.
    options.AddPolicy("SharedLoadout", policy => policy
        .Expire(EndpointHelpers.SharedCacheDuration)
        .SetVaryByRouteValue("token")
        .SetVaryByQuery(Array.Empty<string>())
        .Tag(EndpointHelpers.SharedCacheTag));
});

var app = builder.Build();

// Apply pending migrations on startup
using (var scope = app.Services.CreateScope())
{
    var services = scope.ServiceProvider;
    try
    {
        var appDb = services.GetRequiredService<AppDbContext>();
        appDb.Database.Migrate();

        var identityDb = services.GetRequiredService<IdentityAppDbContext>();
        identityDb.Database.Migrate();
    }
    catch (Exception ex)
    {
        var logger = services.GetRequiredService<ILogger<Program>>();
        logger.LogError(ex, "An error occurred while migrating the database.");
        throw;
    }
}

// Configure the HTTP request pipeline
app.UseForwardedHeaders();  // Must be first so rate limiting sees the real client IP

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

// Skip HTTPS redirect in production (Caddy handles TLS termination)
if (app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}
app.UseCors("AllowFrontend");
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();  // Must be after auth so we can check if user is authenticated
app.UseOutputCache();

// Vite content-hashes everything under /assets, so those files can be cached forever.
// index.html keeps a fixed name, so it must be revalidated or browsers keep running the
// previous deploy.
var spaStaticFileOptions = new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        ctx.Context.Response.Headers.CacheControl =
            ctx.Context.Request.Path.StartsWithSegments("/assets")
                ? "public, max-age=31536000, immutable"
                : "no-cache";
    }
};

// Serve static files (frontend) in production
if (!app.Environment.IsDevelopment())
{
    app.UseDefaultFiles();
    app.UseStaticFiles(spaStaticFileOptions);
}

// Map endpoint groups
app.MapAuthEndpoints();
app.MapFolderEndpoints();
app.MapLoadoutEndpoints();
app.MapSettingsEndpoints();
app.MapShareEndpoints();
app.MapGameDataEndpoints();

// SPA fallback for client-side routing (production only)
if (!app.Environment.IsDevelopment())
{
    app.MapFallbackToFile("index.html", spaStaticFileOptions);
}

app.Run();
