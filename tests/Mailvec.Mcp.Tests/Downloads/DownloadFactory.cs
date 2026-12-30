using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mailvec.Core.Data;
using Mailvec.Core.Options;
using Mailvec.Core.Parsing;
using Mailvec.Mcp.Downloads;
using Mailvec.Mcp.Tests.Tools;
using Mailvec.Parsing.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Mailvec.Mcp.Tests.Downloads;

/// <summary>The real server with downloads on, a synthetic Maildir, a movable clock, and every log line captured.</summary>
internal sealed class DownloadFactory : WebApplicationFactory<Program>
{
    public const string Marker = "SYNTHETIC-ATTACHMENT-CONTENT";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mailvec-download-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string?> _settings;

    public DownloadFactory(params (string Key, string? Value)[] settings)
    {
        Directory.CreateDirectory(Cur);
        _settings = new()
        {
            ["Archive:DatabasePath"] = Path.Combine(_root, "archive.sqlite"),
            ["Ingest:MaildirRoot"] = MaildirRoot,
            ["Ollama:BaseUrl"] = "http://127.0.0.1:1",
            ["Fastmail:AccountId"] = "",
            ["Mcp:Port"] = "0",
            ["Mcp:Download:Enabled"] = "true",
            ["Mcp:Download:PublicOrigin"] = "http://localhost",
        };
        foreach (var (key, value) in settings) _settings[key] = value;
    }

    public string MaildirRoot => Path.Combine(_root, "mail", "Test");
    private string Cur => Path.Combine(MaildirRoot, "INBOX", "cur");
    public FaultingParser Parser { get; } = new();
    public Clock Time { get; } = new();
    public ConcurrentQueue<string> Logs { get; } = new();
    public IPAddress RemoteIp { get; set; } = IPAddress.Loopback;
    public Func<DownloadLimits, DownloadLimits> Limits { get; init; } = l => l;
    public Action<IServiceCollection>? Configure { get; init; }
    public DownloadGrantStore Store => Services.GetRequiredService<DownloadGrantStore>();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Both, for the reason on McpSurfaceTests.WithConfig: registration
        // reads configuration before Build, the options after it.
        foreach (var (key, value) in _settings) builder.UseSetting(key, value);
        builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(_settings));
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IStartupFilter>(new RemoteIpStartupFilter(() => RemoteIp));
            services.Replace(ServiceDescriptor.Singleton<IMailParser>(Parser));
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(Time));
            services.Replace(ServiceDescriptor.Singleton<ILoggerFactory>(_ =>
                LoggerFactory.Create(l => l.SetMinimumLevel(LogLevel.Debug).AddProvider(new QueueProvider(Logs)))));
            if (services.Any(d => d.ServiceType == typeof(DownloadLimits)))
            {
                var max = long.Parse(_settings.GetValueOrDefault("Mcp:Download:MaxBytes") ?? (25 * 1024 * 1024).ToString());
                services.Replace(ServiceDescriptor.Singleton(Limits(new DownloadLimits(max))));
            }
            Configure?.Invoke(services);
        });
    }

    /// <summary>Write a synthetic message with one base64 attachment and index its row. Returns the message id.</summary>
    public long Stage(byte[] content, string fileName = "report.pdf", string contentType = "application/pdf",
        string? eml = null, string maildirPath = "INBOX/cur", bool writeFile = true)
    {
        _ = Services; // migrates the database
        var key = Guid.NewGuid().ToString("N");
        eml ??= $"""
            Message-ID: <{key}@example.com>
            From: sender@example.com
            To: owner@example.com
            Subject: synthetic
            MIME-Version: 1.0
            Content-Type: multipart/mixed; boundary="b1"

            --b1
            Content-Type: text/plain

            See attached.
            --b1
            Content-Type: {contentType}
            Content-Disposition: attachment; filename="{fileName}"
            Content-Transfer-Encoding: base64

            {Convert.ToBase64String(content, Base64FormattingOptions.InsertLineBreaks)}
            --b1--
            """;
        if (writeFile) File.WriteAllText(Path.Combine(Cur, key), eml);
        var repo = new MessageRepository(new ConnectionFactory(Microsoft.Extensions.Options.Options.Create(
            new ArchiveOptions { DatabasePath = _settings["Archive:DatabasePath"]! })));
        return repo.Upsert(
            Helpers.Sample($"{key}@example.com", attachments: [new ParsedAttachment(0, fileName, contentType, content.Length)]),
            "INBOX", maildirPath, key, DateTimeOffset.UtcNow).Id;
    }

    public async Task<CallToolResult> CallAsync(string tool, Dictionary<string, object?> args)
    {
        await using var client = await ConnectAsync();
        return await client.CallToolAsync(tool, args);
    }

    public async Task<McpClient> ConnectAsync()
    {
        var http = CreateClient();
        return await McpClient.CreateAsync(new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "/") }, http));
    }

    public async Task<JsonElement> PrepareAsync(long id, int partIndex = 0)
    {
        var result = await CallAsync("create_attachment_download", new() { ["id"] = id, ["partIndex"] = partIndex });
        var text = result.Content.OfType<TextContentBlock>().First().Text;
        result.IsError.ShouldNotBe(true, text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    public async Task<string> PrepareErrorAsync(long id, int partIndex = 0)
    {
        var result = await CallAsync("create_attachment_download", new() { ["id"] = id, ["partIndex"] = partIndex });
        result.IsError.ShouldBe(true);
        return result.Content.OfType<TextContentBlock>().First().Text;
    }

    public async Task<HttpResponseMessage> FetchAsync(string path, string? token, HttpMethod? method = null, string? host = null)
    {
        using var client = CreateClient();
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, path);
        if (host is not null) request.Headers.Host = host;
        if (token is not null) request.Headers.TryAddWithoutValidation("Authorization", $"MailvecDownload {token}");
        return await client.SendAsync(request);
    }

    public static string PathOf(JsonElement grant) => new Uri(grant.GetProperty("downloadUrl").GetString()!).AbsolutePath;
    public static string TokenOf(JsonElement grant) => grant.GetProperty("token").GetString()!;
    public static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static byte[] Binary(int length)
    {
        var bytes = new byte[length];
        new Random(42).NextBytes(bytes);
        return bytes;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing) return;
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    /// <summary>Real time plus an offset; timers created through it fire when the offset passes them.</summary>
    internal sealed class Clock : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];
        private TimeSpan _offset;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + _offset;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, () => callback(state), GetUtcNow() + dueTime,
                System.CreateTimer(callback, state, dueTime, period));
            lock (_timers) _timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            _offset += by;
            List<ManualTimer> due;
            lock (_timers) due = _timers.Where(t => t.Due <= GetUtcNow()).ToList();
            foreach (var t in due) t.Fire();
        }

        private void Remove(ManualTimer t) { lock (_timers) _timers.Remove(t); }

        private sealed class ManualTimer(Clock clock, Action fire, DateTimeOffset due, ITimer inner) : ITimer
        {
            public DateTimeOffset Due => due;
            public void Fire() { clock.Remove(this); fire(); }
            public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);
            public void Dispose() { clock.Remove(this); inner.Dispose(); }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class QueueProvider(ConcurrentQueue<string> lines) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new QueueLogger(categoryName, lines);
        public void Dispose() { }

        private sealed class QueueLogger(string category, ConcurrentQueue<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                lines.Enqueue($"{logLevel} {category} {formatter(state, exception)} {exception}");
        }
    }
}
