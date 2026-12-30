using Mailvec.Core.Options;
using Mailvec.Mcp.Downloads;

namespace Mailvec.Mcp.Tests.Downloads;

public class DownloadGrantStoreTests
{
    private readonly DownloadFactory.Clock _time = new();

    private DownloadGrantStore Store(long max = 1000) => new(new DownloadLimits(max), _time);

    [Fact]
    public void Concurrent_reservations_never_exceed_the_budget()
    {
        var store = Store();
        var reservations = Enumerable.Range(0, 64).AsParallel().WithDegreeOfParallelism(16)
            .Select(_ => store.TryReserve()).Where(r => r is not null).ToList();

        reservations.Count.ShouldBe(2);
        store.BytesInUse.ShouldBe(2000);
        reservations.ForEach(r => r!.Dispose());
        store.BytesInUse.ShouldBe(0);
        store.SlotsInUse.ShouldBe(0);
    }

    [Fact]
    public void Small_files_are_counted_at_their_real_size_up_to_the_grant_limit()
    {
        var store = Store();
        for (var i = 0; i < 4; i++) store.TryReserve().ShouldNotBeNull().Issue(new byte[10]);

        store.BytesInUse.ShouldBe(40);
        store.TryReserve().ShouldBeNull();
    }

    [Fact]
    public void A_claimed_grant_counts_until_its_send_ends()
    {
        var store = Store();
        var grant = store.TryReserve()!.Issue(new byte[1000]);
        store.TryClaim(grant.Id, grant.Token, out var claim, out _).ShouldBeTrue();

        // Expiry must not free bytes a send still holds, nor free them twice.
        _time.Advance(TimeSpan.FromMinutes(6));
        store.BytesInUse.ShouldBe(1000);
        claim!.Dispose();
        claim.Dispose();
        store.BytesInUse.ShouldBe(0);
        store.SlotsInUse.ShouldBe(0);
    }

    [Fact]
    public async Task A_grant_is_freed_even_when_the_clock_steps_back_past_its_timer()
    {
        var store = new DownloadGrantStore(new DownloadLimits(1000)
        {
            Lifetime = TimeSpan.FromMilliseconds(100), SweepInterval = TimeSpan.FromMilliseconds(50),
        }, _time);
        store.TryReserve()!.Issue(new byte[1000]);
        _time.Advance(TimeSpan.FromMilliseconds(-400)); // its timer now fires before it has expired

        for (var i = 0; i < 100 && store.SlotsInUse > 0; i++) await Task.Delay(50);

        store.SlotsInUse.ShouldBe(0);
        store.BytesInUse.ShouldBe(0);
    }

    [Fact]
    public void A_second_decode_waits_and_then_gives_up()
    {
        var store = new DownloadGrantStore(new DownloadLimits(1000) { DecodeWait = TimeSpan.FromMilliseconds(50) }, _time);
        using (store.TryEnterDecode().ShouldNotBeNull()) store.TryEnterDecode().ShouldBeNull();
        store.TryEnterDecode().ShouldNotBeNull().Dispose();
    }

    public static TheoryData<string, McpOptions, string?> Configurations()
    {
        static McpOptions With(Action<McpOptions> change)
        {
            var o = new McpOptions
            {
                AllowedHosts = ["mail.example.com"],
                Access = new() { Enabled = true },
                Download = new() { Enabled = true, PublicOrigin = "https://mail.example.com" },
            };
            change(o);
            return o;
        }
        return new()
        {
            { "public with Access", With(_ => { }), null },
            { "trailing slash", With(o => o.Download.PublicOrigin += "/"), null },
            { "off, so nothing is checked", With(o => { o.Download.Enabled = false; o.Download.PublicOrigin = ""; }), null },
            { "loopback without Access", With(o => { o.Access.Enabled = false; o.Download.PublicOrigin = "http://127.0.0.1:3333"; }), null },
            { "no origin", With(o => o.Download.PublicOrigin = ""), "PublicOrigin is empty" },
            { "public without Access", With(o => o.Access.Enabled = false), "Mcp:Access:Enabled is false" },
            { "public over http", With(o => o.Download.PublicOrigin = "http://mail.example.com"), "must use https" },
            { "origin with a path", With(o => o.Download.PublicOrigin = "https://mail.example.com/x"), "not a bare origin" },
            { "origin with credentials", With(o => o.Download.PublicOrigin = "https://a:b@mail.example.com"), "not a bare origin" },
            { "not a URL", With(o => o.Download.PublicOrigin = "mail.example.com"), "not a bare origin" },
            { "host not allowlisted", With(o => o.AllowedHosts = []), "Mcp:AllowedHosts" },
            { "tool disabled by name", With(o => o.DisabledTools = ["create_attachment_download"]), "Mcp:DisabledTools" },
            { "limit too high", With(o => o.Download.MaxBytes = 33L * 1024 * 1024), "Mcp:Download:MaxBytes" },
            { "limit zero", With(o => o.Download.MaxBytes = 0), "Mcp:Download:MaxBytes" },
        };
    }

    [Theory]
    [MemberData(nameof(Configurations))]
    public void Incoherent_settings_are_named(string name, McpOptions options, string? expected)
    {
        var problem = DownloadConfiguration.Problem(options);
        if (expected is null) problem.ShouldBeNull(name);
        else problem.ShouldNotBeNull(name).ShouldContain(expected);
    }

    [Fact]
    public void An_incoherent_configuration_refuses_to_start()
    {
        using var factory = new DownloadFactory(
            ("Mcp:AllowedHosts:0", "mail.example.com"),
            ("Mcp:Download:PublicOrigin", "https://mail.example.com"));
        Should.Throw<InvalidOperationException>(() => factory.Services).Message.ShouldContain("Mcp:Access:Enabled is false");
    }

    [Fact]
    public void A_flag_set_only_through_the_options_pipeline_refuses_to_start()
    {
        // The tool list is fixed before the options exist; a route without
        // the tool, or the reverse, must not boot quietly.
        using var factory = new DownloadFactory(("Mcp:Download:Enabled", "false"))
        {
            Configure = s => Microsoft.Extensions.DependencyInjection.OptionsServiceCollectionExtensions
                .PostConfigure<McpOptions>(s, o => o.Download.Enabled = true),
        };
        Should.Throw<InvalidOperationException>(() => factory.Services).Message.ShouldContain("would disagree");
    }
}
