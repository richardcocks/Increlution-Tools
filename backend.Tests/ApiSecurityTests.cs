using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using IncrelutionAutomationEditor.Api.Data;
using IncrelutionAutomationEditor.Api.Utils;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace IncrelutionAutomationEditor.Tests;

/// <summary>
/// Runs the real pipeline against temporary databases, with every request arriving from
/// loopback as it does behind Caddy.
/// </summary>
public sealed class ApiFactory : WebApplicationFactory<Program>
{
    private readonly string _directory = Directory.CreateTempSubdirectory("increlution-tests-").FullName;

    public string EnvironmentName { get; init; } = "Development";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(EnvironmentName);
        builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={Path.Combine(_directory, "app.db")}");
        builder.UseSetting("ConnectionStrings:IdentityConnection", $"Data Source={Path.Combine(_directory, "identity.db")}");
        builder.UseSetting("DataProtection:KeysDirectory", "");
        builder.UseSetting("EnableDevLogin", "true");
        builder.UseSetting("AppLimits:ApiRateLimitTokenLimit", "10000");
        builder.UseSetting("AppLimits:PublicRateLimitPermitCount", "10000");
        builder.ConfigureServices(services => services.AddSingleton<IStartupFilter, LoopbackConnectionFilter>());
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing) return;
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_directory, true); } catch (IOException) { /* temp files, best effort */ }
    }

    private sealed class LoopbackConnectionFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Loopback;
                return nextMiddleware(context);
            });
            next(app);
        };
    }
}

public class ApiSecurityTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly HttpClient _client = factory.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        HandleCookies = false,
        AllowAutoRedirect = false
    });

    private async Task<HttpResponseMessage> Send(
        HttpMethod method, string url, string? cookie = null, object? json = null, string? forwardedFor = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (cookie != null) request.Headers.Add("Cookie", cookie);
        if (forwardedFor != null) request.Headers.Add("X-Forwarded-For", forwardedFor);
        if (json != null) request.Content = JsonContent.Create(json);
        return await _client.SendAsync(request);
    }

    private async Task<JsonElement> SendOk(HttpMethod method, string url, string? cookie = null, object? json = null)
    {
        var response = await Send(method, url, cookie, json);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{method} {url}: {(int)response.StatusCode} {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement;
    }

    private async Task<string> Login(string username)
    {
        var response = await Send(HttpMethod.Post, "/api/auth/dev/login", json: new { username });
        response.EnsureSuccessStatusCode();
        return response.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
    }

    private async Task<(string Cookie, int RootId)> NewUser()
    {
        var cookie = await Login(Guid.NewGuid().ToString("N"));
        var tree = await SendOk(HttpMethod.Get, "/api/folders/tree", cookie);
        return (cookie, tree.GetProperty("id").GetInt32());
    }

    private async Task<int> Create(string kind, string cookie, int parentId, string name = "item")
    {
        object body = kind == "folders" ? new { name, parentId } : new { name, folderId = parentId };
        return (await SendOk(HttpMethod.Post, $"/api/{kind}", cookie, body)).GetProperty("id").GetInt32();
    }

    private async Task<(int Id, string Url)> ShareFolder(string cookie, int folderId)
    {
        var share = await SendOk(HttpMethod.Post, $"/api/folders/{folderId}/share", cookie, new { expiresInHours = 1 });
        return (share.GetProperty("id").GetInt32(), $"/api/share/folder/{share.GetProperty("shareToken").GetString()}");
    }

    private async Task SetFolderShareExpiry(int shareId, DateTime expiresAt)
    {
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().FolderShares
            .Where(s => s.Id == shareId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ExpiresAt, expiresAt));
    }

    // --- Rate limiting ---

    [Fact]
    public async Task LoginLimit_IsPerClient()
    {
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Redirect, (await Send(HttpMethod.Get, "/api/auth/discord", forwardedFor: "203.0.113.1")).StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await Send(HttpMethod.Get, "/api/auth/discord", forwardedFor: "203.0.113.1")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await Send(HttpMethod.Get, "/api/auth/discord", forwardedFor: "203.0.113.2")).StatusCode);
        // Only the last hop, added by our own proxy, counts. Earlier entries are client-supplied.
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Send(HttpMethod.Get, "/api/auth/discord", forwardedFor: "198.51.100.9, 203.0.113.1")).StatusCode);
    }

    [Theory]
    [InlineData("203.0.113.7", "203.0.113.7")]
    [InlineData("::ffff:203.0.113.7", "203.0.113.7")]
    [InlineData("2001:db8:1:2:3:4:5:6", "2001:db8:1:2::/64")]
    public void RateLimitKey_NormalizesAddress(string address, string expected) =>
        Assert.Equal(expected, RateLimitKeys.Normalize(IPAddress.Parse(address)));

    // --- Loadout data ---

    [Theory]
    [InlineData("""{"data":{"0":null}}""")]
    [InlineData("""{"data":null}""")]
    [InlineData("""{"data":{"0":{"999999999":4}}}""")]
    [InlineData("""{"data":{"0":{"-5":1}}}""")]
    [InlineData("""{"data":{"0":{"1":9}}}""")]
    [InlineData("""{"data":{"7":{"1":1}}}""")]
    public async Task Import_RejectsInvalidData(string body)
    {
        var (cookie, root) = await NewUser();
        var id = await Create("loadouts", cookie, root);
        var response = await Send(HttpMethod.Post, $"/api/loadouts/{id}/import", cookie, JsonDocument.Parse(body).RootElement);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Import_RejectsOversizedData_ButKeepsUnknownActionIds()
    {
        var (cookie, root) = await NewUser();
        var id = await Create("loadouts", cookie, root);
        var all = Enumerable.Range(0, 10000).ToDictionary(i => i.ToString(), _ => 4);
        var tooBig = await Send(HttpMethod.Post, $"/api/loadouts/{id}/import", cookie, new { data = new Dictionary<string, object> { ["0"] = all, ["1"] = all } });
        Assert.Equal(HttpStatusCode.BadRequest, tooBig.StatusCode);

        await SendOk(HttpMethod.Post, $"/api/loadouts/{id}/import", cookie, new { data = new Dictionary<string, object> { ["2"] = new Dictionary<string, int?> { ["5000"] = 3, ["1"] = null } } });
        var exported = await SendOk(HttpMethod.Get, $"/api/loadouts/{id}/export", cookie);
        Assert.Equal(3, exported.GetProperty("2").GetProperty("5000").GetInt32());
    }

    // --- Shares ---

    [Fact]
    public async Task RevokedShare_StopsWorkingImmediately()
    {
        var (cookie, root) = await NewUser();
        var (shareId, url) = await ShareFolder(cookie, await Create("folders", cookie, root));
        await SendOk(HttpMethod.Get, url);
        await SendOk(HttpMethod.Delete, $"/api/folder-shares/{shareId}", cookie);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, url)).StatusCode);
    }

    [Fact]
    public async Task LoadoutMovedOutOfSharedFolder_IsNoLongerShared()
    {
        var (cookie, root) = await NewUser();
        var folder = await Create("folders", cookie, root);
        var loadout = await Create("loadouts", cookie, folder);
        var (_, url) = await ShareFolder(cookie, folder);
        await SendOk(HttpMethod.Get, $"{url}/loadout/{loadout}");
        await SendOk(HttpMethod.Put, $"/api/loadouts/{loadout}/folder", cookie, new { folderId = root });
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"{url}/loadout/{loadout}")).StatusCode);
    }

    [Fact]
    public async Task CachedShare_DoesNotOutliveItsExpiry_AndIgnoresQueryString()
    {
        var (cookie, root) = await NewUser();
        var (shareId, url) = await ShareFolder(cookie, await Create("folders", cookie, root));
        await SetFolderShareExpiry(shareId, DateTime.UtcNow.AddSeconds(3));
        await SendOk(HttpMethod.Get, url);
        var cached = await Send(HttpMethod.Get, $"{url}?x=1");
        Assert.NotNull(cached.Headers.Age); // Only cache hits carry an Age header
        await Task.Delay(TimeSpan.FromSeconds(3.5));
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Get, url)).StatusCode);
    }

    [Fact]
    public async Task ExpiredShare_DisappearsFromSavedLists()
    {
        var (owner, root) = await NewUser();
        var (saver, _) = await NewUser();
        var folder = await Create("folders", owner, root);
        await Create("loadouts", owner, folder, "inside");
        var (shareId, url) = await ShareFolder(owner, folder);
        await SendOk(HttpMethod.Post, $"{url}/save", saver);

        var saved = Assert.Single((await SendOk(HttpMethod.Get, "/api/saved-shares/unified", saver)).EnumerateArray());
        Assert.Equal("inside", saved.GetProperty("folderTree").GetProperty("loadouts")[0].GetProperty("name").GetString());

        await SetFolderShareExpiry(shareId, DateTime.UtcNow.AddMinutes(-1));
        Assert.Empty((await SendOk(HttpMethod.Get, "/api/saved-shares/unified", saver)).EnumerateArray());
    }

    // --- Sessions ---

    [Fact]
    public async Task Logout_InvalidatesCopiedCookie()
    {
        var name = Guid.NewGuid().ToString("N");
        var cookie = await Login(name);
        await SendOk(HttpMethod.Get, "/api/auth/me", cookie);
        await SendOk(HttpMethod.Post, "/api/auth/logout", cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, "/api/auth/me", cookie)).StatusCode);
        await SendOk(HttpMethod.Get, "/api/auth/me", await Login(name));
    }

    [Fact]
    public async Task DeletedAccount_InvalidatesOtherSessions()
    {
        var name = Guid.NewGuid().ToString("N");
        var first = await Login(name);
        var second = await Login(name);
        await SendOk(HttpMethod.Delete, "/api/auth/account", first);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, "/api/auth/me", second)).StatusCode);
    }

    [Fact]
    public void SessionCookie_IsLaxOutsideDevelopment()
    {
        using var production = new ApiFactory { EnvironmentName = "Production" };
        var options = production.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(CookieAuthenticationDefaults.AuthenticationScheme);
        Assert.Equal(SameSiteMode.Lax, options.Cookie.SameSite);
        Assert.Equal(CookieSecurePolicy.Always, options.Cookie.SecurePolicy);
    }

    // --- Input validation ---

    [Fact]
    public async Task Names_AreValidated()
    {
        var (cookie, root) = await NewUser();
        var id = await Create("loadouts", cookie, root, new string('n', 100));
        var tooLong = new string('n', 101);
        HttpResponseMessage[] responses =
        [
            await Send(HttpMethod.Post, "/api/folders", cookie, new { name = tooLong, parentId = root }),
            await Send(HttpMethod.Post, "/api/folders", cookie, new { parentId = root }),
            await Send(HttpMethod.Post, "/api/loadouts", cookie, new { name = tooLong, folderId = root }),
            await Send(HttpMethod.Put, $"/api/loadouts/{id}/name", cookie, new { name = " " }),
            await Send(HttpMethod.Post, "/api/settings/unlock-chapter", cookie, new { chapter = 1, explorationName = tooLong })
        ];
        Assert.All(responses, r => Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode));
    }

    [Fact]
    public async Task Settings_NullAndOutOfRangeCollections_AreCleaned()
    {
        var (cookie, root) = await NewUser();
        var saved = await SendOk(HttpMethod.Put, "/api/settings", cookie, new
        {
            unlockedChapters = new[] { 99, -1, 2 },
            favouriteActions = (int[]?)null,
            defaultSkillPriorities = new Dictionary<string, int> { ["1-0"] = 3, ["2-0"] = 50, [new string('k', 500)] = 1 }
        });
        Assert.Equal([0, 2], saved.GetProperty("unlockedChapters").EnumerateArray().Select(c => c.GetInt32()));
        Assert.Empty(saved.GetProperty("favouriteActions").EnumerateArray());
        Assert.Single(saved.GetProperty("defaultSkillPriorities").EnumerateObject());
        await Create("loadouts", cookie, root);
    }
}
