using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Mailvec.Mcp.Downloads;
using ModelContextProtocol.Protocol;
using static Mailvec.Mcp.Tests.Downloads.DownloadFactory;

namespace Mailvec.Mcp.Tests.Downloads;

/// <summary>
/// What an in-memory test server cannot show: a client that stops reading, and
/// the shipped fetch script run by real bash and curl against a real listener.
/// </summary>
public class DownloadSocketTests
{
    private static Uri Start(DownloadFactory factory)
    {
        // No port here: UseKestrel(0) rewrites the server's addresses after the host
        // is built, while Program is already starting it on another thread, and
        // throws if that start wins. Mcp:Port is 0, so the port is free anyway.
        factory.UseKestrel();
        factory.StartServer();
        return factory.ClientOptions.BaseAddress;
    }

    private static IssuedGrant Issue(DownloadFactory factory, byte[] bytes)
    {
        using var reservation = factory.Store.TryReserve()!;
        return reservation.Issue(bytes);
    }

    [Fact]
    public async Task A_client_that_stops_reading_is_cut_off_and_its_memory_released()
    {
        using var factory = new DownloadFactory(("Mcp:Download:PublicOrigin", "http://127.0.0.1"))
        {
            Limits = l => l with { SendDeadline = TimeSpan.FromSeconds(1) },
        };
        var address = Start(factory);
        var grant = Issue(factory, Binary(24 * 1024 * 1024)); // well past what the socket buffers absorb

        using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { ReceiveBufferSize = 4096 };
        await socket.ConnectAsync("127.0.0.1", address.Port);
        await socket.SendAsync(Encoding.ASCII.GetBytes(
            $"GET /download/{grant.Id} HTTP/1.1\r\nHost: 127.0.0.1\r\nAuthorization: MailvecDownload {grant.Token}\r\n\r\n"));

        var waited = Stopwatch.StartNew();
        while (factory.Store.SlotsInUse > 0 && waited.Elapsed < TimeSpan.FromSeconds(15)) await Task.Delay(50);

        factory.Store.SlotsInUse.ShouldBe(0);
        factory.Store.BytesInUse.ShouldBe(0);
        factory.Logs.ShouldContain(l => l.Contains("incomplete") && l.Contains("cause=deadline"));
    }

    [Fact]
    public void The_shipped_script_saves_a_verified_file()
    {
        using var run = new Script();
        var bytes = Binary(2_000_000);
        var grant = Issue(run.Factory, bytes);

        var (exit, output) = run.Fetch(grant);

        exit.ShouldBe(0, output);
        output.ShouldContain("Saved and verified");
        output.ShouldNotContain(grant.Token);
        Sha(File.ReadAllBytes(run.Out)).ShouldBe(Sha(bytes));
        if (!OperatingSystem.IsWindows())
            File.GetUnixFileMode(run.Out).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Directory.GetFiles(run.Dir).Length.ShouldBe(1, "no temporary file is left");
    }

    [Fact]
    public async Task The_script_runs_exactly_as_a_client_receives_it()
    {
        using var run = new Script();
        var bytes = Binary(5000);
        var id = run.Factory.Stage(bytes);

        var result = await run.Factory.CallAsync("create_attachment_download", new() { ["id"] = id, ["partIndex"] = 0 });

        var blocks = result.Content.OfType<TextContentBlock>().Select(b => b.Text).ToList();
        blocks.Count.ShouldBe(2);
        blocks[1].ShouldNotContain("\\u00", Case.Sensitive, "the model would have to undo the escaping by hand");
        var grant = JsonDocument.Parse(blocks[0]).RootElement;
        var (exit, output) = run.Fetch(
            new IssuedGrant(PathOf(grant).Split('/')[^1], TokenOf(grant), default, grant.GetProperty("sha256").GetString()!),
            script: blocks[1]);

        exit.ShouldBe(0, output);
        Sha(File.ReadAllBytes(run.Out)).ShouldBe(Sha(bytes));
    }

    [Fact]
    public void The_shipped_script_does_not_overwrite_a_file_that_appears_during_the_transfer()
    {
        using var run = new Script();
        var (exit, output) = run.Fetch(Issue(run.Factory, Binary(1000)),
            script: "curl() { printf keep > \"$out\"; command curl \"$@\"; }\n" + DownloadRecipe.Fetch);

        exit.ShouldBe(1);
        output.ShouldContain("Verified but not saved");
        File.ReadAllText(run.Out).ShouldBe("keep");
        Directory.GetFiles(run.Dir).Length.ShouldBe(1);
    }

    [Fact]
    public void The_shipped_script_keeps_nothing_when_the_hash_differs()
    {
        using var run = new Script();
        var (exit, output) = run.Fetch(Issue(run.Factory, Binary(1000)) with { Sha256 = new string('0', 64) });

        exit.ShouldBe(1);
        output.ShouldContain("Incomplete or altered");
        Directory.GetFiles(run.Dir).ShouldBeEmpty();
    }

    [Fact]
    public void The_shipped_script_explains_a_refused_grant_and_an_unreachable_host_differently()
    {
        using var run = new Script();
        var grant = Issue(run.Factory, Binary(1000));

        var (exit, output) = run.Fetch(grant, url: "http://127.0.0.1:1/download/x");
        exit.ShouldBe(1);
        output.ShouldContain("Never reached Mailvec");

        run.Fetch(grant).Exit.ShouldBe(0);
        File.Delete(run.Out);
        (exit, output) = run.Fetch(grant);
        exit.ShouldBe(1);
        output.ShouldContain("The grant was refused");
        Directory.GetFiles(run.Dir).ShouldBeEmpty();
    }

    [Fact]
    public void The_shipped_script_refuses_to_overwrite_and_does_not_spend_the_grant()
    {
        using var run = new Script();
        var grant = Issue(run.Factory, Binary(1000));
        File.WriteAllText(run.Out, "keep me");

        run.Fetch(grant).Output.ShouldContain("already exists");
        File.ReadAllText(run.Out).ShouldBe("keep me");

        File.Delete(run.Out);
        run.Fetch(grant).Exit.ShouldBe(0);
    }

    private sealed class Script : IDisposable
    {
        private readonly Uri _address;
        public DownloadFactory Factory { get; } = new(("Mcp:Download:PublicOrigin", "http://127.0.0.1"));
        // A space, because a user's directory may have one.
        public string Dir { get; } = Directory.CreateTempSubdirectory("mailvec fetch ").FullName;
        public string Out => Path.Combine(Dir, "report.pdf");

        public Script() => _address = Start(Factory);

        public (int Exit, string Output) Fetch(IssuedGrant grant, string? url = null, string? script = null)
        {
            url ??= $"http://127.0.0.1:{_address.Port}/download/{grant.Id}";
            var info = new ProcessStartInfo("bash")
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var name in info.Environment.Keys.Where(k => k.EndsWith("_proxy", StringComparison.OrdinalIgnoreCase)).ToList())
                info.Environment.Remove(name);
            using var process = Process.Start(info)!;
            process.StandardInput.Write($"url='{url}' token='{grant.Token}' sha='{grant.Sha256}' out='{Out}'\n{script ?? DownloadRecipe.Fetch}\n");
            process.StandardInput.Close();
            var error = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(30_000).ShouldBeTrue();
            return (process.ExitCode, output + error.Result);
        }

        public void Dispose()
        {
            Factory.Dispose();
            Directory.Delete(Dir, recursive: true);
        }
    }
}
