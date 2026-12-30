using System.Net;
using System.Text;
using Mailvec.Core.Options;
using Mailvec.Mcp.Downloads;
using Mailvec.Mcp.Tests.Tools;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using ModelContextProtocol.Protocol;
using static Mailvec.Mcp.Tests.Downloads.DownloadFactory;

namespace Mailvec.Mcp.Tests.Downloads;

public class DownloadRouteTests
{
    public static TheoryData<string, string, int> Files() => new()
    {
        { "quote.pdf", "application/pdf", 0 },
        { "firmware.bin", "application/octet-stream", 3_000_001 },
        { "empty.dat", "application/octet-stream", -1 },
    };

    [Theory]
    [MemberData(nameof(Files))]
    public async Task The_fetched_bytes_are_the_attached_bytes(string name, string type, int length)
    {
        var original = length switch
        {
            0 => File.ReadAllBytes(Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures"), "*.pdf", SearchOption.AllDirectories).First()),
            -1 => [],
            _ => Binary(length),
        };
        using var factory = new DownloadFactory();
        var grant = await factory.PrepareAsync(factory.Stage(original, name, type));

        grant.GetProperty("sizeBytes").GetInt64().ShouldBe(original.Length);
        grant.GetProperty("sha256").GetString().ShouldBe(Sha(original));
        grant.GetProperty("fileName").GetString().ShouldBe(name);

        using var response = await factory.FetchAsync(PathOf(grant), TokenOf(grant));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var received = await response.Content.ReadAsByteArrayAsync();
        Sha(received).ShouldBe(Sha(original));
        response.Content.Headers.ContentLength.ShouldBe(original.Length);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/octet-stream");
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        factory.Store.BytesInUse.ShouldBe(0);
        factory.Store.SlotsInUse.ShouldBe(0);
    }

    [Fact]
    public async Task Every_refusal_is_the_same_empty_404()
    {
        using var factory = new DownloadFactory(("Mcp:AllowedHosts:0", "other.example.com"));
        var id = factory.Stage(Binary(100));

        var used = await factory.PrepareAsync(id);
        (await factory.FetchAsync(PathOf(used), TokenOf(used))).StatusCode.ShouldBe(HttpStatusCode.OK);
        var expired = await factory.PrepareAsync(id);
        factory.Time.Advance(TimeSpan.FromMinutes(6));
        var live = await factory.PrepareAsync(id);
        var good = TokenOf(live);
        var path = PathOf(live);
        var wrong = new string('a', 64);

        var attempts = new Dictionary<string, Func<Task<HttpResponseMessage>>>
        {
            ["reused"] = () => factory.FetchAsync(PathOf(used), TokenOf(used)),
            ["expired"] = () => factory.FetchAsync(PathOf(expired), TokenOf(expired)),
            ["unknown id"] = () => factory.FetchAsync("/download/" + wrong, good),
            ["wrong token"] = () => factory.FetchAsync(path, wrong),
            ["malformed token"] = () => factory.FetchAsync(path, "nope"),
            ["upper-case token"] = () => factory.FetchAsync(path, good.ToUpperInvariant() + "A"),
            ["no token"] = () => factory.FetchAsync(path, null),
            ["malformed id"] = () => factory.FetchAsync("/download/x", good),
            ["no id"] = () => factory.FetchAsync("/download", good),
            ["extra segment"] = () => factory.FetchAsync(path + "/x", good),
            ["encoded slash"] = () => factory.FetchAsync("/download/..%2Fhealth", good),
            ["post"] = () => factory.FetchAsync(path, good, HttpMethod.Post),
            ["head"] = () => factory.FetchAsync(path, good, HttpMethod.Head),
            ["another allowed host"] = () => factory.FetchAsync(path, good, host: "other.example.com"),
        };

        string? first = null;
        foreach (var (name, send) in attempts)
        {
            using var response = await send();
            response.StatusCode.ShouldBe(HttpStatusCode.NotFound, name);
            var body = await response.Content.ReadAsStringAsync();
            var seen = body + "|" + string.Join("\n", response.Headers.Concat(response.Content.Headers)
                .Where(h => h.Key != "Date").OrderBy(h => h.Key).Select(h => $"{h.Key}: {string.Join(",", h.Value)}"));
            first ??= seen;
            seen.ShouldBe(first, $"'{name}' is distinguishable from the other refusals");
            body.ShouldBeEmpty(name);
            // The operator's probe looks for this to recognise Mailvec's own 404.
            response.Headers.CacheControl!.ToString().ShouldContain("no-store", Case.Sensitive, name);
        }

        // None of that spent the live grant, and the log does tell them apart.
        (await factory.FetchAsync(path, good)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var log = string.Join("\n", factory.Logs);
        log.ShouldContain("download refused: already used");
        log.ShouldContain("download refused: expired");
        log.ShouldContain("download refused: unknown");
        log.ShouldContain("download refused: wrong token");
    }

    [Fact]
    public async Task Concurrent_fetches_of_one_grant_yield_one_success()
    {
        using var factory = new DownloadFactory();
        var grant = await factory.PrepareAsync(factory.Stage(Binary(500_000)));

        var responses = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() => factory.FetchAsync(PathOf(grant), TokenOf(grant)))));

        responses.Count(r => r.StatusCode == HttpStatusCode.OK).ShouldBe(1);
        responses.Count(r => r.StatusCode == HttpStatusCode.NotFound).ShouldBe(15);
    }

    [Fact]
    public async Task With_the_feature_off_the_tool_and_the_route_do_not_exist()
    {
        using var factory = new DownloadFactory(("Mcp:Download:Enabled", "false"));
        await using var client = await factory.ConnectAsync();

        (await client.ListToolsAsync()).Select(t => t.Name).ShouldNotContain("create_attachment_download");
        (await factory.FetchAsync("/download/" + new string('a', 64), new string('b', 64))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        Routes(factory).ShouldNotContain(r => r.Contains("download"));

        var id = factory.Stage(Binary(10));
        ViewText(await factory.CallAsync("view_attachment", new() { ["id"] = id, ["partIndex"] = 0 }))
            .ShouldNotContain("create_attachment_download");
    }

    [Fact]
    public async Task View_attachment_points_at_the_tool_when_it_exists()
    {
        using var factory = new DownloadFactory();
        var id = factory.Stage(Binary(10));

        var text = ViewText(await factory.CallAsync("view_attachment", new() { ["id"] = id, ["partIndex"] = 0 }));

        text.ShouldContain("can't be shown inline");
        text.ShouldContain("create_attachment_download");
    }

    [Fact]
    public void One_catch_all_is_the_only_thing_mapped_under_the_prefix()
    {
        // Everything under it reaches the server without a login.
        using var factory = new DownloadFactory();
        Routes(factory).Where(r => r.Contains("download")).ShouldBe(["/download/{**rest}"]);
    }

    [Fact]
    public async Task A_caller_on_a_denied_network_is_refused_and_the_grant_survives()
    {
        using var factory = new DownloadFactory(("Mcp:DeniedNetworks:0", "172.31.255.0/24"));
        var grant = await factory.PrepareAsync(factory.Stage(Binary(100)));

        factory.RemoteIp = IPAddress.Parse("172.31.255.9");
        (await factory.FetchAsync(PathOf(grant), TokenOf(grant))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        factory.RemoteIp = IPAddress.Loopback;
        (await factory.FetchAsync(PathOf(grant), TokenOf(grant))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Behind_Access_the_grant_opens_the_download_and_nothing_else()
    {
        // The production shape: a Bypass on /download, so requests arrive from
        // the tunnel with no assertion. Everything else must refuse them.
        using var factory = new DownloadFactory(
            ("Mcp:BindAddress", "0.0.0.0"),
            ("Mcp:AllowedHosts:0", "mail.example.com"),
            ("Mcp:Download:PublicOrigin", "https://mail.example.com"),
            ("Mcp:RestrictHealthToLoopback", "false"),
            ("Mcp:Access:Enabled", "true"),
            ("Mcp:Access:TeamDomain", "https://mailvec-test.cloudflareaccess.com"),
            ("Mcp:Access:Audience", "owner-aud"))
        {
            RemoteIp = IPAddress.Parse("172.18.0.7"),
            Configure = services => services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, o =>
            {
                var configuration = new OpenIdConnectConfiguration();
                configuration.SigningKeys.Add(new Microsoft.IdentityModel.Tokens.RsaSecurityKey(System.Security.Cryptography.RSA.Create(2048)) { KeyId = "k" });
                o.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
            }),
        };
        var content = Binary(1000);
        _ = factory.Services;
        using var reservation = factory.Store.TryReserve()!;
        var grant = reservation.Issue(content);

        foreach (var path in new[] { "/", "/health", "/up" })
        {
            (await factory.FetchAsync(path, grant.Token, path == "/" ? HttpMethod.Post : null, "mail.example.com"))
                .StatusCode.ShouldBe(HttpStatusCode.Unauthorized, path);
        }

        using var response = await factory.FetchAsync("/download/" + grant.Id, grant.Token, host: "mail.example.com");
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        Sha(await response.Content.ReadAsByteArrayAsync()).ShouldBe(Sha(content));
    }

    [Fact]
    public async Task Tokens_names_and_content_never_reach_the_log()
    {
        // With the opt-in call log on, at Debug, for a whole successful and a
        // whole refused exchange.
        using var factory = new DownloadFactory(("Mcp:LogToolCalls", "true"));
        var id = factory.Stage(Encoding.ASCII.GetBytes(Marker), "private-name.bin", "application/octet-stream");
        var grant = await factory.PrepareAsync(id);
        (await factory.FetchAsync(PathOf(grant), new string('c', 64))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await factory.FetchAsync(PathOf(grant), TokenOf(grant))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await factory.FetchAsync(PathOf(grant), TokenOf(grant))).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var log = string.Join("\n", factory.Logs);
        log.ShouldContain($"issued message={id} partIndex=0"); // the capture works
        log.ShouldContain("sent bytes=");
        log.ShouldNotContain(TokenOf(grant));
        log.ShouldNotContain(new string('c', 64));
        log.ShouldNotContain(Marker);
        log.ShouldNotContain(Convert.ToBase64String(Encoding.ASCII.GetBytes(Marker)));
        log.ShouldNotContain("private-name");
    }

    [Fact]
    public async Task Refusal_logging_is_capped()
    {
        using var factory = new DownloadFactory();
        for (var i = 0; i < 50; i++) await factory.FetchAsync("/download/x", null);

        factory.Logs.Count(l => l.Contains("download refused:")).ShouldBe(20);
        factory.Logs.Count(l => l.Contains("not logging the rest")).ShouldBe(1);
    }

    internal static string ViewText(CallToolResult result) => result.Content.OfType<TextContentBlock>().First().Text;

    private static IEnumerable<string> Routes(DownloadFactory factory) =>
        factory.Services.GetServices<EndpointDataSource>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .Select(e => e.RoutePattern.RawText ?? "");
}
