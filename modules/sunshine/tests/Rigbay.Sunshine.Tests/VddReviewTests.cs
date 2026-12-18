using Rigbay.Abstractions;
using Rigbay.Sunshine.Sun;

namespace Rigbay.Sunshine.Tests;

// The cases the review of 3720711 found: an answer that comes after the rule ended, a record that names its device, nothing after Shutdown,
// a refusal said once, an adapter Windows did not name, restart-required for the whole Windows session, a stale yes to the rule.

public class VddStaleAnswerTests
{
    [Fact]
    public async Task A_yes_to_turn_on_that_comes_after_the_rule_ended_starts_sunshine_and_leaves_the_device_alone()
    {
        var rig = new Rig().Approved();
        rig.W.Services.Set(ServiceState.Stopped);
        rig.W.Devices.Set(DeviceState.Disabled);
        rig.Start();
        var follow = rig.Follow();
        rig.Host.ApprovalService.Answer = true;
        rig.Host.ApprovalService.WhileAsking = () =>
        {
            follow.Value = false;   // the owner ends the rule while the on/off question is open
            Assert.True(SpinWait.SpinUntil(() => !rig.Settings().VddFollow, 5000));
        };

        var outcome = await rig.Module.RequestChangeAsync(true, Origin.Verb, CancellationToken.None);
        await rig.Module.WhenIdleAsync();

        Assert.Equal(RequestStatus.Done, outcome.Status);
        Assert.Contains("start SunshineService", rig.W.Services.Calls);
        Assert.Equal(0, rig.W.Devices.Changes);
        Assert.Equal(DeviceState.Disabled, rig.W.Devices.State());
        Assert.Contains("ended while the question was open", rig.Host.LogSink.All());
    }

    [Fact]
    public async Task A_yes_to_turn_off_that_comes_after_another_device_was_chosen_disables_nothing()
    {
        var rig = new Rig().Approved();
        rig.W.Devices.AddSecond();
        rig.Start();
        var choice = rig.Choice();
        rig.Host.ApprovalService.Answer = true;
        rig.Host.ApprovalService.WhileAsking = () =>
        {
            choice.Value = FakeDevices.Vdd2;
            Assert.True(SpinWait.SpinUntil(() => rig.Settings().VddDevice == FakeDevices.Vdd2, 5000));
        };

        await rig.Module.RequestChangeAsync(false, Origin.Tray, CancellationToken.None);
        await rig.Module.WhenIdleAsync();

        Assert.Contains("stop SunshineService", rig.W.Services.Calls);
        Assert.Equal(0, rig.W.Devices.Changes);
        Assert.Equal(DeviceState.Started, rig.W.Devices.State());
        Assert.Equal(DeviceState.Started, rig.W.Devices.State(FakeDevices.Vdd2));
    }

    [Fact]
    public async Task Turning_the_switch_off_while_its_question_is_open_makes_a_later_yes_count_for_nothing()
    {
        var rig = new Rig().Chosen().Start();
        var follow = rig.Follow();
        rig.Host.ApprovalService.Answer = true;
        rig.Host.ApprovalService.WhileAsking = () => follow.Value = false;

        follow.Value = true;
        await rig.Module.WhenIdleAsync();

        Assert.Equal(1, rig.Host.ApprovalService.Count);
        Assert.False(rig.Settings().VddFollow);
        Assert.Equal("", rig.Settings().VddApproval);
        Assert.False(rig.Module.IsVddApproved());
        Assert.False(follow.Value);
        Assert.Contains("counts for nothing", rig.Host.LogSink.All());
    }
}

public class VddRecordTests
{
    [Fact]
    public async Task The_end_of_the_rule_gives_back_only_the_device_the_rule_disabled_and_keeps_the_record_while_it_is_gone()
    {
        var rig = new Rig().Approved();
        rig.W.Devices.AddSecond(DeviceState.Disabled);            // the owner disabled this one: the rule never touched it
        rig.Settings().VddDisabledBoot = rig.W.Boot.UtcTicks;      // the rule disabled the first one in this Windows session...
        rig.Settings().VddDisabledDevice = FakeDevices.Vdd;
        rig.W.Devices.Present.Remove(FakeDevices.Vdd);             // ...and it is gone now
        rig.W.Services.Set(ServiceState.Stopped);
        rig.Start();
        rig.Host.ApprovalService.Answer = true;

        rig.Choice().Value = FakeDevices.Vdd2;                     // ends the rule for the first: its record is kept
        await rig.Module.WhenIdleAsync();
        Assert.Equal(FakeDevices.Vdd, rig.Settings().VddDisabledDevice);
        Assert.Equal(rig.W.Boot.UtcTicks, rig.Settings().VddDisabledBoot);

        rig.Follow().Value = true;                                 // the rule for the second, approved...
        await rig.Module.WhenIdleAsync();
        Assert.True(rig.Module.IsVddApproved());
        rig.Follow().Value = false;                                // ...and ended: the second is not the one the rule disabled
        await rig.Module.WhenIdleAsync();

        Assert.Equal(0, rig.W.Devices.Changes);
        Assert.Equal(DeviceState.Disabled, rig.W.Devices.State(FakeDevices.Vdd2));
        Assert.Equal(FakeDevices.Vdd, rig.Settings().VddDisabledDevice);

        rig.W.Devices.Present[FakeDevices.Vdd] = FakeDevices.VddDevice(DeviceState.Disabled);   // the first comes back in the same session
        rig.Follow().Value = true;
        await rig.Module.WhenIdleAsync();
        rig.Follow().Value = false;
        await rig.Module.WhenIdleAsync();

        Assert.Equal(new[] { @"enable ROOT\DISPLAY\0000 (service Stopped)" }, rig.W.Devices.Calls);
        Assert.Equal(DeviceState.Started, rig.W.Devices.State());
        Assert.Equal(DeviceState.Disabled, rig.W.Devices.State(FakeDevices.Vdd2));
        Assert.Equal("", rig.Settings().VddDisabledDevice);
        Assert.Equal(0, rig.Settings().VddDisabledBoot);
    }
}

public class VddShutdownTests
{
    [Fact]
    public async Task No_layout_call_is_made_once_shutdown_began()
    {
        var rig = await VddRig.IdleAsync();
        rig.Later(31);
        rig.W.Layout.OnValidate = () => rig.Module.Shutdown();   // the module is stopped between the two calls

        await rig.Poll();

        Assert.Equal(new[] { "validate" }, rig.W.Layout.Calls);
        Assert.True(rig.VddOnDesktop());
        Assert.Contains("was not taken off the desktop: Rigbay is stopping", rig.Host.LogSink.All());
    }

    [Fact]
    public async Task No_device_call_is_made_once_shutdown_began()
    {
        var rig = new Rig().Approved();
        rig.W.Services.Set(ServiceState.Stopped);
        rig.Start();
        int finds = 0;
        rig.W.Devices.OnFind = () => { if (Interlocked.Increment(ref finds) == 1) rig.Module.Shutdown(); };   // stopped while the poll looks at the device

        await rig.Poll();

        Assert.Equal(0, rig.W.Devices.Changes);
        Assert.Equal(DeviceState.Started, rig.W.Devices.State());
        Assert.Contains("was not disabled (Sunshine is off", rig.Host.LogSink.All());
        Assert.Contains("Rigbay is stopping", rig.Host.LogSink.All());
    }

    [Fact]
    public async Task No_display_listener_is_made_once_shutdown_began()
    {
        var rig = new Rig().Approved().Start();
        int finds = 0;
        rig.W.Devices.OnFind = () => { if (Interlocked.Increment(ref finds) == 1) rig.Module.Shutdown(); };

        await rig.Poll();

        Assert.Empty(rig.W.Events);
    }

    [Fact]
    public void No_check_timer_is_made_once_shutdown_began()
    {
        var rig = new Rig();
        rig.W.AutoPoll = true;
        rig.Start();
        rig.Module.RequestVddCheck(TimeSpan.FromMinutes(1));
        Assert.True(rig.Module.VddTimerArmed);

        rig.Module.Shutdown();
        Assert.False(rig.Module.VddTimerArmed);
        int requests = rig.Module.VddCheckRequests;
        rig.Module.RequestVddCheck(TimeSpan.FromMinutes(1));
        Assert.False(rig.Module.VddTimerArmed);
        Assert.Equal(requests, rig.Module.VddCheckRequests);
    }

    [Fact]
    public async Task A_disable_windows_accepted_is_recorded_even_when_rigbay_stops_while_it_waits()
    {
        var rig = new Rig().Approved();
        rig.W.Services.Set(ServiceState.Stopped);
        rig.W.Devices.StateAfterDisable = DeviceState.Started;   // the device takes its time
        rig.W.Devices.OnDisable = () => rig.Host.CancelStop();  // and the host stops the module meanwhile
        rig.Start();

        await rig.Poll();

        Assert.Equal(1, rig.W.Devices.Changes);
        Assert.Equal(rig.W.Boot.UtcTicks, rig.Settings().VddDisabledBoot);
        Assert.Equal(FakeDevices.Vdd, rig.Settings().VddDisabledDevice);
        Assert.Contains("not waited for, Rigbay is stopping", rig.Host.LogSink.All());
        Assert.DoesNotContain(rig.Toasts(), t => t.Contains("stopped trying", StringComparison.Ordinal));
    }
}

public class VddRefusalTests
{
    [Fact]
    public async Task A_disable_refused_for_want_of_another_display_is_said_once_and_stays_refused()
    {
        var rig = new Rig().Approved();
        rig.W.Services.Set(ServiceState.Stopped);
        rig.W.Layout.MonitorConnected = false;
        rig.W.Layout.PanelConnected = false;
        rig.Start();
        for (int i = 0; i < 5; i++) { await rig.Poll(); rig.Later(15); }

        Assert.Equal(0, rig.W.Devices.Changes);
        Assert.Single(rig.Host.LogSink.Entries, e => e.Message.Contains("was not disabled", StringComparison.Ordinal));
        Assert.Contains("no other display is connected", rig.Line());

        rig.W.Layout.MonitorConnected = true;
        await rig.Poll();
        Assert.Equal(DeviceState.Disabled, rig.W.Devices.State());
    }

    [Fact]
    public async Task A_target_on_an_adapter_windows_did_not_name_is_never_the_other_display()
    {
        var rig = new Rig().Approved();
        rig.W.Services.Set(ServiceState.Stopped);
        rig.W.Layout.MonitorConnected = false;
        rig.W.Layout.PanelConnected = false;
        rig.W.Layout.UnknownConnected = true;   // it might be the virtual display's own target
        rig.Start();
        await rig.Poll();

        Assert.Equal(0, rig.W.Devices.Changes);
        Assert.Contains("did not name every display adapter", rig.Line());
        Assert.Contains("could not be read fully", rig.Host.LogSink.All());
    }

    [Fact]
    public async Task An_active_display_on_an_adapter_windows_did_not_name_stops_the_detach()
    {
        var rig = await VddRig.IdleAsync(r => r.W.Layout.UnknownActive = true);
        rig.Later(60);
        await rig.Poll();

        Assert.Empty(rig.W.Layout.Calls);
        Assert.True(rig.VddOnDesktop());
    }

    [Fact]
    public void A_read_with_an_unnamed_adapter_has_no_other_display_and_no_plan()
    {
        const string vdd = @"ROOT\DISPLAY\0000", monitor = @"PCI\VEN_1234&DEV_0001\3&EXAMPLE&0&10";
        var active = new[] { new ActivePath(0, monitor, 4352, 1, 0, 0, 1920, 1080), new ActivePath(1, vdd, 256, 3, 1920, 0, 1920, 1080) };
        var withUnknownTarget = new LayoutRead(true, active, new[] { new ConnectedTarget(vdd, 256), new ConnectedTarget(monitor, 4352), new ConnectedTarget("", 7) });
        Assert.True(withUnknownTarget.HasUnknown);
        Assert.False(withUnknownTarget.OthersConnected(vdd));
        Assert.Equal(DetachVerdict.Unreadable, LayoutPlanner.Detach(withUnknownTarget, vdd).Verdict);

        var named = new LayoutRead(true, active, new[] { new ConnectedTarget(vdd, 256), new ConnectedTarget(monitor, 4352) });
        Assert.False(named.HasUnknown);
        Assert.True(named.OthersConnected(vdd));
        Assert.Equal(DetachVerdict.Plan, LayoutPlanner.Detach(named, vdd).Verdict);
    }
}

public class VddRestartSessionTests
{
    [Fact]
    public async Task Restart_required_holds_for_the_whole_windows_session_across_a_rigbay_restart()
    {
        var rig = new Rig().Approved();
        rig.W.Devices.Set(DeviceState.Disabled);
        rig.W.Devices.EnableAnswer = new DeviceActionResult(DeviceActionStatus.NeedsRestart, 0x22);
        rig.Start();
        await rig.Poll();
        Assert.Equal(1, rig.W.Devices.Changes);
        Assert.Equal(rig.W.Boot.UtcTicks, rig.Settings().VddRestartBoot);

        var again = new Rig();                              // Rigbay restarts in the same Windows session
        again.Host.SettingsStore.Stored = rig.Settings();
        again.W.Devices.Set(DeviceState.Disabled);
        again.Start();
        await again.Poll();
        Assert.Equal(0, again.W.Devices.Changes);
        Assert.Empty(again.Toasts());
        Assert.Contains("needs a restart", again.Line());

        var rebooted = new Rig();                           // Windows restarted
        rebooted.Host.SettingsStore.Stored = rig.Settings();
        rebooted.W.Boot = rig.W.Boot.AddDays(1);
        rebooted.W.Devices.Set(DeviceState.Disabled);
        rebooted.Start();
        await rebooted.Poll();
        Assert.Equal(1, rebooted.W.Devices.Changes);
        Assert.Equal(DeviceState.Started, rebooted.W.Devices.State());
    }
}
