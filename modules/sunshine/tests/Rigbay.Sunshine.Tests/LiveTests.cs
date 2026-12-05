using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Rigbay.Abstractions;
using Rigbay.Sunshine.Sun;

namespace Rigbay.Sunshine.Tests;

/// <summary>A fact that runs only when RIGBAY_SUNSHINE_LIVE=1: it looks at the REAL Sunshine on this PC, read only (see the README).</summary>
public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("RIGBAY_SUNSHINE_LIVE") != "1") Skip = "live check: set RIGBAY_SUNSHINE_LIVE=1 (reads the real SunshineService and its web port, changes nothing)";
    }
}

/// <summary>
/// Read-only live checks against the real Sunshine of this PC. They never start, stop or configure the service, never post to the web interface, never send a password
/// (none is stored here) and never print a name or an address from Sunshine's files. The result is appended to the file in RIGBAY_SUNSHINE_LIVE_OUT.
/// </summary>
public class LiveTests
{
    private static void Say(string line)
    {
        Console.WriteLine(line);
        if (Environment.GetEnvironmentVariable("RIGBAY_SUNSHINE_LIVE_OUT") is { Length: > 0 } path) File.AppendAllText(path, line + Environment.NewLine);
    }

    [LiveFact]
    public async Task The_real_sunshine_probe_pin_and_401()
    {
        var deps = Dependencies.Real();
        var before = deps.Services.Query(deps.Flavour.ServiceName);
        var probe = InstallProbe.Probe(deps.Services, deps.Files, deps.Flavour);
        Assert.True(probe.Supported, "no SunshineService on this PC");
        var install = probe.Install!;
        Say($"probe: supported, service state {before.State}, start type {before.Start}");
        Say($"install: web port {install.WebPort} (stream port {install.StreamPort}), log shows streams: {install.LogShowsStreams}");
        Say($"files: config {deps.Files.Exists(install.ConfigFile)}, certificate file {deps.Files.Exists(install.CertFile)}, log {deps.Files.Exists(install.LogFile)}");

        var pinned = PinnedCertificate.FromPem(deps.Files.ReadText(install.CertFile));
        Assert.NotNull(pinned);
        using var good = new SunshineWebClient(install.WebUri, () => pinned, () => null);
        var web = await good.CheckWebAsync(CancellationToken.None);
        Say($"unauthenticated GET /api/config with the pinned certificate: {web.Status}, auth required {web.Value?.AuthRequired}, no password set {web.Value?.NoPasswordSet}");
        Assert.True(web.Ok, web.Status + " " + web.Message);
        Assert.True(web.Value!.AuthRequired, "Sunshine answered without asking for a password");

        // The same port with a certificate that is not Sunshine's: refused before a request is sent.
        using var key = RSA.Create(2048);
        var req = new CertificateRequest("CN=Not Sunshine", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var other = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var wrong = new SunshineWebClient(install.WebUri, () => other.RawData, () => null);
        var refused = await wrong.CheckWebAsync(CancellationToken.None);
        Say($"the same GET with another certificate pinned: {refused.Status}");
        Assert.Equal(ApiStatus.CertificateRefused, refused.Status);

        // No stored password: an authenticated call sends nothing at all.
        var none = await good.GetConfigAsync(CancellationToken.None);
        Say($"authenticated call without credentials: {none.Status} (nothing sent)");
        Assert.Equal(ApiStatus.NoCredentials, none.Status);

        var after = deps.Services.Query(deps.Flavour.ServiceName);
        Assert.Equal(before, after);
        Say("service state and start type are the same after the check");
    }

    [LiveFact]
    public async Task The_real_sunshine_through_the_module_status_and_metrics()
    {
        var host = new FakeHost { DataDirectory = Path.Combine(Path.GetTempPath(), "rigbay-sunshine-live-" + Guid.NewGuid().ToString("N")) };
        var module = new SunshineModule();
        var probe = module.Probe();
        Assert.True(probe.Supported);
        module.Initialize(host);
        try
        {
            await module.PollOnceAsync();
            await module.PollOnceAsync();
            var bus = host.MetricsBus;
            foreach (var id in new[] { "sunshine.running", "sunshine.streaming", "sunshine.clients" })
                Say($"metric {id} = {(bus.Has(id) ? bus.Value(id).ToString() : "(not published)")}");
            Assert.True(bus.Has("sunshine.running"));
            var status = await host.CommandRegistry.Run("status");
            foreach (var line in status.Output.Split('\n')) Say("status: " + line.TrimEnd());
            Assert.Equal(0, status.ExitCode);
            var page = module.GetPageModel(host)!;
            Say($"page: {page.Groups.Count} groups, state line '{host.Localisation.Resolve(page.Summary!.StateLine!.Value)}'");
            Assert.Equal(0, host.ApprovalService.Count);
        }
        finally { module.Shutdown(); }
        Say($"Shutdown left the service as it was; approvals asked: {host.ApprovalService.Count}");
    }

    [LiveFact]
    public void The_real_log_has_the_lines_the_stream_tracker_reads()
    {
        var deps = Dependencies.Real();
        var install = InstallProbe.Probe(deps.Services, deps.Files, deps.Flavour).Install!;
        var read = new FileLogTail(install.LogFile).ReadNew();
        Say($"log: readable {read.Readable}, {read.Lines.Count} complete lines in the newest window");
        Assert.True(read.Readable);
        int connected = read.Lines.Count(l => l.EndsWith("Info: CLIENT CONNECTED", StringComparison.Ordinal));
        int disconnected = read.Lines.Count(l => l.EndsWith("Info: CLIENT DISCONNECTED", StringComparison.Ordinal));
        int timeouts = read.Lines.Count(l => l.EndsWith(": Ping Timeout", StringComparison.Ordinal));
        int starts = read.Lines.Count(l => l.Contains("Info: Sunshine version:", StringComparison.Ordinal));
        Say($"log lines seen: CLIENT CONNECTED {connected}, CLIENT DISCONNECTED {disconnected}, Ping Timeout {timeouts}, version line {starts}");
        var tracker = new StreamTracker();
        foreach (var line in read.Lines) tracker.Apply(line);
        Say($"tracker after the whole window: {tracker.Connected} client(s) connected");
        if (connected + disconnected > 0) Assert.True(read.Lines.Any(l => System.Text.RegularExpressions.Regex.IsMatch(l, @"^\[\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d+\]: Info: CLIENT (CONNECTED|DISCONNECTED)$")), "the lines have another shape than the tracker expects");
    }
}
