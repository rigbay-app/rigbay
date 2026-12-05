using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Rigbay.Abstractions;

namespace Rigbay.Scenes.Tests;

/// <summary>A scene that starts from a reading on the metrics bus: the fake bus (values over time, stale values, no publisher), start and end with the grace, the approval, the page.</summary>
public class ReadingTests
{
    private const string Streaming = "sunshine.streaming";

    private static async Task<Rig> Armed(params SceneSettings[] scenes)
    {
        var rig = new Rig();
        if (scenes.Length == 0) scenes = new[] { Rig.ReadingScene() };
        foreach (var s in scenes) rig.Approved(s);
        rig.Seed(scenes);
        return await rig.StartAsync();
    }

    /// <summary>The clock moves by <paramref name="seconds"/>, the publisher publishes (when it does), the module looks once: what the 5 s poll does.</summary>
    private static async Task Step(Rig rig, int seconds, double? value, string metric = Streaming)
    {
        rig.Now += TimeSpan.FromSeconds(seconds);
        if (value is { } v) rig.Bus.Put(metric, v);
        await rig.Tick();
    }

    private static string Line(Rig rig, string id = "scene-r") => rig.Words(rig.Runtime.ViewOf(id).Line.Value);

    // ------------------------------------------------------------------ settings and the fingerprint

    /// <summary>The fingerprint as it was before readings existed (a copy of the old code), to prove a programs scene did not change.</summary>
    private static string OldFingerprint(SceneSettings scene)
    {
        var sb = new StringBuilder();
        static void F(StringBuilder b, string? s) { s ??= ""; b.Append(s.Length).Append(':').Append(s).Append(';'); }
        F(sb, scene.Id);
        F(sb, scene.Games.Count.ToString());
        foreach (var g in scene.Games) F(sb, g.ToLowerInvariant());
        F(sb, scene.Steps.Count.ToString());
        foreach (var s in scene.Steps)
        {
            F(sb, s.Module); F(sb, s.Verb); F(sb, s.Args.Count.ToString());
            foreach (var a in s.Args) F(sb, a);
            F(sb, s.Undo);
            if (s.Undo == UndoMode.Fixed)
            {
                F(sb, s.UndoModule); F(sb, s.UndoVerb); F(sb, s.UndoArgs.Count.ToString());
                foreach (var a in s.UndoArgs) F(sb, a);
            }
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }

    [Fact]
    public void A_programs_scene_keeps_its_fingerprint_so_the_update_asks_nobody_again()
    {
        var scene = Rig.Scene();
        Assert.Equal(OldFingerprint(scene), ScenePlans.Fingerprint(scene));
        scene.Games = new() { "A.exe", "b.exe" };
        Assert.Equal(OldFingerprint(scene), ScenePlans.Fingerprint(scene));
        // the reading fields of a programs scene are not in it
        scene.Metric = "cpu.temp"; scene.Compare = Comparison.Below; scene.Value = 9;
        Assert.Equal(OldFingerprint(scene), ScenePlans.Fingerprint(scene));
    }

    [Fact]
    public async Task Settings_written_before_readings_existed_load_as_a_programs_scene_that_is_still_approved()
    {
        var rig = new Rig();
        var scene = Rig.Scene();
        scene.ApprovedFingerprint = OldFingerprint(scene);
        rig.Verbs.Approve(ScenePlans.Build(scene));
        // the JSON of an old file: none of the new fields is there
        var old = JsonSerializer.Serialize(new { Scenes = new[] { new { scene.Id, scene.Name, Enabled = true, scene.Games, scene.Steps, scene.ApprovedFingerprint } } });
        Assert.DoesNotContain("Trigger", old);
        Assert.DoesNotContain("Metric", old);
        rig.Host.SettingsStore.Json = old;
        await rig.StartAsync();
        var loaded = rig.Stored();
        Assert.Equal(TriggerKind.Programs, loaded.Trigger);
        Assert.True(rig.Runtime.IsArmed(loaded));
        rig.Procs.Start("game.exe");
        await rig.Tick();
        Assert.Equal(1, rig.Verbs.Count("start"));
        Assert.Empty(rig.Runtime.AskedReadings);
    }

    [Fact]
    public void Two_reading_scenes_differ_by_metric_comparison_or_value_and_a_reading_never_equals_a_programs_scene()
    {
        var a = Rig.ReadingScene();
        var print = ScenePlans.Fingerprint(a);
        Assert.NotEqual(print, ScenePlans.Fingerprint(Rig.ReadingScene(metric: "sunshine.clients")));
        Assert.NotEqual(print, ScenePlans.Fingerprint(Rig.ReadingScene(compare: Comparison.Below)));
        Assert.NotEqual(print, ScenePlans.Fingerprint(Rig.ReadingScene(value: 2)));
        Assert.NotEqual(print, ScenePlans.Fingerprint(Rig.Scene("scene-r", "Streaming")));
        // the name and the (unused) programs of a reading scene are not in it
        var renamed = Rig.ReadingScene(name: "Other");
        renamed.Games = new() { "x.exe" };
        Assert.Equal(print, ScenePlans.Fingerprint(renamed));
    }

    [Theory]
    [InlineData("metric")]
    [InlineData("compare")]
    [InlineData("value")]
    public async Task Changing_the_metric_the_comparison_or_the_value_asks_the_owner_again(string what)
    {
        var rig = await Armed();
        Assert.True(rig.Runtime.IsArmed(rig.Stored("scene-r")));
        var view = rig.Runtime.ViewOf("scene-r");
        switch (what)
        {
            case "metric": view.Metric.Value = "sunshine.clients"; break;
            case "compare": view.Compare.Value = Comparison.Below; break;
            default: view.Value.Value = "2"; break;
        }
        var scene = rig.Stored("scene-r");
        Assert.True(scene.Enabled);                                      // still switched on ...
        Assert.False(rig.Runtime.IsArmed(scene));                         // ... but not armed: it needs the owner's yes again
        Assert.Empty(rig.Runtime.AskedReadings);                          // and so it asks the bus for nothing
        rig.Bus.Put(scene.Metric, 1);
        await rig.Tick(5);
        Assert.Equal(0, rig.Verbs.Count("start"));
        Assert.Equal("Needs your approval", Line(rig));
    }

    [Fact]
    public async Task Switching_the_trigger_of_an_approved_scene_asks_again_both_ways()
    {
        var rig = await Armed(Rig.Scene());
        var view = rig.Runtime.ViewOf("scene-a");
        view.Trigger.Value = TriggerKind.Reading;
        Assert.False(rig.Runtime.IsArmed(rig.Stored("scene-a")));
        view.Trigger.Value = TriggerKind.Programs;
        Assert.True(rig.Runtime.IsArmed(rig.Stored("scene-a")));          // back to what was approved: the same fingerprint
    }

    [Fact]
    public void A_reading_scene_needs_a_valid_metric_comparison_and_value()
    {
        Assert.Equal(SceneProblem.None, SceneRules.Check(Rig.ReadingScene()));
        Assert.Equal(SceneProblem.BadMetric, SceneRules.Check(Rig.ReadingScene(metric: "")));
        Assert.Equal(SceneProblem.BadMetric, SceneRules.Check(Rig.ReadingScene(metric: "Sunshine Streaming")));
        Assert.Equal(SceneProblem.BadCompare, SceneRules.Check(Rig.ReadingScene(compare: "more")));
        Assert.Equal(SceneProblem.BadValue, SceneRules.Check(Rig.ReadingScene(value: double.NaN)));
        // a reading scene does not need programs; a programs scene still does
        Assert.Equal(SceneProblem.NoGames, SceneRules.Check(new SceneSettings { Id = "a", Name = "a", Steps = Rig.Scene().Steps }));
    }

    [Fact]
    public async Task A_hand_edited_unknown_trigger_is_a_programs_scene_and_is_not_armed_by_the_old_fingerprint()
    {
        var rig = new Rig();
        var scene = rig.Approved(Rig.ReadingScene());
        scene.Trigger = "sometimes";
        rig.Seed(scene);
        await rig.StartAsync();
        rig.Runtime.SceneSnapshot(out var loaded);
        Assert.Equal(TriggerKind.Programs, loaded.Single().Trigger);       // an unknown word is the default, which no longer matches what was approved
        Assert.False(rig.Runtime.IsArmed(loaded.Single()));
        Assert.Equal(0, rig.Ticker.Created);
    }

    // ------------------------------------------------------------------ asking the bus

    [Fact]
    public async Task A_reading_is_asked_for_in_the_background_only_and_only_while_the_scene_is_on_and_approved()
    {
        var rig = new Rig();
        var off = Rig.ReadingScene("scene-off", "Off", enabled: false);
        rig.Approved(off);
        var unapproved = Rig.ReadingScene("scene-new", "New", "gpu.usage");
        rig.Seed(off, unapproved);
        await rig.StartAsync();
        Assert.Empty(rig.Bus.Asked);                                      // off, and never approved: nobody is asked
        Assert.Equal(0, rig.Ticker.Created);

        // switching the approved scene on asks for its reading, at the poll interval
        rig.Runtime.ViewOf("scene-off").Enabled.Value = true;
        await rig.Module.WhenIdleAsync();
        Assert.Equal(new[] { (Streaming, TimeSpan.FromSeconds(5)) }, rig.Bus.Asked.ToArray());
        Assert.Equal(0, rig.Bus.PlainSubscribes);
        Assert.Equal(0, rig.Bus.Publishes);

        // and switching it off drops the request again
        rig.Runtime.ViewOf("scene-off").Enabled.Value = false;
        await rig.Module.WhenIdleAsync();
        Assert.Empty(rig.Bus.Asked);
        Assert.False(rig.Runtime.Polling);
    }

    [Fact]
    public async Task Scenes_on_one_reading_share_one_request_and_it_stays_while_a_run_is_open()
    {
        var rig = await Armed(Rig.ReadingScene("scene-r", "One"), Rig.ReadingScene("scene-s", "Two", compare: Comparison.Equal));
        Assert.Single(rig.Bus.Asked);
        await Step(rig, 0, 1);
        Assert.Equal(2, rig.Verbs.Count("start"));
        // one of them is switched off: its run is put back, the other one still needs the reading
        rig.Runtime.ViewOf("scene-s").Enabled.Value = false;
        await rig.Module.WhenIdleAsync();
        Assert.Equal(1, rig.Verbs.Count("end"));
        Assert.Single(rig.Bus.Asked);
        // the last one is switched off too: its open run is put back and the request goes with it
        rig.Runtime.ViewOf("scene-r").Enabled.Value = false;
        await rig.Module.WhenIdleAsync();
        Assert.Equal(2, rig.Verbs.Count("end"));
        Assert.Empty(rig.Bus.Asked);
        Assert.False(rig.Runtime.Polling);
    }

    [Fact]
    public async Task Shutdown_drops_the_requests()
    {
        var rig = await Armed();
        Assert.Single(rig.Bus.Asked);
        rig.Module.Shutdown();
        Assert.Empty(rig.Bus.Asked);
    }

    // ------------------------------------------------------------------ start and end

    [Fact]
    public async Task The_scene_starts_while_the_reading_holds_and_ends_after_the_grace_once_it_stopped_holding()
    {
        var rig = await Armed();
        await Step(rig, 0, 0);                                            // streaming = 0: nothing
        Assert.Equal(0, rig.Verbs.Count("start"));
        Assert.Equal("Waiting while sunshine.streaming at or above 1", Line(rig));
        await Step(rig, 5, 1);                                            // a client connects
        Assert.Equal(1, rig.Verbs.Count("start"));
        Assert.Equal("run1", rig.State("scene-r").RunId);
        Assert.StartsWith("Running since", Line(rig));
        await Step(rig, 5, 1);
        Assert.Equal(1, rig.Verbs.Count("start"));                        // started once
        await Step(rig, 5, 0);                                            // 1 -> 0: the grace begins
        Assert.Equal(0, rig.Verbs.Count("end"));
        Assert.Equal("The reading stopped holding; putting things back soon", Line(rig));
        await Step(rig, 5, 0);                                            // 5 s: not yet
        Assert.Equal(0, rig.Verbs.Count("end"));
        await Step(rig, 5, 0);                                            // 10 s: now
        Assert.Equal(1, rig.Verbs.Count("end"));
        Assert.Null(rig.State("scene-r").RunId);
        Assert.Equal("ran", rig.Stored("scene-r").LastKind);
        Assert.Equal(0, rig.Verbs.OpenCount);
    }

    [Fact]
    public async Task A_reading_that_flaps_one_zero_one_inside_the_grace_keeps_one_run()
    {
        var rig = await Armed();
        await Step(rig, 0, 1);
        await Step(rig, 5, 0);
        await Step(rig, 4, 1);                                            // back after 4 s: inside the 10 s grace
        Assert.Equal(0, rig.Verbs.Count("end"));
        Assert.Equal(1, rig.Verbs.Count("start"));
        // the grace starts over from the next time it stops holding
        await Step(rig, 5, 0);
        await Step(rig, 5, 0);
        Assert.Equal(0, rig.Verbs.Count("end"));
        await Step(rig, 5, 0);
        Assert.Equal(1, rig.Verbs.Count("end"));
        Assert.Equal(1, rig.Verbs.Count("start"));
    }

    [Theory]
    [InlineData(Comparison.Above, 5, 4.9, 5, 9)]
    [InlineData(Comparison.Above, 5, 0, 9, 5)]
    [InlineData(Comparison.Below, 5, 5.1, 5, 0)]
    [InlineData(Comparison.Below, 5, 9, 0, 5)]
    [InlineData(Comparison.Equal, 5, 4, 5, 5)]
    [InlineData(Comparison.Equal, 5, 6, 5, 5)]
    public async Task The_three_comparisons_hold_on_the_right_side_of_the_value(string compare, double limit, double notHolding, double holding, double alsoHolding)
    {
        var rig = await Armed(Rig.ReadingScene(compare: compare, value: limit));
        await Step(rig, 0, notHolding);
        Assert.Equal(0, rig.Verbs.Count("start"));
        await Step(rig, 5, holding);
        Assert.Equal(1, rig.Verbs.Count("start"));
        await Step(rig, 5, alsoHolding);
        Assert.Equal(1, rig.Verbs.Count("start"));
        Assert.Null(rig.State("scene-r").Missing);
    }

    // ------------------------------------------------------------------ no data

    [Fact]
    public async Task No_publisher_is_no_data_no_start_and_the_page_says_so()
    {
        var rig = await Armed();
        await rig.Tick(5);
        await rig.Tick(5);
        Assert.Equal(0, rig.Verbs.Count("start"));
        Assert.Equal("No data from sunshine.streaming", Line(rig));
        Assert.Equal("no data from sunshine.streaming", rig.Runtime.ViewOf("scene-r").Now.Value);
    }

    [Fact]
    public async Task A_value_older_than_twice_the_interval_is_no_data_not_the_value()
    {
        var rig = await Armed();
        await Step(rig, 0, 1);
        Assert.Equal(1, rig.Verbs.Count("start"));
        // the publisher stops publishing: the last value (1) is 10 s old at the next look, then older
        await Step(rig, 10, null);                                        // 10 s old: still fresh (the limit is twice the interval)
        Assert.Null(rig.State("scene-r").Missing);
        await Step(rig, 5, null);                                         // 15 s old: no data; the grace begins
        Assert.NotNull(rig.State("scene-r").Missing);
        Assert.Equal("No data from sunshine.streaming; putting things back soon", Line(rig));
        await Step(rig, 5, null);
        Assert.Equal(0, rig.Verbs.Count("end"));
        await Step(rig, 5, null);                                         // 10 s of no data: ended, like a "false"
        Assert.Equal(1, rig.Verbs.Count("end"));
    }

    [Fact]
    public async Task A_stale_value_never_starts_a_scene()
    {
        var rig = new Rig();
        rig.Seed(rig.Approved(Rig.ReadingScene()));
        rig.Bus.PutAt(Streaming, 1, rig.Now - TimeSpan.FromMinutes(5));  // the bus remembers an old "streaming"
        await rig.StartAsync();
        await rig.Tick(5);
        Assert.Equal(0, rig.Verbs.Count("start"));
        await Step(rig, 5, 1);                                            // a fresh one does
        Assert.Equal(1, rig.Verbs.Count("start"));
    }

    [Fact]
    public async Task A_withdrawn_reading_is_no_data()
    {
        var rig = await Armed();
        await Step(rig, 0, 1);
        Assert.Equal(1, rig.Verbs.Count("start"));
        rig.Bus.Take(Streaming);
        await Step(rig, 5, null);
        Assert.NotNull(rig.State("scene-r").Missing);
        await Step(rig, 5, null);
        await Step(rig, 5, null);
        Assert.Equal(1, rig.Verbs.Count("end"));
    }

    [Fact]
    public async Task No_data_that_ends_inside_the_grace_keeps_the_run()
    {
        var rig = await Armed();
        await Step(rig, 0, 1);
        rig.Bus.Take(Streaming);
        await Step(rig, 5, null);
        Assert.NotNull(rig.State("scene-r").Missing);
        await Step(rig, 4, 1);                                            // the publisher is back after 4 s
        Assert.Equal(0, rig.Verbs.Count("end"));
        Assert.Null(rig.State("scene-r").Missing);
    }

    // ------------------------------------------------------------------ mixed scenes

    [Fact]
    public async Task A_programs_scene_and_a_reading_scene_run_side_by_side_and_end_newest_first()
    {
        var rig = await Armed(Rig.Scene(), Rig.ReadingScene());
        rig.Procs.Start("game.exe");
        await Step(rig, 0, 1);
        Assert.Equal(2, rig.Verbs.Count("start"));
        Assert.Equal("run1", rig.State("scene-a").RunId);
        Assert.Equal("run2", rig.State("scene-r").RunId);
        // the stream ends first: the reading scene, started last, is put back first; the game's scene goes on
        await Step(rig, 5, 0);
        await Step(rig, 5, 0);
        await Step(rig, 5, 0);
        Assert.Equal(new[] { "run2" }, rig.Verbs.Ended);
        Assert.Equal("run1", rig.State("scene-a").RunId);
        // now the game ends
        rig.Procs.StopAll();
        await Step(rig, 5, 0);
        await Step(rig, 5, 0);
        await Step(rig, 5, 0);
        Assert.Equal(new[] { "run2", "run1" }, rig.Verbs.Ended);
    }

    [Fact]
    public async Task The_older_scene_waits_when_the_newer_one_is_not_due_yet()
    {
        var rig = await Armed(Rig.Scene(), Rig.ReadingScene());
        await Step(rig, 0, 1);                                            // the reading scene starts first (no game yet)
        rig.Procs.Start("game.exe");
        await Step(rig, 5, 1);                                            // the game's scene starts second (newer)
        Assert.Equal("run2", rig.State("scene-a").RunId);
        await Step(rig, 5, 0);                                            // the stream ends, the game goes on
        await Step(rig, 5, 0);
        await Step(rig, 5, 0);
        Assert.Empty(rig.Verbs.Ended);                                    // the older (reading) run is not put back from under the newer one
        Assert.Equal("Waiting for Gaming to end first", Line(rig));
        rig.Procs.StopAll();
        await Step(rig, 5, 0);
        await Step(rig, 5, 0);
        await Step(rig, 5, 0);
        Assert.Equal(new[] { "run2", "run1" }, rig.Verbs.Ended);
    }

    [Fact]
    public async Task The_process_list_is_not_read_when_only_reading_scenes_are_on()
    {
        var rig = await Armed();
        await Step(rig, 0, 1);
        await Step(rig, 5, 1);
        Assert.Equal(0, rig.Procs.FindCalls);
    }

    [Fact]
    public async Task Stop_holds_a_reading_scene_until_the_reading_stops_holding_and_holds_again()
    {
        var rig = await Armed();
        await Step(rig, 0, 1);
        // the owner presses Stop on the page while the stream goes on
        var stop = rig.Page().Scene("Streaming").Row<ButtonRow>("row.stop.header");
        await stop.InvokeAsync(CancellationToken.None);
        Assert.Equal(1, rig.Verbs.Count("end"));
        await Step(rig, 5, 1);
        Assert.Equal(1, rig.Verbs.Count("start"));                        // not started again while it still holds
        await Step(rig, 5, 0);
        await Step(rig, 5, 1);                                            // it stopped holding and holds again: a new stream
        Assert.Equal(2, rig.Verbs.Count("start"));
    }

    // ------------------------------------------------------------------ a Rigbay that restarted

    [Fact]
    public async Task A_left_run_of_a_reading_scene_is_adopted_when_the_first_fresh_value_still_holds()
    {
        var rig = new Rig();
        rig.Seed(rig.Approved(Rig.ReadingScene()));
        string run = rig.Verbs.LeaveRun("scene-r", rig.Now - TimeSpan.FromMinutes(30), steps: "demo-target set 5");
        int delays = 0;
        rig.OnDelay = _ => { if (++delays == 3) rig.Bus.Put(Streaming, 1); };   // the publisher's first value arrives about 3 s after start
        await rig.StartAsync();
        Assert.Equal(run, rig.State("scene-r").RunId);
        Assert.Empty(rig.Verbs.Ended);
        Assert.Equal(3, delays);
        await Step(rig, 5, 1);
        Assert.Equal(0, rig.Verbs.Count("start"));                        // not started a second time
        await Step(rig, 5, 0);
        await Step(rig, 5, 0);
        await Step(rig, 5, 0);
        Assert.Equal(new[] { run }, rig.Verbs.Ended);                     // and it ends with the stream
    }

    [Fact]
    public async Task A_left_run_of_a_reading_scene_that_has_a_fresh_value_at_once_is_adopted_without_waiting()
    {
        var rig = new Rig();
        rig.Seed(rig.Approved(Rig.ReadingScene()));
        rig.Bus.Put(Streaming, 1);
        string run = rig.Verbs.LeaveRun("scene-r", rig.Now - TimeSpan.FromMinutes(30), steps: "demo-target set 5");
        await rig.StartAsync();
        Assert.Equal(run, rig.State("scene-r").RunId);
        Assert.Empty(rig.Delays);
    }

    [Fact]
    public async Task A_left_run_is_ended_when_the_first_fresh_value_does_not_hold()
    {
        var rig = new Rig();
        rig.Seed(rig.Approved(Rig.ReadingScene()));
        string run = rig.Verbs.LeaveRun("scene-r", rig.Now - TimeSpan.FromMinutes(30), steps: "demo-target set 5");
        rig.OnDelay = _ => rig.Bus.Put(Streaming, 0);
        await rig.StartAsync();
        Assert.Equal(new[] { run }, rig.Verbs.Ended);
        Assert.Null(rig.State("scene-r").RunId);
        Assert.Equal(0, rig.Verbs.OpenCount);
    }

    [Fact]
    public async Task A_left_run_is_ended_when_no_fresh_value_comes_within_30_seconds()
    {
        var rig = new Rig();
        rig.Seed(rig.Approved(Rig.ReadingScene()));
        string run = rig.Verbs.LeaveRun("scene-r", rig.Now - TimeSpan.FromMinutes(30), steps: "demo-target set 5");
        var start = rig.Now;
        await rig.StartAsync();
        Assert.Equal(new[] { run }, rig.Verbs.Ended);
        Assert.InRange((rig.Now - start).TotalSeconds, 30, 32);          // it waited the 30 s
    }

    [Fact]
    public async Task A_left_run_with_an_old_value_in_the_bus_waits_for_a_fresh_one_instead_of_believing_it()
    {
        var rig = new Rig();
        rig.Seed(rig.Approved(Rig.ReadingScene()));
        rig.Bus.PutAt(Streaming, 1, rig.Now - TimeSpan.FromMinutes(10));   // an old "streaming = 1" would keep the run if believed
        string run = rig.Verbs.LeaveRun("scene-r", rig.Now - TimeSpan.FromMinutes(30), steps: "demo-target set 5");
        await rig.StartAsync();
        Assert.Equal(new[] { run }, rig.Verbs.Ended);
    }

    [Fact]
    public async Task The_request_for_an_adoption_is_dropped_afterwards_when_the_scene_is_not_on()
    {
        var rig = new Rig();
        rig.Seed(rig.Approved(Rig.ReadingScene(enabled: false)));
        rig.Verbs.LeaveRun("scene-r", rig.Now - TimeSpan.FromMinutes(30), steps: "demo-target set 5");
        rig.OnDelay = _ => rig.Bus.Put(Streaming, 0);
        await rig.StartAsync();
        Assert.Single(rig.Verbs.Ended);
        Assert.Empty(rig.Bus.Asked);
    }

    // ------------------------------------------------------------------ the page and the verbs

    [Fact]
    public async Task The_list_shows_while_the_reading_compares_and_the_status_verb_shows_the_trigger_and_the_reading()
    {
        var rig = await Armed(Rig.ReadingScene(), Rig.Scene());
        rig.Bus.Describe("sunshine", Streaming, "Game streaming");
        var list = (await rig.Host.CommandRegistry.Run("list")).Output.Split(Environment.NewLine);
        Assert.Contains("while Game streaming at or above 1", list[0]);
        Assert.Contains("programs: game.exe", list[1]);
        await Step(rig, 0, 1);
        var status = (await rig.Host.CommandRegistry.Run("status")).Output.Split(Environment.NewLine);
        Assert.Equal("Streaming · while Game streaming at or above 1 · 1 (read 0 s ago)", status[1]);
        Assert.Equal("Gaming · programs: game.exe", status[2]);
        Assert.Matches(@"^Running: Streaming since \d\d:\d\d \(sunshine\.streaming\), run run1$", status[3]);
        // and with no data
        await Step(rig, 20, null);
        status = (await rig.Host.CommandRegistry.Run("status")).Output.Split(Environment.NewLine);
        Assert.Equal("Streaming · while Game streaming at or above 1 · no data from sunshine.streaming", status[1]);
    }

    [Fact]
    public async Task The_list_line_of_a_scene_uses_the_label_of_the_catalogue()
    {
        var rig = await Armed();
        rig.Bus.Describe("sunshine", Streaming, "Game streaming");
        await Step(rig, 0, 0);
        Assert.Equal("Waiting while Game streaming at or above 1", Line(rig));
    }

    [Fact]
    public async Task The_page_offers_the_trigger_and_shows_the_reading_rows_only_for_a_reading_scene()
    {
        var rig = await Armed(Rig.ReadingScene());
        rig.Bus.Describe("sunshine", Streaming, "Game streaming");
        rig.Bus.Describe("gpu", "gpu.usage", "GPU usage");
        var scene = rig.Page().Scene("Streaming");
        var trigger = scene.Row<ChoiceRow>("row.trigger.header");
        Assert.Equal(new[] { TriggerKind.Programs, TriggerKind.Reading }, trigger.Options.Select(o => o.Id).ToArray());
        Assert.Equal(TriggerKind.Reading, trigger.Value.Value);
        var pick = scene.Row<ChoiceRow>("row.pick-reading.header");
        Assert.Equal(new[] { "", Streaming, "gpu.usage" }, pick.Options.Select(o => o.Id).ToArray());
        Assert.Equal(Streaming, scene.Row<TextRow>("row.metric.header").Value.Value);
        Assert.Equal(Comparison.Above, scene.Row<ChoiceRow>("row.compare.header").Value.Value);
        Assert.Equal("1", scene.Row<TextRow>("row.value.header").Value.Value);
        Assert.DoesNotContain(scene.Children, r => r.HeaderKey == "row.games.header");
        // a programs scene is the other way round
        var other = await Armed(Rig.Scene());
        var programs = other.Page().Scene("Gaming");
        Assert.Contains(programs.Children, r => r.HeaderKey == "row.games.header");
        Assert.DoesNotContain(programs.Children, r => r.HeaderKey == "row.metric.header");
        Assert.Equal(TriggerKind.Programs, programs.Row<ChoiceRow>("row.trigger.header").Value.Value);
    }

    [Fact]
    public async Task The_editor_changes_the_trigger_the_reading_the_comparison_and_the_value_and_refuses_what_is_not_valid()
    {
        var rig = new Rig();
        rig.Seed(Rig.Scene("scene-r", "Streaming"));
        await rig.StartAsync();
        var view = rig.Runtime.ViewOf("scene-r");
        view.Trigger.Value = TriggerKind.Reading;
        Assert.Equal(TriggerKind.Reading, rig.Stored("scene-r").Trigger);
        view.PickMetric.Value = "gpu.usage";                              // picked from the list
        Assert.Equal("gpu.usage", rig.Stored("scene-r").Metric);
        Assert.Equal("gpu.usage", view.Metric.Value);
        Assert.Equal("gpu.usage", view.PickMetric.Value);                 // the choice stays shown
        view.Metric.Value = "  Sunshine.Streaming ";                      // typed, for one nobody publishes yet
        Assert.Equal(Streaming, rig.Stored("scene-r").Metric);
        view.Metric.Value = "not a metric!";
        Assert.Equal(Streaming, rig.Stored("scene-r").Metric);            // refused, the old one stays
        Assert.Equal("\"not a metric!\" is not a reading id (lowercase letters, digits and dots, like cpu.temp).", rig.Words(view.Attention.Value));
        view.Metric.Value = Streaming;
        Assert.False(view.AttentionOpen.Value);
        view.Compare.Value = Comparison.Below;
        Assert.Equal(Comparison.Below, rig.Stored("scene-r").Compare);
        view.Value.Value = "2.5";
        Assert.Equal(2.5, rig.Stored("scene-r").Value);
        view.Value.Value = "abc";
        Assert.Equal(2.5, rig.Stored("scene-r").Value);
        Assert.Equal("\"abc\" is not a number.", rig.Words(view.Attention.Value));
        view.Value.Value = "3";
        Assert.Equal(3, rig.Stored("scene-r").Value);
        Assert.False(view.AttentionOpen.Value);
    }

    [Fact]
    public async Task Changing_the_trigger_asks_for_a_new_page()
    {
        var rig = new Rig();
        rig.Seed(Rig.Scene("scene-r", "Streaming"));
        await rig.StartAsync();
        rig.Page();                                                       // builds the page and remembers its shape
        int before = rig.Host.PageRefreshRequests;
        rig.Runtime.ViewOf("scene-r").Trigger.Value = TriggerKind.Reading;
        Assert.True(rig.Host.PageRefreshRequests > before);
    }

    [Fact]
    public async Task A_reading_scene_that_is_not_complete_says_what_is_missing()
    {
        var rig = new Rig();
        rig.Seed(Rig.ReadingScene(metric: ""));
        await rig.StartAsync();
        rig.Runtime.ViewOf("scene-r").Enabled.Value = true;
        await rig.Module.WhenIdleAsync();
        Assert.Equal("Not complete: Choose or type a reading.", Line(rig));
    }

    [Fact]
    public async Task The_texts_exist_in_both_languages()
    {
        foreach (var language in new[] { "en", "vi" })
        {
            var rig = new Rig(language);
            rig.Seed(rig.Approved(Rig.ReadingScene()));
            await rig.StartAsync();
            await Step(rig, 0, 0);
            string waiting = Line(rig);
            await Step(rig, 5, 1);
            string running = Line(rig);
            await Step(rig, 5, 0);
            string closing = Line(rig);
            await Step(rig, 20, null);
            string now = rig.Runtime.ViewOf("scene-r").Now.Value;
            foreach (var text in new[] { waiting, running, closing, now, (await rig.Host.CommandRegistry.Run("status")).Output, (await rig.Host.CommandRegistry.Run("list")).Output })
            {
                Assert.NotEmpty(text);
                Assert.DoesNotContain("module.scenes.", text);
            }
            Assert.NotEmpty(rig.Page().Scene("Streaming").Children);
        }
    }

    // ------------------------------------------------------------------ page fixes

    [Fact]
    public async Task Last_run_says_running_now_while_a_run_is_open_and_never_never_ran()
    {
        var rig = await Armed();
        var scene = rig.Page().Scene("Streaming");
        Assert.Equal("Never ran", scene.Row<ValueRow>("row.last.header").Value.Value);
        await Step(rig, 0, 1);
        Assert.Matches(@"^Running now \(since \d\d:\d\d\)$", rig.Page().Scene("Streaming").Row<ValueRow>("row.last.header").Value.Value);
        // with an older result stored the open run still wins
        await Step(rig, 5, 0); await Step(rig, 5, 0); await Step(rig, 5, 0);
        Assert.Contains("ran for", rig.Page().Scene("Streaming").Row<ValueRow>("row.last.header").Value.Value);
        await Step(rig, 5, 1);
        Assert.StartsWith("Running now", rig.Page().Scene("Streaming").Row<ValueRow>("row.last.header").Value.Value);
        // a test run (Run now) counts too, and in Vietnamese the text exists
        var vi = new Rig("vi");
        vi.Seed(vi.Approved(Rig.ReadingScene()));
        await vi.StartAsync();
        await Step(vi, 0, 1);
        Assert.StartsWith("Đang chạy", vi.Page().Scene("Streaming").Row<ValueRow>("row.last.header").Value.Value);
    }

    [Fact]
    public async Task The_reading_picker_selects_the_item_that_matches_the_id_and_stays_on_its_prompt_for_an_unknown_one()
    {
        var rig = new Rig();
        rig.Bus.Describe("scenes-drive", "scenes-drive.streaming", "Drive: streaming");
        rig.Bus.Describe("gpu", "gpu.usage", "GPU usage");
        rig.Seed(Rig.ReadingScene(metric: "scenes-drive.streaming"));
        await rig.StartAsync();
        var pick = rig.Page().Scene("Streaming").Row<ChoiceRow>("row.pick-reading.header");
        Assert.Equal("scenes-drive.streaming", pick.Value.Value);
        Assert.Contains(pick.Options, o => o.Id == "scenes-drive.streaming");
        var view = rig.Runtime.ViewOf("scene-r");
        // free text for an id nobody publishes: the picker goes back to its prompt, the id is kept
        view.Metric.Value = "sunshine.streaming";
        Assert.Equal("", view.PickMetric.Value);
        Assert.Equal("sunshine.streaming", rig.Stored("scene-r").Metric);
        // typing a known id selects it again
        view.Metric.Value = "gpu.usage";
        Assert.Equal("gpu.usage", view.PickMetric.Value);
        // choosing from the list keeps the choice shown and sets the id
        view.PickMetric.Value = "scenes-drive.streaming";
        Assert.Equal("scenes-drive.streaming", view.PickMetric.Value);
        Assert.Equal("scenes-drive.streaming", rig.Stored("scene-r").Metric);
        Assert.Equal("scenes-drive.streaming", view.Metric.Value);
        // and a page built for a scene whose id is unknown shows the prompt
        view.Metric.Value = "other.thing";
        Assert.Equal("", rig.Page().Scene("Streaming").Row<ChoiceRow>("row.pick-reading.header").Value.Value);
    }
}
