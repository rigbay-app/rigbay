using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Rigbay.Sunshine.Sun;

namespace Rigbay.Sunshine.Tests;

/// <summary>The probe, the configuration reader, the stream tracker, the log tail, the service manager and the settings table: no host, no network.</summary>
public class ProbeTests
{
    private static ServiceSnapshot Service(string imagePath) => new(true, ServiceState.Running, StartKind.Automatic, imagePath);

    [Fact]
    public void No_service_is_not_supported_and_offers_nothing()
    {
        var w = new World();
        w.Services.Remove();
        var outcome = InstallProbe.Probe(w.Services, w.Files, SunshineFlavour.Sunshine);
        Assert.False(outcome.Supported);
        Assert.Equal("probe.no-service", outcome.ReasonKey);
        Assert.Null(outcome.Install);

        var module = new SunshineModule(w.Dependencies);
        var probe = module.Probe();
        Assert.False(probe.Supported);
        Assert.Equal("probe.no-service", probe.ReasonKey);
        Assert.Equal(0, w.Services.ChangeCalls);
    }

    [Fact]
    public void The_probe_only_asks_for_the_one_service_name_and_changes_nothing()
    {
        var w = new World();
        InstallProbe.Probe(w.Services, w.Files, SunshineFlavour.Sunshine);
        Assert.Equal("SunshineService", w.Services.LastName);
        Assert.Empty(w.Services.Calls);
    }

    [Fact]
    public void A_service_from_its_image_path_gives_the_install_folder_and_the_default_ports()
    {
        var w = new World();
        var install = InstallProbe.Probe(w.Services, w.Files, SunshineFlavour.Sunshine).Install!;
        Assert.Equal(@"C:\Sun", install.InstallDirectory);
        Assert.Equal(@"C:\Sun\config", install.ConfigDirectory);
        Assert.Equal(47989, install.StreamPort);
        Assert.Equal(47990, install.WebPort);
        Assert.Equal(new Uri("https://localhost:47990/"), install.WebUri);
        Assert.Equal(@"C:\Sun\config\credentials\cacert.pem", install.CertFile);
        Assert.Equal(@"C:\Sun\config\sunshine.log", install.LogFile);
        Assert.True(install.LogShowsStreams);
    }

    [Fact]
    public void The_port_the_certificate_and_the_log_come_from_the_configuration_file()
    {
        var w = new World();
        w.Files.Texts[@"C:\Sun\config\sunshine.conf"] = "# a comment\nport = 50000\ncert = my\\own.pem\nlog_path = D:\\logs\\sun.log\nmin_log_level = warning\n";
        var install = InstallProbe.Read(w.Services.Snapshot, w.Files, SunshineFlavour.Sunshine);
        Assert.Equal(50000, install.StreamPort);
        Assert.Equal(50001, install.WebPort);
        Assert.Equal(@"C:\Sun\config\my\own.pem", install.CertFile);
        Assert.Equal(@"D:\logs\sun.log", install.LogFile);
        Assert.False(install.LogShowsStreams);
    }

    [Theory]
    [InlineData("port = 80")]          // below 1024
    [InlineData("port = banana")]
    [InlineData("port = 70000")]
    public void A_port_that_cannot_be_right_is_the_default(string line)
    {
        var w = new World();
        w.Files.Texts[@"C:\Sun\config\sunshine.conf"] = line;
        Assert.Equal(47990, InstallProbe.Read(w.Services.Snapshot, w.Files, SunshineFlavour.Sunshine).WebPort);
    }

    [Fact]
    public void A_missing_configuration_file_is_all_defaults()
    {
        var w = new World();
        w.Files.Texts.Remove(@"C:\Sun\config\sunshine.conf");
        var install = InstallProbe.Read(w.Services.Snapshot, w.Files, SunshineFlavour.Sunshine);
        Assert.Equal(47990, install.WebPort);
        Assert.True(install.LogShowsStreams);
    }

    [Theory]
    [InlineData("\"C:\\Program Files\\Sunshine\\sunshine.exe\" --service", @"C:\Program Files\Sunshine\sunshine.exe")]
    [InlineData("C:\\Sun\\sunshine.exe", @"C:\Sun\sunshine.exe")]
    [InlineData("C:\\Sun\\sunshine.exe -x", @"C:\Sun\sunshine.exe")]
    [InlineData("", null)]
    public void The_program_of_an_image_path(string imagePath, string? expected)
    {
        Assert.Equal(expected, InstallProbe.ProgramOf(imagePath, new FakeFiles()));
    }

    [Fact]
    public void The_service_program_in_a_tools_folder_means_the_parent_is_the_install()
    {
        var w = new World();
        var install = InstallProbe.Read(Service("\"C:\\Sun\\tools\\sunshinesvc.exe\""), w.Files, SunshineFlavour.Sunshine);
        Assert.Equal(@"C:\Sun", install.InstallDirectory);
    }

    [Theory]
    [InlineData("info", true)]
    [InlineData("debug", true)]
    [InlineData("verbose", true)]
    [InlineData("2", true)]
    [InlineData("0", true)]
    [InlineData("warning", false)]
    [InlineData("3", false)]
    [InlineData("none", false)]
    public void Which_log_levels_show_the_connect_lines(string level, bool shows) => Assert.Equal(shows, LogLevels.ShowsInfo(level));

    [Fact]
    public void ConfParser_reads_key_value_lines()
    {
        var map = ConfParser.Parse("# x\n\nname = a = b\r\nempty =\n =novalue\nnoequals\nport=1\n");
        Assert.Equal("a = b", map["name"]);
        Assert.Equal("", map["empty"]);
        Assert.Equal("1", map["port"]);
        Assert.Equal(3, map.Count);
    }
}

public class StreamTrackerTests
{
    [Fact]
    public void Connect_and_disconnect_lines_count_clients()
    {
        var t = new StreamTracker();
        Assert.True(t.Apply(FakeLogTail.Connected()));
        Assert.True(t.Streaming);
        Assert.True(t.Apply(FakeLogTail.Connected(1)));
        Assert.Equal(2, t.Connected);
        t.Apply(FakeLogTail.Disconnected(2));
        Assert.Equal(1, t.Connected);
        t.Apply(FakeLogTail.Disconnected(3));
        Assert.False(t.Streaming);
    }

    [Fact]
    public void The_count_never_goes_below_zero()
    {
        var t = new StreamTracker();
        Assert.False(t.Apply(FakeLogTail.Disconnected()));
        Assert.Equal(0, t.Connected);
    }

    [Fact]
    public void A_ping_timeout_counts_as_a_client_that_left()
    {
        var t = new StreamTracker();
        t.Apply(FakeLogTail.Connected());
        t.Apply("[2026-12-05 10:00:09.000]: Info: 192.0.2.7: Ping Timeout");
        Assert.False(t.Streaming);
    }

    [Fact]
    public void A_new_start_line_forgets_everybody()
    {
        var t = new StreamTracker();
        t.Apply(FakeLogTail.Connected());
        t.Apply(FakeLogTail.Connected(1));
        t.Apply(FakeLogTail.Started);
        Assert.Equal(0, t.Connected);
    }

    [Theory]
    [InlineData("[2026-12-05 10:00:00.000]: Warning: CLIENT CONNECTED")]
    [InlineData("[2026-12-05 10:00:00.000]: Debug: CLIENT CONNECTED")]
    [InlineData("CLIENT CONNECTED")]
    [InlineData("[2026-12-05 10:00:00.000]: Info: CLIENT CONNECTED and more")]
    [InlineData("[2026-12-05 10:00:00.000]: Info: something else")]
    public void Lines_that_are_not_the_connect_line_change_nothing(string line)
    {
        var t = new StreamTracker();
        Assert.False(t.Apply(line));
        Assert.Equal(0, t.Connected);
    }
}

public sealed class LogTailTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rigbay-sunshine-test-" + Guid.NewGuid().ToString("N"));
    private string Log => Path.Combine(_dir, "sunshine.log");

    public LogTailTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private void Write(string text) => File.WriteAllText(Log, text, new UTF8Encoding(false));
    private void Append(string text) => File.AppendAllText(Log, text, new UTF8Encoding(false));

    [Fact]
    public void The_first_read_gives_the_lines_and_the_next_only_the_new_ones()
    {
        Write(FakeLogTail.Started + "\n" + FakeLogTail.Connected() + "\n");
        var tail = new FileLogTail(Log);
        var first = tail.ReadNew();
        Assert.True(first.Readable);
        Assert.Equal(2, first.Lines.Count);

        Append(FakeLogTail.Disconnected(5) + "\n");
        var second = tail.ReadNew();
        Assert.False(second.Restarted);
        Assert.Equal(new[] { FakeLogTail.Disconnected(5) }, second.Lines);
        Assert.Empty(tail.ReadNew().Lines);
    }

    [Fact]
    public void A_line_without_its_end_waits_until_it_is_complete()
    {
        Write(FakeLogTail.Started + "\n[2026-12-05 10:00:01.000]: Info: CLIENT CONN");
        var tail = new FileLogTail(Log);
        Assert.Single(tail.ReadNew().Lines);
        Append("ECTED\n");
        Assert.Equal(new[] { "[2026-12-05 10:00:01.000]: Info: CLIENT CONNECTED" }, tail.ReadNew().Lines);
    }

    [Fact]
    public void Windows_line_ends_are_trimmed()
    {
        Write(FakeLogTail.Started + "\r\n" + FakeLogTail.Connected() + "\r\n");
        Assert.All(new FileLogTail(Log).ReadNew().Lines, l => Assert.DoesNotContain('\r', l));
    }

    [Fact]
    public void A_log_that_is_replaced_starts_over()
    {
        Write(FakeLogTail.Started + "\n" + FakeLogTail.Connected() + "\n" + FakeLogTail.Connected(1) + "\n");
        var tail = new FileLogTail(Log);
        tail.ReadNew();

        // Sunshine restarted: a new file with another first line (here shorter than the old one, as after a rotation).
        File.Delete(Log);
        Write("[2026-12-05 11:30:00.000]: Info: Sunshine version: 2026.914.1\n");
        var read = tail.ReadNew();
        Assert.True(read.Restarted);
        Assert.Single(read.Lines);
    }

    [Fact]
    public void A_replacement_that_is_longer_with_another_beginning_is_still_a_new_log()
    {
        Write("[2026-12-05 09:00:00.000]: Info: Sunshine version: 2026.914.0\n");
        var tail = new FileLogTail(Log);
        tail.ReadNew();
        File.Delete(Log);
        Write("[2026-12-05 12:00:00.000]: Info: Sunshine version: 2026.914.0\n" + FakeLogTail.Connected() + "\n" + FakeLogTail.Connected(1) + "\n");
        var read = tail.ReadNew();
        Assert.True(read.Restarted);
        Assert.Equal(3, read.Lines.Count);
    }

    [Fact]
    public void A_log_that_was_cut_short_starts_over()
    {
        Write(FakeLogTail.Started + "\n" + FakeLogTail.Connected() + "\n" + FakeLogTail.Connected(1) + "\n");
        var tail = new FileLogTail(Log);
        tail.ReadNew();
        Write(FakeLogTail.Started + "\n");
        Assert.True(tail.ReadNew().Restarted);
    }

    [Fact]
    public void A_missing_file_is_not_readable_and_a_new_one_counts_as_a_restart()
    {
        var tail = new FileLogTail(Log);
        var none = tail.ReadNew();
        Assert.False(none.Readable);
        Assert.Empty(none.Lines);

        Write(FakeLogTail.Started + "\n");
        var read = tail.ReadNew();
        Assert.True(read.Readable);
        Assert.True(read.Restarted);
        Assert.Single(read.Lines);
    }

    [Fact]
    public void The_log_is_read_while_Sunshine_keeps_it_open_for_writing()
    {
        Write(FakeLogTail.Started + "\n");
        using var writer = new FileStream(Log, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        var read = new FileLogTail(Log).ReadNew();
        Assert.True(read.Readable);
        Assert.Single(read.Lines);
        // and the writer is not blocked by the reader
        writer.Seek(0, SeekOrigin.End);
        writer.Write(Encoding.UTF8.GetBytes("more\n"));
    }

    [Fact]
    public void A_very_long_log_is_read_from_the_end_only()
    {
        var filler = new string('x', 100);
        var sb = new StringBuilder();
        sb.Append(FakeLogTail.Started).Append('\n');
        for (int i = 0; i < 30_000; i++) sb.Append("[2026-12-05 10:00:00.000]: Info: ").Append(filler).Append('\n');   // about 4 MiB
        sb.Append(FakeLogTail.Connected()).Append('\n');
        Write(sb.ToString());
        var read = new FileLogTail(Log).ReadNew();
        Assert.True(read.Lines.Count < 30_000);
        Assert.Equal(FakeLogTail.Connected(), read.Lines[^1]);
        Assert.StartsWith("[", read.Lines[0]);   // the first line is whole, the cut one was skipped
    }
}

public class ServiceManagerTests
{
    private static (ServiceManager Manager, FakeServices Services, FakeClock Clock) Make(ServiceState state = ServiceState.Running, StartKind start = StartKind.Automatic)
    {
        var services = new FakeServices();
        services.Set(state, start);
        var clock = new FakeClock();
        return (new ServiceManager(services, clock, "SunshineService"), services, clock);
    }

    [Fact]
    public async Task Turning_off_stops_the_service_and_reads_the_state_back()
    {
        var (manager, services, _) = Make();
        var result = await manager.ChangeAsync(false, CancellationToken.None);
        Assert.Equal(ChangeStatus.Done, result.Status);
        Assert.Equal(new[] { "stop SunshineService" }, services.Calls);
        Assert.Equal(ServiceState.Stopped, services.Snapshot.State);
    }

    [Fact]
    public async Task Turning_on_a_stopped_service_starts_it()
    {
        var (manager, services, _) = Make(ServiceState.Stopped);
        Assert.Equal(ChangeStatus.Done, (await manager.ChangeAsync(true, CancellationToken.None)).Status);
        Assert.Equal(new[] { "start SunshineService" }, services.Calls);
    }

    [Fact]
    public async Task Being_there_already_changes_nothing()
    {
        var (on, onServices, _) = Make(ServiceState.Running);
        Assert.Equal(ChangeStatus.AlreadyThere, (await on.ChangeAsync(true, CancellationToken.None)).Status);
        Assert.Empty(onServices.Calls);
        var (off, offServices, _) = Make(ServiceState.Stopped);
        Assert.Equal(ChangeStatus.AlreadyThere, (await off.ChangeAsync(false, CancellationToken.None)).Status);
        Assert.Empty(offServices.Calls);
    }

    [Fact]
    public async Task A_disabled_service_is_not_started_and_says_why()
    {
        var (manager, services, _) = Make(ServiceState.Stopped, StartKind.Disabled);
        var result = await manager.ChangeAsync(true, CancellationToken.None);
        Assert.Equal(ChangeStatus.Failed, result.Status);
        Assert.Equal(1058, result.Win32);
        Assert.Empty(services.Calls);
    }

    [Fact]
    public async Task A_service_that_never_reaches_the_state_fails_after_the_wait_and_never_hangs()
    {
        var (manager, services, clock) = Make();
        services.StateNeverArrives = true;
        var result = await manager.ChangeAsync(false, CancellationToken.None);
        Assert.Equal(ChangeStatus.Failed, result.Status);
        Assert.Equal(0, result.Win32);
        Assert.True(clock.Delays >= 50);
    }

    [Fact]
    public async Task A_win32_error_is_passed_on_and_not_started_counts_as_already_off()
    {
        var (manager, services, _) = Make();
        services.StopResult = 5;
        var denied = await manager.ChangeAsync(false, CancellationToken.None);
        Assert.Equal(new ChangeResult(ChangeStatus.Failed, 5), denied);

        services.StopResult = 1062;
        Assert.Equal(ChangeStatus.AlreadyThere, (await manager.ChangeAsync(false, CancellationToken.None)).Status);
    }

    [Fact]
    public async Task A_missing_service_is_reported()
    {
        var (manager, services, _) = Make();
        services.Remove();
        Assert.Equal(ChangeStatus.NoService, (await manager.ChangeAsync(true, CancellationToken.None)).Status);
    }

    [Fact]
    public async Task Only_one_change_runs_at_a_time()
    {
        var (manager, services, clock) = Make();
        var gate = new TaskCompletionSource();
        var firstRunning = new TaskCompletionSource();
        var slow = new GateClock(clock, gate.Task, firstRunning);
        var slowManager = new ServiceManager(services, slow, "SunshineService");
        services.StateNeverArrives = true;
        var first = slowManager.ChangeAsync(false, CancellationToken.None);
        await firstRunning.Task;
        Assert.True(slowManager.Busy);
        Assert.Equal(ChangeStatus.Busy, (await slowManager.ChangeAsync(true, CancellationToken.None)).Status);
        services.StateNeverArrives = false;
        services.Set(ServiceState.Stopped);
        gate.SetResult();
        Assert.Equal(ChangeStatus.Done, (await first).Status);
        Assert.False(slowManager.Busy);
    }

    private sealed class GateClock : IClock
    {
        private readonly FakeClock _inner;
        private readonly Task _gate;
        private readonly TaskCompletionSource _started;
        public GateClock(FakeClock inner, Task gate, TaskCompletionSource started) { _inner = inner; _gate = gate; _started = started; }
        public DateTimeOffset Now => _inner.Now;
        public async Task Delay(TimeSpan span, CancellationToken ct) { _started.TrySetResult(); await _gate.ConfigureAwait(false); await _inner.Delay(span, ct).ConfigureAwait(false); }
    }

    [Fact]
    public void The_start_type_is_automatic_or_manual_only()
    {
        var (manager, services, _) = Make();
        Assert.Equal(0, manager.SetStart(false));
        Assert.Equal(0, manager.SetStart(true));
        Assert.Equal(new[] { StartKind.Manual, StartKind.Automatic }, services.StartChanges);
    }
}

public class CertificateTests
{
    private static (string Pem, byte[] Der) MakeCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Sunshine Gamestream Host", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return (cert.ExportCertificatePem(), cert.RawData);
    }

    [Fact]
    public void A_pem_certificate_gives_its_raw_bytes()
    {
        var (pem, der) = MakeCertificate();
        Assert.Equal(der, PinnedCertificate.FromPem("junk before\n" + pem + "\njunk after"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a certificate")]
    [InlineData("-----BEGIN CERTIFICATE-----\nAAAA\n-----END CERTIFICATE-----")]
    public void Anything_else_is_null(string? text) => Assert.Null(PinnedCertificate.FromPem(text));

    [Fact]
    public void A_private_key_is_never_taken_for_a_certificate()
    {
        using var key = RSA.Create(2048);
        Assert.Null(PinnedCertificate.FromPem(key.ExportPkcs8PrivateKeyPem()));
    }
}

public class SettingsTableTests
{
    [Fact]
    public void Keys_are_unique_and_every_choice_has_a_default_that_is_one_of_its_options()
    {
        Assert.Equal(CuratedSettings.All.Count, CuratedSettings.All.Select(d => d.Key).Distinct().Count());
        foreach (var def in CuratedSettings.All.Where(d => d.Kind == SettingKind.Choice))
        {
            Assert.NotEmpty(def.Options!);
            Assert.Equal(def.Options!.Count, def.Options.Select(o => o.Id).Distinct().Count());
            Assert.NotEqual("", CuratedSettings.IdOf(def, null));
        }
    }

    [Fact]
    public void Every_setting_has_a_header_and_help_in_both_languages_and_every_option_a_label()
    {
        var en = FakeLocalisation.Load("en");
        var vi = FakeLocalisation.Load("vi");
        foreach (var def in CuratedSettings.All)
        {
            foreach (var table in new[] { en, vi })
            {
                Assert.True(table.ContainsKey("module.sunshine." + def.HeaderKey), def.HeaderKey);
                Assert.True(table.ContainsKey("module.sunshine." + def.HelpKey), def.HelpKey);
            }
            if (def.Kind != SettingKind.Choice) continue;
            foreach (var option in def.Options!)
            {
                bool literal = def.Key == "nvenc_preset" || (def.Key == "gamepad" && option.Id != "auto") || (def.Key == "encoder" && option.Id is "nvenc" or "quicksync" or "amdvce");
                if (literal) continue;
                Assert.True(en.ContainsKey("module.sunshine." + def.LabelKey(option.Id)), def.LabelKey(option.Id));
                Assert.True(vi.ContainsKey("module.sunshine." + def.LabelKey(option.Id)), def.LabelKey(option.Id));
            }
        }
    }

    [Theory]
    [InlineData("enabled", true)]
    [InlineData("true", true)]
    [InlineData("on", true)]
    [InlineData("1", true)]
    [InlineData("disabled", false)]
    [InlineData("false", false)]
    [InlineData("", false)]
    public void Switch_spellings(string text, bool expected) => Assert.Equal(expected, CuratedSettings.ParseBool(text));

    [Fact]
    public void A_merge_changes_only_the_keys_asked_and_keeps_every_other_key_even_an_unknown_one()
    {
        var current = new Dictionary<string, string> { ["encoder"] = "", ["upnp"] = "disabled", ["some_future_key"] = "keep me", ["empty_but_present"] = "" };
        var def = CuratedSettings.Find("encoder");
        var merged = ConfigEdit.Merge(current, new[] { new SettingChange(def, "", "nvenc") });
        Assert.Equal("nvenc", merged["encoder"]);
        Assert.Equal("disabled", merged["upnp"]);
        Assert.Equal("keep me", merged["some_future_key"]);
        Assert.Equal("", merged["empty_but_present"]);
        Assert.Equal(current.Count, merged.Count);
        Assert.Equal("", current["encoder"]);   // the input is not touched
    }

    [Fact]
    public void Two_spellings_of_the_same_value_are_not_a_change()
    {
        Assert.True(ConfigEdit.Same(CuratedSettings.Find("upnp"), "disabled", "false"));
        Assert.True(ConfigEdit.Same(CuratedSettings.Find("dd_config_revert_delay"), "3000", "3000.0"));
        Assert.False(ConfigEdit.Same(CuratedSettings.Find("encoder"), "", "nvenc"));
    }

    [Fact]
    public void A_missing_key_is_its_default()
    {
        var def = CuratedSettings.Find("hevc_mode");
        Assert.Equal("0", ConfigEdit.Current(new Dictionary<string, string>(), def));
    }
}
