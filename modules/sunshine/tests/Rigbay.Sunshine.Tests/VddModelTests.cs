using System.Security.Cryptography;
using System.Text;
using Rigbay.Sunshine.Sun;

namespace Rigbay.Sunshine.Tests;

// The pure parts of the virtual display rule: the allow-list, the approved text, Sunshine's display hold, the layout without the device, the pause.
// Every instance ID and adapter here is made up.

public class VddPolicyTests
{
    private static DisplayDevice Device(string id, Guid? cls = null, bool root = true) => new(id, "Example", cls ?? VddPolicy.DisplayClass, root, DeviceState.Started);

    [Theory]
    [InlineData(@"ROOT\DISPLAY\0000", true)]
    [InlineData(@"root\display\0000", true)]
    [InlineData(@"ROOT\EXAMPLE_VDD\0001", true)]
    [InlineData(@"PCI\VEN_1234&DEV_0001\3&EXAMPLE&0&10", false)]
    [InlineData(@"USB\VID_1234&PID_0001\EXAMPLE", false)]
    [InlineData(@"SWD\DISPLAY\0000", false)]
    [InlineData(@"ROOT\DISPLAY", false)]
    [InlineData(@"ROOT\DISPLAY\0000\EXTRA", false)]
    [InlineData(@"ROOT\DISPLAY\00 00", false)]
    [InlineData(@"ROOT\DISPLAY\0000""", false)]
    [InlineData(@"X\ROOT\DISPLAY\0000", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_a_root_enumerated_instance_id_of_the_plain_form_is_allowed(string? id, bool allowed) => Assert.Equal(allowed, VddPolicy.IdAllowed(id));

    [Fact]
    public void A_very_long_id_is_refused() => Assert.False(VddPolicy.IdAllowed(@"ROOT\DISPLAY\" + new string('0', 200)));

    [Fact]
    public void A_graphics_card_is_refused_whatever_its_class()
    {
        Assert.False(VddPolicy.Allows(Device(@"PCI\VEN_1234&DEV_0001\3&EXAMPLE&0&10")));
        Assert.False(VddPolicy.Allows(Device(@"PCI\VEN_1234&DEV_0001\3&EXAMPLE&0&10", root: false)));
    }

    [Fact]
    public void A_root_device_of_another_class_is_refused() =>
        Assert.False(VddPolicy.Allows(Device(@"ROOT\SYSTEM\0001", new Guid("4d36e97d-e325-11ce-bfc1-08002be10318"))));

    [Fact]
    public void A_display_device_that_windows_does_not_call_root_enumerated_is_refused() => Assert.False(VddPolicy.Allows(Device(@"ROOT\DISPLAY\0000", root: false)));

    [Fact]
    public void A_software_display_is_allowed_and_nothing_is_allowed_from_nothing()
    {
        Assert.True(VddPolicy.Allows(Device(@"ROOT\DISPLAY\0000")));
        Assert.False(VddPolicy.Allows(null));
    }

    [Theory]
    [InlineData(@"\\?\ROOT#DISPLAY#0000#{5b45201d-f2f2-4f3b-85bb-30ff1f953599}", @"ROOT\DISPLAY\0000")]
    [InlineData(@"\\?\PCI#VEN_1234&DEV_0001#3&EXAMPLE&0&10#{5b45201d-f2f2-4f3b-85bb-30ff1f953599}", @"PCI\VEN_1234&DEV_0001\3&EXAMPLE&0&10")]
    [InlineData(@"\\?\ROOT#DISPLAY#0000", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void The_adapter_path_gives_the_instance_id(string? path, string? id) => Assert.Equal(id, VddPolicy.AdapterInstanceId(path));

    [Fact]
    public void The_approved_text_names_the_device_and_the_three_actions_and_its_version()
    {
        var text = VddRule.Text(@"root\display\0000");
        Assert.Equal(@"sunshine-vdd/1|device:ROOT\DISPLAY\0000|enable-before-start|disable-after-stop|detach-while-idle", text);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant(), VddRule.Hash(@"ROOT\DISPLAY\0000"));
        Assert.NotEqual(VddRule.Hash(@"ROOT\DISPLAY\0000"), VddRule.Hash(@"ROOT\DISPLAY\0001"));
    }
}

public class DisplayHoldTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);
    private const string Version = "[2026-12-05 09:59:00.000]: Info: Sunshine version: 2026.914.0 commit: example";
    private const string Applied = "[2026-12-05 10:00:01.000]: Info: Display device configuration applied successfully.";
    private const string Unavailable = "[2026-12-05 10:00:01.000]: Warning: Display device configuration API is temporarily unavailable. Will retry.";
    private const string TryRevert = "[2026-12-05 10:00:09.000]: Info: Trying to revert applied display device settings. API is available: true";
    private const string TryRevertNoApi = "[2026-12-05 10:00:09.000]: Info: Trying to revert applied display device settings. API is available: false";
    private const string RevertFailed = "[2026-12-05 10:00:09.000]: Warning: Failed to revert display device configuration (will retry once devices are added or removed). Error: example";
    private const string TopologyFailed = "[2026-12-05 10:00:09.000]: Error: Failed to change topology to: [example]";

    [Fact]
    public void Nothing_is_known_until_sunshines_first_line()
    {
        var hold = new DisplayHoldTracker();
        Assert.Equal(HoldState.Unknown, hold.Now(T0));
        hold.Apply(Version, T0);
        Assert.Equal(HoldState.Free, hold.Now(T0));
    }

    [Fact]
    public void An_applied_configuration_is_held_until_a_revert_is_tried_and_nothing_contradicts_it_for_ten_seconds()
    {
        var hold = new DisplayHoldTracker();
        hold.Apply(Version, T0);
        hold.Apply(Applied, T0);
        Assert.Equal(HoldState.Held, hold.Now(T0.AddMinutes(30)));
        hold.Apply(TryRevert, T0.AddMinutes(30));
        Assert.Equal(HoldState.RevertTried, hold.Now(T0.AddMinutes(30).AddSeconds(9)));
        Assert.Equal(HoldState.Free, hold.Now(T0.AddMinutes(30).AddSeconds(10)));
    }

    [Theory]
    [InlineData(RevertFailed)]
    [InlineData(TopologyFailed)]
    [InlineData("[2026-12-05 10:00:09.000]: Error: Retrieved current topology is invalid: [example]")]
    [InlineData("[2026-12-05 10:00:09.000]: Error: Failed to save reverted settings! Undoing changes to modified settings...")]
    public void A_revert_that_fails_keeps_it_held(string failure)
    {
        var hold = new DisplayHoldTracker();
        hold.Apply(Version, T0);
        hold.Apply(Applied, T0);
        hold.Apply(TryRevert, T0);
        hold.Apply(failure, T0);
        Assert.Equal(HoldState.Held, hold.Now(T0.AddMinutes(5)));
    }

    [Fact]
    public void A_failure_line_after_the_ten_seconds_still_means_held()
    {
        var hold = new DisplayHoldTracker();
        hold.Apply(Version, T0);
        hold.Apply(TryRevert, T0);
        Assert.Equal(HoldState.Free, hold.Now(T0.AddSeconds(30)));
        hold.Apply(RevertFailed, T0.AddSeconds(30));
        Assert.Equal(HoldState.Held, hold.Now(T0.AddSeconds(40)));
    }

    [Fact]
    public void A_revert_while_windows_cannot_be_asked_and_a_temporary_failure_are_held()
    {
        var hold = new DisplayHoldTracker();
        hold.Apply(Version, T0);
        hold.Apply(TryRevertNoApi, T0);
        Assert.Equal(HoldState.Held, hold.Now(T0.AddMinutes(1)));

        var other = new DisplayHoldTracker();
        other.Apply(Version, T0);
        other.Apply(Unavailable, T0);
        Assert.Equal(HoldState.Held, other.Now(T0.AddMinutes(1)));
    }

    [Fact]
    public void A_new_log_or_one_that_cannot_be_read_forgets_what_was_known()
    {
        var hold = new DisplayHoldTracker();
        hold.Apply(Version, T0);
        hold.Forget();
        Assert.Equal(HoldState.Unknown, hold.Now(T0.AddHours(1)));
        hold.Apply(Version, T0);
        hold.Apply(Applied, T0);
        hold.Apply(Version, T0);   // Sunshine started again: it reverts what it held at its start
        Assert.Equal(HoldState.Free, hold.Now(T0));
    }

    [Theory]
    [InlineData("Display device configuration applied successfully.")]                                    // no time stamp: not a line of Sunshine's
    [InlineData("[2026-12-05 10:00:01.000]: Debug: Display device configuration applied successfully.")]   // a level Sunshine does not write it at
    [InlineData("[2026-12-05 10:00:01.000]: Info: CLIENT CONNECTED")]
    public void Other_lines_change_nothing(string line)
    {
        var hold = new DisplayHoldTracker();
        hold.Apply(Version, T0);
        hold.Apply(line, T0);
        Assert.Equal(HoldState.Free, hold.Now(T0));
    }
}

public class LayoutPlannerTests
{
    private const string Vdd = @"ROOT\DISPLAY\0000";
    private const string Monitor = @"PCI\VEN_1234&DEV_0001\3&EXAMPLE&0&10";
    private const string Panel = @"PCI\VEN_5678&DEV_0002\3&EXAMPLE&0&20";

    private static LayoutRead Read(params ActivePath[] active) => new(true, active, active.Select(p => new ConnectedTarget(p.AdapterId, p.TargetId)).ToList());

    [Fact]
    public void The_device_is_dropped_the_primary_keeps_its_place_and_the_rest_is_packed_to_its_right()
    {
        // The 12-14 case: monitor (primary) at 0,0, the panel at 1920,0, the virtual display put at 4480,0 by Windows.
        var read = Read(
            new ActivePath(0, Monitor, 4352, 1, 0, 0, 1920, 1080),
            new ActivePath(1, Panel, 8388688, 3, 1920, 0, 2560, 1600),
            new ActivePath(2, Vdd, 256, 5, 4480, 0, 1920, 1080));
        var (verdict, plan) = LayoutPlanner.Detach(read, Vdd);
        Assert.Equal(DetachVerdict.Plan, verdict);
        Assert.Equal(new[] { 0, 1 }, plan!.KeepPaths);
        Assert.Equal(new[] { new SourcePlacement(1, 0, 0), new SourcePlacement(3, 1920, 0) }, plan.Positions);
    }

    [Fact]
    public void A_display_to_the_left_of_the_primary_keeps_its_order_but_moves_to_the_right_and_a_stack_becomes_a_row()
    {
        var read = Read(
            new ActivePath(0, Panel, 8388688, 1, -2560, 0, 2560, 1600),
            new ActivePath(1, Monitor, 4352, 3, 0, 0, 1920, 1080),
            new ActivePath(2, Vdd, 256, 5, 1920, 0, 1920, 1080),
            new ActivePath(3, @"PCI\VEN_5678&DEV_0002\3&EXAMPLE&0&30", 9, 7, 0, 1080, 1280, 1024));
        var (verdict, plan) = LayoutPlanner.Detach(read, Vdd);
        Assert.Equal(DetachVerdict.Plan, verdict);
        Assert.Equal(new[] { 0, 1, 3 }, plan!.KeepPaths);
        Assert.Equal(new[] { new SourcePlacement(3, 0, 0), new SourcePlacement(1, 1920, 0), new SourcePlacement(7, 4480, 0) }, plan.Positions);
    }

    [Fact]
    public void A_clone_is_one_source_and_placed_once()
    {
        var read = Read(
            new ActivePath(0, Monitor, 4352, 1, 0, 0, 1920, 1080),
            new ActivePath(1, Panel, 8388688, 1, 0, 0, 1920, 1080),
            new ActivePath(2, Vdd, 256, 3, 1920, 0, 1920, 1080));
        var (_, plan) = LayoutPlanner.Detach(read, Vdd);
        Assert.Equal(new[] { 0, 1 }, plan!.KeepPaths);
        Assert.Equal(new[] { new SourcePlacement(1, 0, 0) }, plan.Positions);
    }

    [Fact]
    public void The_only_display_is_never_taken_away() =>
        Assert.Equal(DetachVerdict.OnlyDisplay, LayoutPlanner.Detach(Read(new ActivePath(0, Vdd, 256, 1, 0, 0, 1920, 1080)), Vdd).Verdict);

    [Fact]
    public void The_primary_is_never_taken_away() =>
        Assert.Equal(DetachVerdict.Primary, LayoutPlanner.Detach(Read(
            new ActivePath(0, Vdd, 256, 1, 0, 0, 1920, 1080),
            new ActivePath(1, Monitor, 4352, 3, 1920, 0, 1920, 1080)), Vdd).Verdict);

    [Fact]
    public void Not_on_the_desktop_or_not_readable_is_nothing_to_do()
    {
        Assert.Equal(DetachVerdict.NotOnDesktop, LayoutPlanner.Detach(Read(new ActivePath(0, Monitor, 4352, 1, 0, 0, 1920, 1080)), Vdd).Verdict);
        Assert.Equal(DetachVerdict.Unreadable, LayoutPlanner.Detach(LayoutRead.Failed, Vdd).Verdict);
        Assert.Equal(DetachVerdict.Unreadable, LayoutPlanner.Detach(Read(
            new ActivePath(0, Monitor, 4352, 1, 100, 0, 1920, 1080),
            new ActivePath(1, Vdd, 256, 3, 2020, 0, 1920, 1080)), Vdd).Verdict);   // no source at 0,0: no primary to keep
    }

    [Fact]
    public void The_read_knows_the_only_display_and_the_others_connected()
    {
        var read = new LayoutRead(true, new[] { new ActivePath(0, Vdd, 256, 1, 0, 0, 1920, 1080) }, new[] { new ConnectedTarget(Vdd, 256), new ConnectedTarget(Monitor, 4352) });
        Assert.True(read.OnlyDisplay(Vdd));
        Assert.True(read.OthersConnected(Vdd));
        Assert.True(read.OnDesktop(@"root\display\0000"));
        Assert.False(new LayoutRead(true, read.Active, new[] { new ConnectedTarget(Vdd, 256) }).OthersConnected(Vdd));
    }
}

public class AttemptWindowTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_third_attempt_in_ten_minutes_pauses_until_reset()
    {
        var window = new AttemptWindow();
        Assert.False(window.Add(T0));
        Assert.False(window.Add(T0.AddMinutes(4)));
        Assert.True(window.Add(T0.AddMinutes(9)));
        Assert.True(window.Paused);
        Assert.False(window.Add(T0.AddMinutes(9)));   // says "paused" once
        window.Reset();
        Assert.False(window.Paused);
        Assert.False(window.Add(T0.AddMinutes(10)));
    }

    [Fact]
    public void Attempts_spread_over_more_than_ten_minutes_do_not_pause()
    {
        var window = new AttemptWindow();
        for (int i = 0; i < 10; i++) Assert.False(window.Add(T0.AddMinutes(6 * i)));
        Assert.False(window.Paused);
    }
}
