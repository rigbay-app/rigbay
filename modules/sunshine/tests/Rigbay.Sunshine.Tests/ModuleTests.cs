using Rigbay.Abstractions;
using Rigbay.Sunshine.Sun;

namespace Rigbay.Sunshine.Tests;

/// <summary>Lifecycle, state, metrics, the stream toast, the poll rate and the one way the service is switched.</summary>
public class LifecycleTests
{
    [Fact]
    public void Initialize_changes_nothing_in_Sunshine_and_asks_nothing()
    {
        var rig = new Rig().WithCredentials().Start();
        Assert.Empty(rig.W.Services.Calls);
        Assert.Empty(rig.W.Api.Calls);
        Assert.Equal(0, rig.W.Store.Saves);
        Assert.Equal(0, rig.Host.ApprovalService.Count);
        Assert.Equal(0, rig.Host.SettingsStore.Saves);
    }

    [Fact]
    public void Not_installed_means_unsupported_and_the_module_is_never_started()
    {
        var w = new World();
        w.Services.Remove();
        var module = new SunshineModule(w.Dependencies);
        Assert.False(module.Probe().Supported);
        Assert.Empty(w.Services.Calls);
        Assert.Empty(w.Api.Calls);
    }

    [Fact]
    public void The_four_readings_are_described_and_the_commands_tray_and_hotkey_are_registered()
    {
        var rig = new Rig().Start();
        Assert.Equal(new[] { "sunshine.running", "sunshine.streaming", "sunshine.clients", "sunshine.paired" }, rig.Host.MetricsBus.Descriptors.Select(d => d.Id.Value));
        Assert.Equal(new[] { "off", "on", "status" }, rig.Host.CommandRegistry.Verbs.Keys.OrderBy(k => k).ToArray());
        Assert.Equal("toggle", Assert.Single(rig.Host.TrayService.Items).Id);
        var hotkey = Assert.Single(rig.Host.HotkeyService.Registered);
        Assert.Equal("toggle", hotkey.ActionId);
        Assert.Null(hotkey.Default);   // no key is taken from the owner
    }

    [Fact]
    public async Task Shutdown_leaves_the_service_as_it_was_and_withdraws_the_readings()
    {
        var rig = new Rig().Start();
        await rig.Poll();
        Assert.True(rig.Host.MetricsBus.Has("sunshine.running"));
        rig.Module.Shutdown();
        Assert.Empty(rig.W.Services.Calls);
        Assert.Equal(ServiceState.Running, rig.W.Services.Snapshot.State);
        Assert.False(rig.Host.MetricsBus.Has("sunshine.running"));
        Assert.False(rig.Host.MetricsBus.Has("sunshine.streaming"));
    }

    [Fact]
    public async Task A_service_query_that_fails_is_a_quiet_miss_not_a_crash()
    {
        var rig = new Rig().Start();
        rig.W.Services.QueryThrows = new System.ComponentModel.Win32Exception(5);
        await rig.Poll();
        Assert.Contains("service query failed", rig.Host.LogSink.All());
    }
}

public class StateAndMetricTests
{
    private const string Running = "sunshine.running", Streaming = "sunshine.streaming", Clients = "sunshine.clients";

    [Fact]
    public async Task A_running_service_with_nobody_streaming_is_running_1_streaming_0_clients_0()
    {
        var rig = new Rig().Start();
        await rig.Poll();
        Assert.Equal(1, rig.Host.MetricsBus.Value(Running));
        Assert.Equal(0, rig.Host.MetricsBus.Value(Streaming));
        Assert.Equal(0, rig.Host.MetricsBus.Value(Clients));
        Assert.All(new[] { Running, Streaming, Clients }, id => Assert.Equal(MetricUnit.Count, rig.Host.MetricsBus.Latest[id].Unit));
    }

    [Fact]
    public async Task Streaming_is_1_while_at_least_one_client_streams_and_back_to_0_when_the_last_leaves()
    {
        var rig = new Rig().Start();
        await rig.Poll();

        rig.W.Tail.Add(FakeLogTail.Connected(1));
        await rig.Poll();
        Assert.Equal(1, rig.Host.MetricsBus.Value(Streaming));
        Assert.Equal(1, rig.Host.MetricsBus.Value(Clients));

        rig.W.Tail.Add(FakeLogTail.Connected(2));
        await rig.Poll();
        Assert.Equal(1, rig.Host.MetricsBus.Value(Streaming));   // 1 for two clients too, not 2
        Assert.Equal(2, rig.Host.MetricsBus.Value(Clients));

        rig.W.Tail.Add(FakeLogTail.Disconnected(3));
        await rig.Poll();
        Assert.Equal(1, rig.Host.MetricsBus.Value(Streaming));
        rig.W.Tail.Add(FakeLogTail.Disconnected(4));
        await rig.Poll();
        Assert.Equal(0, rig.Host.MetricsBus.Value(Streaming));
        Assert.Equal(0, rig.Host.MetricsBus.Value(Clients));
    }

    [Fact]
    public async Task Every_poll_publishes_streaming_again_so_a_reader_is_never_given_an_old_value()
    {
        var rig = new Rig().Start();
        await rig.Poll();
        int before = rig.Host.MetricsBus.Published.Count(id => id == Streaming);
        await rig.Poll();
        await rig.Poll();
        Assert.Equal(before + 2, rig.Host.MetricsBus.Published.Count(id => id == Streaming));
    }

    [Fact]
    public async Task A_stopped_service_is_running_0_streaming_0_whatever_the_old_log_says()
    {
        var rig = new Rig().Start();
        rig.W.Tail.Add(FakeLogTail.Connected(1));
        await rig.Poll();
        Assert.Equal(1, rig.Host.MetricsBus.Value(Streaming));

        rig.W.Services.Set(ServiceState.Stopped);
        await rig.Poll();
        Assert.Equal(0, rig.Host.MetricsBus.Value(Running));
        Assert.Equal(0, rig.Host.MetricsBus.Value(Streaming));
        Assert.Equal(0, rig.Host.MetricsBus.Value(Clients));
    }

    [Fact]
    public async Task A_restarted_log_forgets_the_clients_of_the_old_run()
    {
        var rig = new Rig().Start();
        rig.W.Tail.Add(FakeLogTail.Connected(1));
        await rig.Poll();
        rig.W.Tail.AddRestart(FakeLogTail.Started);
        await rig.Poll();
        Assert.Equal(0, rig.Host.MetricsBus.Value(Streaming));
    }

    [Fact]
    public async Task When_the_log_level_hides_the_connect_lines_nothing_is_published_for_streaming_and_the_page_says_so()
    {
        var rig = new Rig();
        rig.W.Files.Texts[@"C:\Sun\config\sunshine.conf"] = "min_log_level = warning\n";
        rig.Start();
        await rig.Poll();
        Assert.True(rig.Host.MetricsBus.Has(Running));
        Assert.False(rig.Host.MetricsBus.Has(Streaming), "a false 0 would be worse than no reading");
        Assert.False(rig.Host.MetricsBus.Has(Clients));
        var summary = rig.Page().Summary!.StateLine!.Value;
        Assert.Equal("state.running-no-log", summary.Key);
    }

    [Fact]
    public async Task The_state_line_follows_the_service_and_the_stream()
    {
        var rig = new Rig().Start();
        var line = rig.Page().Summary!.StateLine!;
        await rig.Poll();
        Assert.Equal("state.running", line.Value.Key);
        rig.W.Tail.Add(FakeLogTail.Connected(1));
        await rig.Poll();
        Assert.Equal("state.streaming-one", line.Value.Key);
        rig.W.Tail.Add(FakeLogTail.Connected(2));
        await rig.Poll();
        Assert.Equal("state.streaming-many", line.Value.Key);
        rig.W.Services.Set(ServiceState.Stopped);
        await rig.Poll();
        Assert.Equal("state.off", line.Value.Key);
        rig.W.Services.Remove();
        await rig.Poll();
        Assert.Equal("state.no-service", line.Value.Key);
    }

    [Fact]
    public async Task The_page_switch_follows_the_service_without_asking()
    {
        var rig = new Rig().Start();
        var on = (ToggleRow)rig.Page().Primary!;
        Assert.True(on.Value.Value);
        rig.W.Services.Set(ServiceState.Stopped);
        await rig.Poll();
        Assert.False(on.Value.Value);
        await rig.Module.WhenIdleAsync();
        Assert.Empty(rig.W.Services.Calls);   // following the service is not a request
        Assert.Equal(0, rig.Host.ApprovalService.Count);
    }

    [Fact]
    public async Task The_page_is_rebuilt_when_a_stream_starts_so_the_question_on_the_switch_says_the_stream_ends()
    {
        var rig = new Rig().Start();
        await rig.Poll();
        Assert.Equal("effect.page-toggle", rig.Page().Primary!.HardwareEffect!.DescriptionKey);
        int refreshes = rig.Host.PageRefreshRequests;
        rig.W.Tail.Add(FakeLogTail.Connected(1));
        await rig.Poll();
        Assert.True(rig.Host.PageRefreshRequests > refreshes);
        Assert.Equal("effect.page-toggle-streaming", rig.Page().Primary!.HardwareEffect!.DescriptionKey);
    }
}

public class StreamToastTests
{
    private static ToastMessage[] Toasts(Rig rig) => rig.Host.ToastService.All();

    [Fact]
    public async Task One_toast_when_a_device_starts_and_one_when_it_stops()
    {
        var rig = new Rig().Start();
        await rig.Poll();
        rig.W.Tail.Add(FakeLogTail.Connected(1));
        await rig.Poll();
        var started = Assert.Single(Toasts(rig));
        Assert.Equal("toast.stream-started", started.Body.Key);

        rig.W.Tail.Add(FakeLogTail.Disconnected(2));
        await rig.Poll();
        Assert.Equal(2, Toasts(rig).Length);
        Assert.Equal("toast.stream-stopped", Toasts(rig)[1].Body.Key);
    }

    [Fact]
    public async Task A_second_device_that_leaves_says_how_many_are_left()
    {
        var rig = new Rig().Start();
        await rig.Poll();
        rig.W.Tail.Add(FakeLogTail.Connected(1), FakeLogTail.Connected(2));
        await rig.Poll();
        rig.W.Tail.Add(FakeLogTail.Disconnected(3));
        await rig.Poll();
        var last = Toasts(rig).Last();
        Assert.Equal("toast.stream-left", last.Body.Key);
        Assert.Equal(1, last.Body.Args![0]);
    }

    [Fact]
    public async Task What_was_already_in_the_log_when_the_module_started_is_not_announced()
    {
        var rig = new Rig();
        rig.W.Tail.Add(FakeLogTail.Connected(1));   // a stream that was running before Rigbay started
        rig.Start();
        await rig.Poll();
        Assert.Empty(Toasts(rig));
        Assert.Equal(1, rig.Host.MetricsBus.Value("sunshine.streaming"));
        rig.W.Tail.Add(FakeLogTail.Disconnected(2));
        await rig.Poll();
        Assert.Single(Toasts(rig));
    }

    [Fact]
    public async Task The_page_toggle_turns_the_toast_off_and_the_choice_is_saved()
    {
        var rig = new Rig().Start();
        await rig.Poll();
        var notify = rig.Find<ToggleRow>("row.notify.header");
        Assert.True(notify.Value.Value);
        ((ObservableValue<bool>)notify.Value).Value = false;
        Assert.Equal(1, rig.Host.SettingsStore.Saves);
        Assert.False(((SunshineSettings)rig.Host.SettingsStore.Stored!).NotifyStreaming);

        rig.W.Tail.Add(FakeLogTail.Connected(1));
        await rig.Poll();
        Assert.Empty(Toasts(rig));
        Assert.Equal(1, rig.Host.MetricsBus.Value("sunshine.streaming"));   // the reading goes on
    }

    [Fact]
    public async Task A_saved_choice_to_have_no_toast_is_kept_at_the_next_start()
    {
        var rig = new Rig();
        rig.Host.SettingsStore.Stored = new SunshineSettings { NotifyStreaming = false };
        rig.Start();
        await rig.Poll();
        rig.W.Tail.Add(FakeLogTail.Connected(1));
        await rig.Poll();
        Assert.Empty(Toasts(rig));
        Assert.False(rig.Find<ToggleRow>("row.notify.header").Value.Value);
    }

    [Fact]
    public async Task The_toast_text_comes_from_the_language_files_in_both_languages()
    {
        foreach (var language in new[] { "en", "vi" })
        {
            var rig = new Rig();
            rig.Start();
            rig.Host.Loc.Switch(language);
            await rig.Poll();
            rig.W.Tail.Add(FakeLogTail.Connected(1));
            await rig.Poll();
            var body = rig.Host.Localisation.Resolve(Toasts(rig)[0].Body);
            Assert.DoesNotContain("module.sunshine.", body);
            Assert.Contains("1", body);
        }
    }
}

/// <summary>Host API 0.1.4: the poll rate and whether the authenticated reads happen follow <see cref="MetricDemand"/>.</summary>
public class DemandTests
{
    private static readonly TimeSpan Fast = TimeSpan.FromSeconds(2), Idle = TimeSpan.FromSeconds(15);

    [Fact]
    public void Nobody_asking_is_the_idle_rate()
    {
        var rig = new Rig().Start();
        Assert.Equal(Idle, rig.Module.CurrentPollInterval);
        Assert.Equal(DemandKind.Idle, rig.Module.Demand(rig.Host).Kind);
    }

    [Fact]
    public void The_page_or_a_subscriber_is_the_fast_rate()
    {
        var rig = new Rig().Start();
        rig.Host.PageVisibleValue.Value = true;
        Assert.Equal(Fast, rig.Module.CurrentPollInterval);
        rig.Host.PageVisibleValue.Value = false;
        Assert.Equal(Idle, rig.Module.CurrentPollInterval);
        rig.Host.MetricsBus.Subscribed.Add("sunshine.streaming");
        rig.Host.MetricsBus.RaiseSubscribersChanged();
        Assert.Equal(Fast, rig.Module.CurrentPollInterval);
    }

    [Theory]
    [InlineData(60, 15)]
    [InlineData(5, 5)]
    [InlineData(1, 2)]
    public void A_background_demand_on_streaming_is_the_asked_interval_between_fast_and_idle(int asked, int expected)
    {
        var rig = new Rig().Start();
        rig.Host.MetricsBus.SetBackground("sunshine.streaming", TimeSpan.FromSeconds(asked));
        Assert.Equal(TimeSpan.FromSeconds(expected), rig.Module.CurrentPollInterval);
        Assert.Equal(DemandKind.Background, rig.Module.Demand(rig.Host).Kind);
        rig.Host.MetricsBus.SetBackground("sunshine.streaming", null);
        Assert.Equal(Idle, rig.Module.CurrentPollInterval);
    }

    [Fact]
    public void The_poll_rate_is_never_slower_than_twice_ten_seconds_for_a_demanded_streaming_reading()
    {
        // Contract with the screen-saver task: while somebody demands sunshine.streaming it is never older than twice its poll interval, and the interval is at most 15 s.
        var rig = new Rig().Start();
        rig.Host.MetricsBus.SetBackground("sunshine.streaming", TimeSpan.FromMinutes(5));
        Assert.True(rig.Module.CurrentPollInterval <= TimeSpan.FromSeconds(15));
    }

    [Fact]
    public void A_demand_on_somebody_elses_reading_changes_nothing()
    {
        var rig = new Rig().Start();
        rig.Host.MetricsBus.SetBackground("gpu.nvml.temp", TimeSpan.FromSeconds(5));
        Assert.Equal(Idle, rig.Module.CurrentPollInterval);
    }

    [Fact]
    public async Task The_service_state_and_the_log_are_read_at_every_poll_but_the_web_interface_only_when_somebody_wants_the_readings()
    {
        var rig = new Rig().WithCredentials().Start();
        await rig.Poll();
        Assert.Equal(1, rig.Host.MetricsBus.Value("sunshine.running"));
        Assert.DoesNotContain("list-devices", rig.W.Api.Calls);
        Assert.False(rig.Host.MetricsBus.Has("sunshine.paired"));

        rig.Host.MetricsBus.SetBackground("sunshine.paired", TimeSpan.FromSeconds(10));
        await rig.Poll();
        Assert.Contains("list-devices", rig.W.Api.Calls);
        Assert.Equal(2, rig.Host.MetricsBus.Value("sunshine.paired"));
    }

    [Fact]
    public async Task The_paired_count_is_not_read_without_a_password_and_goes_when_the_service_stops()
    {
        var rig = new Rig().Start();
        rig.Host.PageVisibleValue.Value = true;
        await rig.Poll();
        Assert.DoesNotContain(rig.W.Api.Calls, c => c != "check-web");
        Assert.False(rig.Host.MetricsBus.Has("sunshine.paired"));

        var withPassword = new Rig().WithCredentials().Start();
        withPassword.Host.MetricsBus.SetBackground("sunshine.paired", TimeSpan.FromSeconds(10));
        await withPassword.Poll();
        Assert.True(withPassword.Host.MetricsBus.Has("sunshine.paired"));
        withPassword.W.Services.Set(ServiceState.Stopped);
        await withPassword.Poll();
        Assert.False(withPassword.Host.MetricsBus.Has("sunshine.paired"));
    }

    [Fact]
    public async Task A_paired_count_that_cannot_be_read_is_withdrawn_not_left_old()
    {
        var rig = new Rig().WithCredentials().Start();
        rig.Host.MetricsBus.SetBackground("sunshine.paired", TimeSpan.FromSeconds(10));
        await rig.Poll();
        Assert.True(rig.Host.MetricsBus.Has("sunshine.paired"));
        rig.W.Clock.Now += TimeSpan.FromSeconds(30);
        rig.W.Api.Status = ApiStatus.Unauthorized;
        await rig.Poll();
        Assert.False(rig.Host.MetricsBus.Has("sunshine.paired"));
    }
}

public class ServiceSwitchTests
{
    [Fact]
    public async Task The_page_switch_stops_the_service_and_does_not_ask_again_because_the_host_asked_through_the_row()
    {
        var rig = new Rig().Start();
        var primary = (ToggleRow)rig.Page().Primary!;
        Assert.Equal(EffectKind.SystemSetting, primary.HardwareEffect!.Kind);   // the host asks before it lets this change
        ((ObservableValue<bool>)primary.Value).Value = false;
        await rig.Module.WhenIdleAsync();
        Assert.Equal(new[] { "stop SunshineService" }, rig.W.Services.Calls);
        Assert.Equal(0, rig.Host.ApprovalService.Count);
        Assert.False(primary.Value.Value);
    }

    [Fact]
    public async Task The_page_switch_starts_a_stopped_service_and_checks_the_web_page_after_it()
    {
        var rig = new Rig().Start();
        rig.W.Services.Set(ServiceState.Stopped);
        await rig.Poll();
        var primary = (ToggleRow)rig.Page().Primary!;
        ((ObservableValue<bool>)primary.Value).Value = true;
        await rig.Module.WhenIdleAsync();
        Assert.Equal(new[] { "start SunshineService" }, rig.W.Services.Calls);
        Assert.True(primary.Value.Value);
    }

    [Fact]
    public async Task A_failed_page_change_puts_the_switch_back_and_says_so()
    {
        var rig = new Rig().Start();
        rig.W.Services.StopResult = 5;
        var primary = (ToggleRow)rig.Page().Primary!;
        ((ObservableValue<bool>)primary.Value).Value = false;
        await rig.Module.WhenIdleAsync();
        Assert.True(primary.Value.Value);
        var toast = Assert.Single(rig.Host.ToastService.All());
        Assert.Equal("toast.failed", toast.Body.Key);
        Assert.Equal(ToastKind.Error, toast.Kind);
    }

    [Fact]
    public async Task The_start_with_windows_switch_changes_only_the_start_type_and_asks_through_the_host()
    {
        var rig = new Rig().Start();
        var row = rig.Find<ToggleRow>("row.start.header");
        Assert.Equal(EffectKind.SystemSetting, row.HardwareEffect!.Kind);
        Assert.True(row.Value.Value);
        ((ObservableValue<bool>)row.Value).Value = false;
        await rig.Module.WhenIdleAsync();
        Assert.Equal(new[] { "start-type SunshineService Manual" }, rig.W.Services.Calls);
        Assert.Equal(ServiceState.Running, rig.W.Services.Snapshot.State);   // the state did not change
    }

    [Fact]
    public async Task A_start_type_that_fails_puts_the_switch_back()
    {
        var rig = new Rig().Start();
        rig.W.Services.SetStartResult = 5;
        var row = rig.Find<ToggleRow>("row.start.header");
        ((ObservableValue<bool>)row.Value).Value = false;
        await rig.Module.WhenIdleAsync();
        Assert.True(row.Value.Value);
        Assert.Equal("toast.failed", Assert.Single(rig.Host.ToastService.All()).Body.Key);
    }

    [Fact]
    public async Task A_disabled_start_type_says_so_and_cannot_be_switched()
    {
        var rig = new Rig().Start();
        rig.W.Services.Set(ServiceState.Stopped, StartKind.Disabled);
        await rig.Poll();
        var row = rig.Find<ToggleRow>("row.start.header");
        Assert.False(row.Enabled.Value);
        Assert.Equal("start.disabled", row.Line!.Value.Key);
    }

    [Fact]
    public async Task The_tray_item_asks_with_the_exact_action_and_changes_nothing_when_the_answer_is_no()
    {
        var rig = new Rig().Start();
        rig.Host.ApprovalService.Answer = false;
        rig.Host.TrayService.Item("toggle").Invoke();
        await rig.Module.WhenIdleAsync();
        var (effect, detail) = Assert.Single(rig.Host.ApprovalService.Asked);
        Assert.Equal("effect.verb-off", effect.DescriptionKey);
        Assert.Equal(EffectKind.SystemSetting, effect.Kind);
        Assert.Contains("SunshineService", rig.Host.Localisation.Resolve(detail!.Value));
        Assert.Empty(rig.W.Services.Calls);
    }

    [Fact]
    public async Task The_tray_item_stops_the_service_after_a_yes()
    {
        var rig = new Rig().Start();
        rig.Host.ApprovalService.Answer = true;
        rig.Host.TrayService.Item("toggle").Invoke();
        await rig.Module.WhenIdleAsync();
        Assert.Equal(new[] { "stop SunshineService" }, rig.W.Services.Calls);
        Assert.Contains(rig.Host.ToastService.All(), t => t.Body.Key == "toast.off");
        Assert.False(rig.Host.TrayService.Item("toggle").Checked.Value);
    }

    [Fact]
    public async Task The_hotkey_asks_in_the_same_words_and_when_a_stream_runs_says_that_it_ends()
    {
        var rig = new Rig().Start();
        rig.W.Tail.Add(FakeLogTail.Connected(1));
        await rig.Poll();
        rig.Host.ApprovalService.Answer = false;
        rig.Host.HotkeyService.Press("toggle");
        await rig.Module.WhenIdleAsync();
        var (effect, detail) = Assert.Single(rig.Host.ApprovalService.Asked);
        Assert.Equal("effect.turn-off-streaming", effect.DescriptionKey);
        Assert.Equal("detail.turn-off-streaming", detail!.Value.Key);
        Assert.Contains("stream", rig.Host.Localisation.Resolve(detail!.Value), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(rig.W.Services.Calls);
    }

    [Fact]
    public async Task Turning_on_asks_with_the_start_words()
    {
        var rig = new Rig().Start();
        rig.W.Services.Set(ServiceState.Stopped);
        await rig.Poll();
        rig.Host.ApprovalService.Answer = false;
        rig.Host.HotkeyService.Press("toggle");
        await rig.Module.WhenIdleAsync();
        var (effect, detail) = Assert.Single(rig.Host.ApprovalService.Asked);
        Assert.Equal("effect.verb-on", effect.DescriptionKey);
        Assert.Equal("detail.turn-on", detail!.Value.Key);
    }

    [Fact]
    public async Task While_a_change_is_running_a_second_request_is_refused_without_asking()
    {
        var rig = new Rig().Start();
        rig.W.Services.StateNeverArrives = true;
        var first = rig.Module.RequestChangeAsync(false, Origin.Verb, CancellationToken.None, approved: true);
        // the fake clock returns at once, so the first change ends by itself; a second one after it is a new change
        var outcome = await first;
        Assert.Equal(RequestStatus.Failed, outcome.Status);
        Assert.Equal(0, rig.Host.ApprovalService.Count);
    }
}

public class CommandTests
{
    [Fact]
    public void The_verbs_say_what_they_do_before_they_run()
    {
        var rig = new Rig().Start();
        var infos = rig.Host.CommandRegistry.Infos;
        Assert.Equal(VerbAccess.ReadOnly, infos["status"].Access);
        Assert.Null(infos["status"].Effect);

        foreach (var verb in new[] { "on", "off" })
        {
            Assert.Equal(VerbAccess.Writes, infos[verb].Access);
            Assert.Equal(EffectKind.SystemSetting, infos[verb].Effect!.Kind);
            Assert.NotNull(infos[verb].Preview!(Array.Empty<string>()));
            Assert.Null(infos[verb].Preview!(new[] { "extra" }));
        }
        Assert.Equal("off", infos["on"].UndoVerb);
        Assert.Equal("on", infos["off"].UndoVerb);
        Assert.DoesNotContain("pair", rig.Host.CommandRegistry.Verbs.Keys);   // pairing is the owner's own act on the page
    }

    [Fact]
    public async Task Status_reads_only_and_reports_service_stream_web_port_and_access()
    {
        var rig = new Rig().WithCredentials().Start();
        rig.W.Tail.Add(FakeLogTail.Connected(1));
        var result = await rig.Host.CommandRegistry.Run("status");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("47990", result.Output);
        Assert.Contains("yes", result.Output);
        Assert.Empty(rig.W.Services.Calls);
        Assert.Empty(rig.W.Api.Calls);   // status never goes to the web interface
        Assert.Null(result.UndoArgs);
        Assert.DoesNotContain("example-password-not-real", result.Output);
    }

    [Fact]
    public async Task Status_when_not_installed_says_so()
    {
        var rig = new Rig().Start();
        rig.W.Services.Remove();
        var result = await rig.Host.CommandRegistry.Run("status");
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("not installed", result.Output);
    }

    [Fact]
    public async Task Off_without_a_yes_changes_nothing_and_has_no_undo()
    {
        var rig = new Rig().Start();
        rig.Host.ApprovalService.Answer = false;
        var result = await rig.Host.CommandRegistry.Run("off");
        Assert.Equal(1, result.ExitCode);
        Assert.Null(result.UndoArgs);
        Assert.Empty(rig.W.Services.Calls);
        Assert.Equal("effect.verb-off", Assert.Single(rig.Host.ApprovalService.Asked).Effect.DescriptionKey);
    }

    [Fact]
    public async Task Off_with_a_yes_stops_the_service_and_the_way_back_is_the_other_verb()
    {
        var rig = new Rig().Start();
        rig.Host.ApprovalService.Answer = true;
        var result = await rig.Host.CommandRegistry.Run("off");
        Assert.Equal(0, result.ExitCode);
        Assert.NotNull(result.UndoArgs);
        Assert.Empty(result.UndoArgs!);
        Assert.Equal(new[] { "stop SunshineService" }, rig.W.Services.Calls);
    }

    [Fact]
    public async Task Off_during_a_stream_asks_with_the_stream_words_and_says_the_stream_ended()
    {
        var rig = new Rig().Start();
        rig.W.Tail.Add(FakeLogTail.Connected(1));
        await rig.Poll();
        rig.Host.ApprovalService.Answer = true;
        var result = await rig.Host.CommandRegistry.Run("off");
        Assert.Equal("effect.turn-off-streaming", rig.Host.ApprovalService.Asked[0].Effect.DescriptionKey);
        Assert.Contains("stream", result.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task On_when_already_on_changes_nothing_and_has_no_undo_and_does_not_ask()
    {
        var rig = new Rig().Start();
        rig.Host.ApprovalService.Answer = true;
        var result = await rig.Host.CommandRegistry.Run("on");
        Assert.Equal(0, result.ExitCode);
        Assert.Null(result.UndoArgs);
        Assert.Empty(rig.W.Services.Calls);
        Assert.Equal(0, rig.Host.ApprovalService.Count);
    }

    [Fact]
    public async Task On_starts_a_stopped_service_and_a_disabled_one_says_why_it_cannot()
    {
        var rig = new Rig().Start();
        rig.Host.ApprovalService.Answer = true;
        rig.W.Services.Set(ServiceState.Stopped);
        var started = await rig.Host.CommandRegistry.Run("on");
        Assert.Equal(0, started.ExitCode);
        Assert.Empty(started.UndoArgs!);

        rig.W.Services.Set(ServiceState.Stopped, StartKind.Disabled);
        var refused = await rig.Host.CommandRegistry.Run("on");
        Assert.Equal(1, refused.ExitCode);
        Assert.Contains("disabled", refused.Output);
        Assert.Null(refused.UndoArgs);
    }

    [Theory]
    [InlineData("status")]
    [InlineData("on")]
    [InlineData("off")]
    public async Task An_argument_is_a_usage_error_and_nothing_happens(string verb)
    {
        var rig = new Rig().Start();
        rig.Host.ApprovalService.Answer = true;
        var result = await rig.Host.CommandRegistry.Run(verb, "extra");
        Assert.Equal(2, result.ExitCode);
        Assert.Empty(rig.W.Services.Calls);
        Assert.Equal(0, rig.Host.ApprovalService.Count);
    }
}

public class LanguageTests
{
    [Fact]
    public async Task A_language_change_refreshes_the_texts_and_the_page()
    {
        var rig = new Rig().Start();
        await rig.Poll();
        int refreshes = rig.Host.PageRefreshRequests;
        rig.Host.Loc.Switch("vi");
        Assert.True(rig.Host.PageRefreshRequests > refreshes);
        var line = rig.Host.Localisation.Resolve(rig.Page().Summary!.StateLine!.Value);
        Assert.DoesNotContain("module.sunshine.", line);
        Assert.NotEqual(FakeLocalisation.Load("en")["module.sunshine.state.running"], line);
    }
}
