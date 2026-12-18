using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Rigbay.Abstractions;
using Rigbay.Sunshine.Sun;

namespace Rigbay.Sunshine.Tests;

/// <summary>The virtual display rule in the module, on fakes: the made-up devices of <see cref="FakeDevices"/> and the layout of <see cref="FakeLayout"/>.</summary>
internal static class VddRig
{
    public const string AppliedLine = "[2026-12-05 10:00:30.000]: Info: Display device configuration applied successfully.";
    public const string TryRevertLine = "[2026-12-05 10:01:00.000]: Info: Trying to revert applied display device settings. API is available: true";

    public static SunshineSettings Settings(this Rig rig) => (SunshineSettings)rig.Host.SettingsStore.Stored!;

    public static Rig Chosen(this Rig rig, string id = FakeDevices.Vdd)
    {
        rig.Host.SettingsStore.Stored = new SunshineSettings { VddDevice = id };
        return rig;
    }

    public static Rig Approved(this Rig rig, string id = FakeDevices.Vdd)
    {
        rig.Host.SettingsStore.Stored = new SunshineSettings { VddDevice = id, VddFollow = true, VddApproval = "sealed:" + VddRule.Hash(id) };
        return rig;
    }

    /// <summary>The log the first poll reads starts with Sunshine's first line, so the display hold is known.</summary>
    public static Rig LogStarts(this Rig rig)
    {
        rig.W.Tail.AddRestart(FakeLogTail.Started);
        return rig;
    }

    public static void Conf(this Rig rig, string text) => rig.W.Files.Texts[Path.Combine(World.ConfigDir, "sunshine.conf")] = "sunshine_name = EXAMPLE-PC\n" + text;
    public static void Later(this Rig rig, double seconds) => rig.W.Clock.Now += TimeSpan.FromSeconds(seconds);
    public static ObservableValue<string> Choice(this Rig rig) => (ObservableValue<string>)rig.Find<ChoiceRow>("row.vdd-device.header").Value;
    public static ToggleRow FollowRow(this Rig rig) => rig.Find<ToggleRow>("row.vdd-follow.header");
    public static ObservableValue<bool> Follow(this Rig rig) => (ObservableValue<bool>)rig.FollowRow().Value;
    public static string Line(this Rig rig) => rig.Host.Loc.Resolve(rig.FollowRow().Line!.Value);
    public static string Now(this Rig rig) => rig.Find<ValueRow>("row.vdd-now.header").Value.Value;
    public static InfoRow Warning(this Rig rig) => rig.Find<InfoRow>("info.vdd-held.header");
    public static string[] Toasts(this Rig rig) => rig.Host.ToastService.All().Select(t => rig.Host.Loc.Resolve(t.Body)).ToArray();
    public static int Applies(this Rig rig) => rig.W.Layout.Count("apply");
    public static bool VddOnDesktop(this Rig rig) => rig.W.Layout.Active.Any(p => p.AdapterId == FakeDevices.Vdd);
    public static string Asked(this Rig rig, int i = 0) => rig.Host.Loc.Resolve(rig.Host.ApprovalService.Asked[i].Detail!.Value);

    /// <summary>Approved, Sunshine running, the virtual display on the desktop, the log primed; first poll done (inside Rigbay's 30 s start grace).</summary>
    public static async Task<Rig> IdleAsync(Action<Rig>? before = null)
    {
        var rig = new Rig().Approved().LogStarts();
        rig.W.Layout.Extend();
        before?.Invoke(rig);
        rig.Start();
        await rig.Poll();
        return rig;
    }
}

public class VddChoiceAndApprovalTests
{
    [Fact]
    public void Nothing_is_chosen_at_first_and_only_software_displays_are_offered()
    {
        var rig = new Rig();
        rig.W.Devices.AddOtherClass();
        rig.W.Devices.AddSecond();
        rig.Start();

        var row = rig.Find<ChoiceRow>("row.vdd-device.header");
        Assert.Equal(SunshineModule.NoDevice, row.Value.Value);
        Assert.Equal(new[] { SunshineModule.NoDevice, FakeDevices.Vdd, FakeDevices.Vdd2 }, row.Options.Select(o => o.Id));
        Assert.Equal(@"Example Virtual Display (ROOT\DISPLAY\0000)", rig.Host.Loc.T(row.Options[1].LabelKey));
        Assert.False(rig.FollowRow().Enabled.Value);
        Assert.Equal("No virtual display chosen", rig.Now());
    }

    [Fact]
    public async Task Choosing_a_device_changes_nothing_by_itself()
    {
        var rig = new Rig();
        rig.W.Services.Set(ServiceState.Stopped);
        rig.Start();
        rig.Choice().Value = FakeDevices.Vdd;
        await rig.Module.WhenIdleAsync();
        await rig.Poll();

        Assert.Equal(FakeDevices.Vdd, rig.Settings().VddDevice);
        Assert.False(rig.Settings().VddFollow);
        Assert.True(rig.FollowRow().Enabled.Value);
        Assert.Equal(0, rig.Host.ApprovalService.Count);
        Assert.Equal(0, rig.W.Devices.Changes);
        Assert.Empty(rig.W.Layout.Calls);
        Assert.Contains("Off: Rigbay does not touch", rig.Line());
    }

    [Fact]
    public async Task Turning_the_rule_on_asks_once_with_the_exact_device_and_seals_the_answer()
    {
        var rig = new Rig().Chosen().Start();
        rig.Host.ApprovalService.Answer = true;
        rig.Follow().Value = true;
        await rig.Module.WhenIdleAsync();

        var (effect, _) = Assert.Single(rig.Host.ApprovalService.Asked);
        Assert.Equal("effect.vdd-rule", effect.DescriptionKey);
        Assert.Equal(EffectKind.SystemSetting, effect.Kind);
        var detail = rig.Asked();
        Assert.Contains(@"Example Virtual Display (ROOT\DISPLAY\0000)", detail);
        Assert.Contains("turn it on before Sunshine starts", detail);
        Assert.Contains("turn it off after Sunshine stops", detail);
        Assert.Contains("take it off the desktop", detail);

        Assert.True(rig.Settings().VddFollow);
        Assert.Equal("sealed:" + VddRule.Hash(FakeDevices.Vdd), rig.Settings().VddApproval);
        Assert.True(rig.Follow().Value);
        Assert.True(rig.Module.IsVddApproved());
        Assert.Contains(@"rule approved for ROOT\DISPLAY\0000", rig.Host.LogSink.All());
        Assert.Equal(0, rig.W.Devices.Changes);   // the approval itself changes nothing; the poll acts
        Assert.Contains("On: the virtual display follows Sunshine", rig.Line());
    }

    [Fact]
    public async Task A_no_leaves_the_rule_off_and_the_poll_touches_nothing()
    {
        var rig = new Rig().Chosen();
        rig.W.Services.Set(ServiceState.Stopped);
        rig.Start();
        rig.Host.ApprovalService.Answer = false;
        rig.Follow().Value = true;
        await rig.Module.WhenIdleAsync();
        await rig.Poll();

        Assert.Equal(1, rig.Host.ApprovalService.Count);
        Assert.False(rig.Follow().Value);
        Assert.False(rig.Settings().VddFollow);
        Assert.Equal("", rig.Settings().VddApproval);
        Assert.Equal(0, rig.W.Devices.Changes);   // Sunshine is off and the device on: only an approved rule would disable it
    }

    [Fact]
    public async Task An_answer_for_a_device_that_is_no_longer_chosen_counts_for_nothing()
    {
        var rig = new Rig().Chosen();
        rig.W.Devices.AddSecond();
        rig.Start();
        var choice = rig.Choice();
        rig.Host.ApprovalService.Answer = true;
        rig.Host.ApprovalService.WhileAsking = () =>
        {
            choice.Value = FakeDevices.Vdd2;   // the owner picks the other device while the question is open
            Assert.True(SpinWait.SpinUntil(() => rig.Settings().VddDevice == FakeDevices.Vdd2, 5000));
        };
        rig.Follow().Value = true;
        await rig.Module.WhenIdleAsync();

        Assert.False(rig.Settings().VddFollow);
        Assert.Equal("", rig.Settings().VddApproval);
        Assert.False(rig.Module.IsVddApproved());
        Assert.False(rig.Follow().Value);
    }

    [Fact]
    public async Task A_seal_windows_cannot_make_leaves_the_rule_off()
    {
        var rig = new Rig().Chosen().Start();
        rig.W.Seal.Fails = true;
        rig.Host.ApprovalService.Answer = true;
        rig.Follow().Value = true;
        await rig.Module.WhenIdleAsync();

        Assert.False(rig.Settings().VddFollow);
        Assert.False(rig.Follow().Value);
        Assert.Contains("could not store the approval", rig.Line());
    }

    [Fact]
    public async Task A_device_the_allow_list_refuses_cannot_be_approved()
    {
        var rig = new Rig().Chosen();
        rig.W.Devices.Present[FakeDevices.Vdd] = FakeDevices.VddDevice(DeviceState.Started) with { RootEnumerated = false };
        rig.Start();
        rig.Host.ApprovalService.Answer = true;
        rig.Follow().Value = true;
        await rig.Module.WhenIdleAsync();

        Assert.Equal(0, rig.Host.ApprovalService.Count);
        Assert.False(rig.Settings().VddFollow);
        Assert.Contains("not a software display device", rig.Line());
    }

    [Theory]
    [InlineData("plain-hash")]
    [InlineData("other-device")]
    [InlineData("garbage")]
    [InlineData("empty")]
    [InlineData("older-rule")]
    [InlineData("switch-off")]
    public async Task An_approval_that_is_not_the_seal_of_this_devices_rule_counts_for_nothing(string kind)
    {
        var id = FakeDevices.Vdd;
        string olderRule = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(VddRule.Text(id).Replace(VddRule.Version, "sunshine-vdd/0", StringComparison.Ordinal)))).ToLowerInvariant();
        var settings = new SunshineSettings
        {
            VddDevice = id,
            VddFollow = kind != "switch-off",
            VddApproval = kind switch
            {
                "plain-hash" => VddRule.Hash(id),                         // a hand edit: the right hash, not sealed
                "other-device" => "sealed:" + VddRule.Hash(FakeDevices.Vdd2),
                "garbage" => "sealed:not a hash",
                "empty" => "",
                "older-rule" => "sealed:" + olderRule,                     // a later version changed what the rule does
                _ => "sealed:" + VddRule.Hash(id),
            },
        };
        var rig = new Rig();
        rig.Host.SettingsStore.Stored = settings;
        rig.W.Services.Set(ServiceState.Stopped);
        rig.W.Layout.Extend();
        rig.Start();
        await rig.Poll();
        rig.W.Services.Set(ServiceState.Running);
        rig.W.Devices.Set(DeviceState.Disabled);
        rig.Later(60);
        await rig.Poll();

        Assert.False(rig.Module.IsVddApproved());
        Assert.False(rig.Follow().Value);
        Assert.Equal(0, rig.W.Devices.Changes);
        Assert.Empty(rig.W.Layout.Calls);
        Assert.Empty(rig.W.Events);
        if (kind != "switch-off") Assert.Contains("does not match this device", rig.Line());
    }
}

public class VddOrderTests
{
    [Fact]
    public async Task Turning_on_enables_the_display_first_then_starts_sunshine_and_the_question_says_so()
    {
        var rig = new Rig().Approved();
        rig.W.Services.Set(ServiceState.Stopped);
        rig.W.Devices.Set(DeviceState.Disabled);
        rig.Start();
        rig.Host.ApprovalService.Answer = true;

        var outcome = await rig.Module.RequestChangeAsync(true, Origin.Verb, CancellationToken.None);

        Assert.Equal(RequestStatus.Done, outcome.Status);
        Assert.Equal(new[] { @"enable ROOT\DISPLAY\0000 (service Stopped)" }, rig.W.Devices.Calls);
        Assert.Contains("start SunshineService", rig.W.Services.Calls);
        Assert.Equal("effect.verb-on", rig.Host.ApprovalService.Asked[0].Effect.DescriptionKey);
        Assert.Contains(@"turns on the virtual display Example Virtual Display (ROOT\DISPLAY\0000), then starts the Windows service SunshineService", rig.Asked());
        Assert.Contains(@"enabled ROOT\DISPLAY\0000 (before Sunshine starts)", rig.Host.LogSink.All());
    }

    [Fact]
    public async Task Turning_off_stops_sunshine_first_then_disables_the_display_and_remembers_it_did()
    {
        var rig = new Rig().Approved().Start();
        rig.Host.ApprovalService.Answer = true;

        var outcome = await rig.Module.RequestChangeAsync(false, Origin.Tray, CancellationToken.None);

        Assert.Equal(RequestStatus.Done, outcome.Status);
        Assert.Contains("stop SunshineService", rig.W.Services.Calls);
        Assert.Equal(new[] { @"disable ROOT\DISPLAY\0000 (service Stopped)" }, rig.W.Devices.Calls);
        Assert.Equal(rig.W.Boot.UtcTicks, rig.Settings().VddDisabledBoot);
        Assert.Equal(FakeDevices.Vdd, rig.Settings().VddDisabledDevice);
        Assert.Contains(@"stops the Windows service SunshineService, then turns off the virtual display Example Virtual Display (ROOT\DISPLAY\0000)", rig.Asked());
    }

    [Fact]
    public async Task Turning_off_during_a_stream_says_the_stream_ends_and_the_display_goes_after_it()
    {
        var rig = new Rig().Approved().LogStarts().Start();
        rig.W.Tail.Add(FakeLogTail.Connected());
        await rig.Poll();
        await rig.Poll();
        Assert.Equal("effect.page-toggle-streaming-vdd", rig.Page().Primary!.HardwareEffect!.DescriptionKey);
        rig.Host.ApprovalService.Answer = true;

        var outcome = await rig.Module.RequestChangeAsync(false, Origin.Hotkey, CancellationToken.None);

        Assert.True(outcome.EndedStream);
        Assert.Equal("effect.turn-off-streaming", rig.Host.ApprovalService.Asked[0].Effect.DescriptionKey);
        Assert.Contains("the stream ends at once, then Rigbay turns off the virtual display", rig.Asked());
        Assert.Equal(new[] { @"disable ROOT\DISPLAY\0000 (service Stopped)" }, rig.W.Devices.Calls);
    }

    [Fact]
    public async Task A_display_that_cannot_be_enabled_does_not_keep_sunshine_off()
    {
        var rig = new Rig().Approved();
        rig.W.Services.Set(ServiceState.Stopped);
        rig.W.Devices.Set(DeviceState.Disabled);
        rig.W.Devices.EnableAnswer = new DeviceActionResult(DeviceActionStatus.Refused, 0x17);
        rig.Start();
        rig.Host.ApprovalService.Answer = true;

        var outcome = await rig.Module.RequestChangeAsync(true, Origin.Verb, CancellationToken.None);

        Assert.Equal(RequestStatus.Done, outcome.Status);
        Assert.Contains("start SunshineService", rig.W.Services.Calls);
        Assert.Contains(rig.Toasts(), t => t.StartsWith("Sunshine starts, but the virtual display could not be turned on: Windows or the driver refused (code 0x17)", StringComparison.Ordinal));
        Assert.Contains("could not be enabled", rig.Host.LogSink.All());
    }

    [Fact]
    public async Task With_no_other_display_connected_turning_off_leaves_the_display_on()
    {
        var rig = new Rig().Approved();
        rig.W.Layout.MonitorConnected = false;
        rig.W.Layout.PanelConnected = false;
        rig.Start();
        rig.Host.ApprovalService.Answer = true;

        await rig.Module.RequestChangeAsync(false, Origin.Verb, CancellationToken.None);

        Assert.Contains("stop SunshineService", rig.W.Services.Calls);
        Assert.Equal(0, rig.W.Devices.Changes);
        Assert.Contains("no other display is connected", rig.Line());
    }

    [Fact]
    public async Task Without_the_rule_turning_on_and_off_touches_no_device()
    {
        var rig = new Rig().Chosen();
        rig.W.Services.Set(ServiceState.Stopped);
        rig.W.Devices.Set(DeviceState.Disabled);
        rig.Start();
        rig.Host.ApprovalService.Answer = true;

        await rig.Module.RequestChangeAsync(true, Origin.Verb, CancellationToken.None);
        await rig.Module.RequestChangeAsync(false, Origin.Verb, CancellationToken.None);

        Assert.Equal(0, rig.W.Devices.Changes);
        Assert.Equal("detail.turn-on", rig.Host.ApprovalService.Asked[0].Detail!.Value.Key);
        Assert.Equal("effect.page-toggle", rig.Page().Primary!.HardwareEffect!.DescriptionKey);
    }

    [Fact]
    public void The_page_switch_says_what_happens_to_the_display_under_the_rule()
    {
        var rig = new Rig().Approved().Start();
        Assert.Equal("effect.page-toggle-vdd", rig.Page().Primary!.HardwareEffect!.DescriptionKey);
        Assert.Contains("virtual display is turned on before Sunshine starts", rig.Host.Loc.T("effect.page-toggle-vdd"));
    }
}

public class VddOutsideRigbayTests
{
    [Fact]
    public void Initialize_changes_nothing_even_when_the_device_is_out_of_step()
    {
        var rig = new Rig().Approved();
        rig.W.Services.Set(ServiceState.Stopped);
        rig.W.Layout.Extend();
        rig.Start();

        Assert.Equal(0, rig.W.Devices.Changes);
        Assert.Empty(rig.W.Layout.Calls);
        Assert.Empty(rig.W.Events);
        Assert.Equal(0, rig.Host.SettingsStore.Saves);
    }

    [Fact]
    public async Task Sunshine_started_outside_rigbay_gets_its_display_at_the_next_poll()
    {
        var rig = new Rig().Approved();
        rig.W.Devices.Set(DeviceState.Disabled);
        rig.Start();
        await rig.Poll();

        Assert.Equal(new[] { @"enable ROOT\DISPLAY\0000 (service Running)" }, rig.W.Devices.Calls);
        Assert.Contains("started outside Rigbay", rig.Host.LogSink.All());
        Assert.Equal("On, not on the desktop", rig.Now());
    }

    [Fact]
    public async Task Sunshine_stopped_outside_rigbay_loses_its_display_at_the_next_poll()
    {
        var rig = new Rig().Approved();
        rig.W.Services.Set(ServiceState.Stopped);
        rig.Start();
        await rig.Poll();

        Assert.Equal(new[] { @"disable ROOT\DISPLAY\0000 (service Stopped)" }, rig.W.Devices.Calls);
        Assert.Contains("stopped outside Rigbay", rig.Host.LogSink.All());
        Assert.Equal("Off (disabled)", rig.Now());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_service_on_its_way_changes_nothing(bool starting)
    {
        var rig = new Rig().Approved();
        rig.W.Services.Set(starting ? ServiceState.StartPending : ServiceState.StopPending);
        rig.W.Devices.Set(starting ? DeviceState.Disabled : DeviceState.Started);
        rig.Start();
        await rig.Poll();
        Assert.Equal(0, rig.W.Devices.Changes);
    }

    [Fact]
    public async Task Nothing_is_enabled_or_disabled_while_a_stream_runs()
    {
        var rig = new Rig().Approved();
        rig.W.Tail.AddRestart(FakeLogTail.Started, FakeLogTail.Connected());   // a stream runs from the first read on
        rig.W.Devices.Set(DeviceState.Disabled);
        rig.Start();
        await rig.Poll();
        await rig.Poll();
        Assert.Equal(0, rig.W.Devices.Changes);
    }

    [Fact]
    public async Task A_device_that_is_gone_is_left_alone_and_the_page_says_so()
    {
        var rig = new Rig().Approved();
        rig.W.Devices.Present.Remove(FakeDevices.Vdd);
        rig.W.Services.Set(ServiceState.Stopped);
        rig.Start();
        await rig.Poll();

        Assert.Equal(0, rig.W.Devices.Changes);
        Assert.Contains("is not present", rig.Line());
        Assert.Equal("Not found (the driver may have been removed)", rig.Now());
        Assert.Contains(rig.Find<ChoiceRow>("row.vdd-device.header").Options, o => o.Id == FakeDevices.Vdd && rig.Host.Loc.T(o.LabelKey).EndsWith("(not found)", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_restart_required_answer_stops_every_further_try_until_windows_restarts(bool asAnswer)
    {
        var rig = new Rig().Approved();
        rig.W.Devices.Set(DeviceState.Disabled);
        if (asAnswer) rig.W.Devices.EnableAnswer = new DeviceActionResult(DeviceActionStatus.NeedsRestart, 0x22);
        else rig.W.Devices.StateAfterEnable = DeviceState.NeedsRestart;
        rig.Start();
        for (int i = 0; i < 3; i++) { await rig.Poll(); rig.Later(20); }

        Assert.Equal(1, rig.W.Devices.Changes);
        Assert.Single(rig.Toasts(), t => t.Contains("needs a restart", StringComparison.Ordinal));
        Assert.Contains("needs a restart", rig.Line());

        rig.Host.ApprovalService.Answer = true;
        await rig.Module.RequestChangeAsync(false, Origin.Verb, CancellationToken.None);
        Assert.Equal(1, rig.W.Devices.Changes);   // Sunshine stops; the device is left until Windows restarts
        var status = await rig.Host.CommandRegistry.Run("status");
        Assert.Contains("rule: waiting for a Windows restart", status.Output);
    }

    [Fact]
    public async Task Three_failed_device_changes_in_ten_minutes_pause_them_until_the_switch_is_turned_off_and_on()
    {
        var rig = new Rig().Approved();
        rig.W.Devices.Set(DeviceState.Disabled);
        rig.W.Devices.EnableAnswer = new DeviceActionResult(DeviceActionStatus.Failed, 0x1F);
        rig.Start();
        for (int i = 0; i < 5; i++) { await rig.Poll(); rig.Later(15); }

        Assert.Equal(3, rig.W.Devices.Changes);
        Assert.Single(rig.Toasts(), t => t.Contains("Rigbay stopped trying", StringComparison.Ordinal));
        Assert.Contains("Turn this switch off and on to try again", rig.Line());

        rig.Host.ApprovalService.Answer = true;
        rig.Follow().Value = false;
        await rig.Module.WhenIdleAsync();
        rig.Follow().Value = true;
        await rig.Module.WhenIdleAsync();
        await rig.Poll();
        Assert.Equal(4, rig.W.Devices.Changes);
    }
}

public class VddRuleEndTests
{
    [Fact]
    public async Task Turning_the_rule_off_enables_the_display_the_rule_disabled()
    {
        var rig = new Rig().Approved();
        rig.W.Services.Set(ServiceState.Stopped);
        rig.Start();
        await rig.Poll();
        Assert.Equal(DeviceState.Disabled, rig.W.Devices.State());

        rig.Follow().Value = false;
        await rig.Module.WhenIdleAsync();

        Assert.Equal(@"enable ROOT\DISPLAY\0000 (service Stopped)", rig.W.Devices.Calls.Last());
        Assert.Equal(DeviceState.Started, rig.W.Devices.State());
        Assert.False(rig.Settings().VddFollow);
        Assert.Equal("", rig.Settings().VddApproval);
        Assert.Equal(0, rig.Settings().VddDisabledBoot);
        Assert.Contains("the rule ended", rig.Host.LogSink.All());
        Assert.Contains("the rule ended; it was disabled by the rule", rig.Host.LogSink.All());
        Assert.Equal(0, rig.Host.ApprovalService.Count);   // ending the rule asks nothing
    }

    [Theory]
    [InlineData(SunshineModule.NoDevice)]
    [InlineData(FakeDevices.Vdd2)]
    public async Task Choosing_none_or_another_device_ends_the_rule_and_gives_the_old_display_back(string next)
    {
        var rig = new Rig().Approved();
        rig.W.Devices.AddSecond(DeviceState.Started);
        rig.W.Services.Set(ServiceState.Stopped);
        rig.Start();
        await rig.Poll();

        rig.Choice().Value = next;
        await rig.Module.WhenIdleAsync();
        await rig.Poll();

        Assert.Equal(DeviceState.Started, rig.W.Devices.State());
        Assert.Equal(DeviceState.Started, rig.W.Devices.State(FakeDevices.Vdd2));   // the new choice is not approved: untouched
        Assert.False(rig.Settings().VddFollow);
        Assert.Equal(next == SunshineModule.NoDevice ? "" : next, rig.Settings().VddDevice);
        Assert.False(rig.Follow().Value);
    }

    [Theory]
    [InlineData("not-by-the-rule")]
    [InlineData("another-boot")]
    [InlineData("already-enabled")]
    public async Task A_display_the_rule_did_not_disable_in_this_windows_session_is_left_alone(string kind)
    {
        var rig = new Rig().Approved();
        rig.W.Services.Set(ServiceState.Stopped);
        rig.W.Devices.Set(kind == "already-enabled" ? DeviceState.Started : DeviceState.Disabled);
        rig.Settings().VddDisabledBoot = kind switch
        {
            "another-boot" => rig.W.Boot.AddDays(-1).UtcTicks,
            "already-enabled" => rig.W.Boot.UtcTicks,
            _ => 0,
        };
        rig.Settings().VddDisabledDevice = kind == "not-by-the-rule" ? "" : FakeDevices.Vdd;
        rig.Start();

        rig.Follow().Value = false;
        await rig.Module.WhenIdleAsync();

        Assert.Equal(0, rig.W.Devices.Changes);
        Assert.Equal(0, rig.Settings().VddDisabledBoot);
        Assert.Equal("", rig.Settings().VddDisabledDevice);
    }

    [Fact]
    public async Task Shutdown_leaves_the_display_and_the_layout_as_they_are()
    {
        var rig = await VddRig.IdleAsync();
        var events = Assert.Single(rig.W.Events);
        rig.Module.Shutdown();

        Assert.True(events.Disposed);
        Assert.Equal(0, rig.W.Devices.Changes);
        Assert.Empty(rig.W.Layout.Calls);
        Assert.True(rig.VddOnDesktop());
    }
}

public class VddDetachTests
{
    [Fact]
    public async Task The_display_is_taken_off_the_desktop_once_rigbay_has_been_up_30_seconds()
    {
        var rig = await VddRig.IdleAsync();
        Assert.Equal(0, rig.Applies());
        Assert.True(rig.Module.VddCheckRequests >= 1);   // the end of the start grace is a check of its own

        rig.Later(31);
        await rig.Poll();

        Assert.Equal(new[] { "validate", "apply" }, rig.W.Layout.Calls);
        Assert.False(rig.VddOnDesktop());
        Assert.Equal(new[] { new SourcePlacement(1, 0, 0), new SourcePlacement(3, 1920, 0) }, rig.W.Layout.Applied!.Positions);
        Assert.Contains(rig.Toasts(), t => t.Contains("took the virtual display off the desktop", StringComparison.Ordinal));
        Assert.Contains(@"took ROOT\DISPLAY\0000 off the desktop", rig.Host.LogSink.All());
        Assert.Equal("On, not on the desktop", rig.Now());
        Assert.Equal(0, rig.W.Devices.Changes);   // Sunshine runs: the device stays enabled
    }

    [Fact]
    public async Task Never_during_a_stream_and_only_after_sunshines_revert_delay_and_ten_seconds()
    {
        var rig = await VddRig.IdleAsync();
        rig.W.Tail.Add(FakeLogTail.Connected());
        rig.Later(60);
        await rig.Poll();
        Assert.Equal(0, rig.Applies());
        Assert.False(rig.Warning().IsOpen.Value);   // a stream is not a warning

        rig.W.Tail.Add(FakeLogTail.Disconnected());
        await rig.Poll();
        rig.Later(12);
        await rig.Poll();
        Assert.Equal(0, rig.Applies());

        rig.Later(2);
        await rig.Poll();
        Assert.Equal(1, rig.Applies());
    }

    [Fact]
    public async Task The_revert_delay_comes_from_sunshines_configuration()
    {
        var rig = await VddRig.IdleAsync(r => r.Conf("dd_config_revert_delay = 20000\n"));
        rig.W.Tail.Add(FakeLogTail.Connected());
        rig.Later(60);
        await rig.Poll();
        rig.W.Tail.Add(FakeLogTail.Disconnected());
        await rig.Poll();
        rig.Later(29);
        await rig.Poll();
        Assert.Equal(0, rig.Applies());
        rig.Later(2);
        await rig.Poll();
        Assert.Equal(1, rig.Applies());
    }

    [Fact]
    public async Task Never_while_sunshine_holds_the_display_and_the_page_says_why()
    {
        var rig = await VddRig.IdleAsync();
        rig.W.Tail.Add(VddRig.AppliedLine);
        rig.Later(60);
        await rig.Poll();
        Assert.Equal(0, rig.Applies());
        Assert.True(rig.Warning().IsOpen.Value);
        Assert.Contains("still holds the display settings", rig.Host.Loc.Resolve(rig.Warning().Line!.Value));

        rig.W.Tail.Add(VddRig.TryRevertLine);
        await rig.Poll();
        rig.Later(5);
        await rig.Poll();
        Assert.Equal(0, rig.Applies());   // a revert is done only when nothing contradicts it for 10 s

        rig.Later(6);
        await rig.Poll();
        Assert.Equal(1, rig.Applies());
        Assert.False(rig.Warning().IsOpen.Value);
    }

    [Fact]
    public async Task The_log_is_read_again_right_before_the_call()
    {
        var rig = await VddRig.IdleAsync();
        rig.Later(31);
        rig.W.Tail.Add();                      // what the poll reads
        rig.W.Tail.Add(VddRig.AppliedLine);    // a launch that applied its configuration in between: what the fresh read sees
        await rig.Poll();

        Assert.Empty(rig.W.Layout.Calls);
        Assert.True(rig.VddOnDesktop());
    }

    [Fact]
    public async Task An_unknown_hold_is_never_acted_on()
    {
        var rig = new Rig().Approved();   // the log the module reads does not start with Sunshine's first line
        rig.W.Layout.Extend();
        rig.Start();
        await rig.Poll();
        rig.Later(60);
        await rig.Poll();

        Assert.Empty(rig.W.Layout.Calls);
        Assert.Contains("does not show whether Sunshine still holds the display", rig.Line());
    }

    [Fact]
    public async Task A_log_that_cannot_be_read_forgets_the_hold()
    {
        var rig = await VddRig.IdleAsync();
        rig.W.Tail.Readable = false;
        rig.Later(60);
        await rig.Poll();
        Assert.Empty(rig.W.Layout.Calls);
    }

    [Fact]
    public async Task Never_when_it_is_the_only_display()
    {
        var rig = await VddRig.IdleAsync(r => r.W.Layout.OnlyVdd());
        rig.Later(60);
        await rig.Poll();

        Assert.Empty(rig.W.Layout.Calls);
        Assert.True(rig.Warning().IsOpen.Value);
        Assert.Contains("only display", rig.Host.Loc.Resolve(rig.Warning().Line!.Value));
    }

    [Fact]
    public async Task Never_when_it_is_the_main_display()
    {
        var rig = await VddRig.IdleAsync(r => r.W.Layout.VddPrimary());
        rig.Later(60);
        await rig.Poll();

        Assert.Empty(rig.W.Layout.Calls);
        Assert.Contains("main display", rig.Host.Loc.Resolve(rig.Warning().Line!.Value));
    }

    [Fact]
    public async Task When_the_log_hides_streams_the_display_only_follows_sunshine()
    {
        var rig = new Rig().Approved().LogStarts();
        rig.Conf("min_log_level = warning\n");
        rig.W.Devices.Set(DeviceState.Disabled);
        rig.W.Layout.Extend();
        rig.Start();
        await rig.Poll();
        rig.Later(60);
        await rig.Poll();

        Assert.Equal(1, rig.W.Devices.Changes);   // enabled: Sunshine runs
        Assert.Empty(rig.W.Layout.Calls);
        Assert.Contains("log level hides streams", rig.Line());
    }

    [Fact]
    public async Task After_rigbay_enables_the_display_for_sunshine_windows_attaching_it_is_undone_after_the_grace()
    {
        // The 12-14 case: Sunshine is started, the display is enabled first, and Windows puts it on the desktop at once.
        var rig = new Rig().Approved().LogStarts();
        rig.W.Services.Set(ServiceState.Stopped);
        rig.W.Devices.Set(DeviceState.Disabled);
        rig.W.Layout.Extend();
        rig.Start();
        await rig.Poll();
        rig.Later(60);
        rig.Host.ApprovalService.Answer = true;
        await rig.Module.RequestChangeAsync(true, Origin.Tray, CancellationToken.None);
        Assert.True(rig.VddOnDesktop());

        await rig.Poll();
        rig.Later(5);
        await rig.Poll();
        Assert.Equal(0, rig.Applies());

        rig.Later(15);
        await rig.Poll();
        Assert.Equal(1, rig.Applies());
        Assert.False(rig.VddOnDesktop());
    }

    [Fact]
    public async Task A_display_change_asks_for_a_check_and_the_listener_lives_only_while_sunshine_runs()
    {
        var rig = await VddRig.IdleAsync();
        var events = Assert.Single(rig.W.Events);
        int before = rig.Module.VddCheckRequests;
        events.Raise();
        Assert.Equal(before + 1, rig.Module.VddCheckRequests);

        rig.W.Services.Set(ServiceState.Stopped);
        await rig.Poll();
        Assert.True(events.Disposed);

        rig.W.Services.Set(ServiceState.Running);
        await rig.Poll();
        Assert.Equal(2, rig.W.Events.Count);
    }

    [Fact]
    public async Task Without_the_rule_nothing_listens_and_nothing_moves()
    {
        var rig = new Rig().Chosen().LogStarts();
        rig.W.Layout.Extend();
        rig.Start();
        await rig.Poll();
        rig.Later(60);
        await rig.Poll();

        Assert.Empty(rig.W.Events);
        Assert.Empty(rig.W.Layout.Calls);
        Assert.Equal("On, on the desktop", rig.Now());
    }

    [Fact]
    public async Task Three_attempts_in_ten_minutes_pause_it_until_sunshine_is_turned_off()
    {
        var rig = await VddRig.IdleAsync(r => r.W.Layout.ApplyLeavesVdd = true);   // something puts it back each time
        rig.Later(31);
        for (int i = 0; i < 5; i++) { await rig.Poll(); rig.Later(5); }

        Assert.Equal(3, rig.Applies());
        Assert.Single(rig.Toasts(), t => t.Contains("keeps coming back", StringComparison.Ordinal));
        Assert.Contains("came back to the desktop 3 times in 10 minutes", rig.Line());
        var status = await rig.Host.CommandRegistry.Run("status");
        Assert.Contains("rule: paused", status.Output);

        rig.W.Services.Set(ServiceState.Stopped);
        await rig.Poll();
        Assert.Equal(DeviceState.Disabled, rig.W.Devices.State());
        rig.W.Services.Set(ServiceState.Running);
        await rig.Poll();
        Assert.Equal(DeviceState.Started, rig.W.Devices.State());
        rig.Later(20);
        await rig.Poll();
        Assert.Equal(4, rig.Applies());
    }

    [Fact]
    public async Task A_layout_windows_refuses_is_not_applied_and_counts_as_an_attempt()
    {
        var rig = await VddRig.IdleAsync(r => r.W.Layout.ValidateAnswer = 87);
        rig.Later(31);
        for (int i = 0; i < 4; i++) { await rig.Poll(); rig.Later(5); }

        Assert.Equal(3, rig.W.Layout.Count("validate"));
        Assert.Equal(0, rig.Applies());
        Assert.Contains("Windows refused the layout", rig.Host.LogSink.All());
    }
}

public class VddStatusAndTextTests
{
    [Fact]
    public async Task The_status_verb_names_the_display_its_state_and_the_rule_and_changes_nothing()
    {
        var rig = new Rig().Approved();
        rig.W.Devices.Set(DeviceState.Disabled);
        rig.Start();

        var result = await rig.Host.CommandRegistry.Run("status");

        Assert.Contains(@"Virtual display: Example Virtual Display (ROOT\DISPLAY\0000): Off (disabled); rule: on", result.Output);
        Assert.Equal(0, rig.W.Devices.Changes);   // Sunshine runs and the device is off: only the rule's own poll enables it
        Assert.Empty(rig.W.Layout.Calls);
    }

    [Fact]
    public async Task The_status_verb_says_when_no_display_is_chosen()
    {
        var rig = new Rig().Start();
        var result = await rig.Host.CommandRegistry.Run("status");
        Assert.Contains("Virtual display: none chosen", result.Output);
    }

    [Fact]
    public async Task The_state_of_the_display_follows_the_language()
    {
        var rig = new Rig().Approved().Start();
        await rig.Poll();
        Assert.Equal("On, not on the desktop", rig.Now());
        rig.Host.Loc.Switch("vi");
        Assert.Equal("Đang bật, không ở trên màn hình nền", rig.Now());
    }

    [Fact]
    public void Every_text_of_the_rule_is_in_english_and_vietnamese_with_the_same_placeholders()
    {
        var en = FakeLocalisation.Load("en");
        var vi = FakeLocalisation.Load("vi");
        var keys = en.Keys.Where(k => k.Contains("vdd", StringComparison.Ordinal)).ToList();
        Assert.True(keys.Count >= 55, "vdd keys: " + keys.Count);
        foreach (var key in keys)
        {
            Assert.True(vi.ContainsKey(key), key + " is missing in vi");
            Assert.NotEqual(en[key], vi[key]);
            Assert.Equal(Placeholders(en[key]), Placeholders(vi[key]));
        }
        Assert.Contains(@"an instance ID that starts with ROOT\)", en["module.sunshine.row.vdd-device.help"]);
        Assert.Contains(@"ROOT\)", vi["module.sunshine.row.vdd-device.help"]);
    }

    private static string Placeholders(string text) => string.Join(",", Regex.Matches(text, @"\{\d+\}").Select(m => m.Value).Distinct().OrderBy(v => v, StringComparer.Ordinal));
}
