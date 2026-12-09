using System.Text.Json.Nodes;
using Rigbay.Abstractions;
using Rigbay.Sunshine.Sun;

namespace Rigbay.Sunshine.Tests;

/// <summary>Connect and Forget: verify with one authenticated read, store only after it, never log it, and do the rest without it.</summary>
public class ConnectTests
{
    private const string User = "example-user", Password = "example-password-not-real";

    [Fact]
    public async Task A_right_password_is_checked_with_one_read_then_stored_and_the_page_is_filled()
    {
        var rig = new Rig().Start();
        var outcome = await rig.Module.ConnectAsync(User, Password, CancellationToken.None);
        Assert.Equal(ConnectOutcome.Connected, outcome);
        Assert.Equal(new Credentials(User, Password), rig.W.Store.Stored);
        Assert.Equal(1, rig.W.Store.Saves);
        Assert.Equal("verify", rig.W.Api.Calls[0]);

        await rig.Module.WhenIdleAsync();
        Assert.Contains("get-config", rig.W.Api.Calls);
        Assert.Contains("list-devices", rig.W.Api.Calls);
        Assert.Contains("list-apps", rig.W.Api.Calls);
        Assert.Equal(2, rig.Module.DeviceList().Count);
    }

    [Fact]
    public async Task A_wrong_password_stores_nothing_and_says_so()
    {
        var rig = new Rig().Start();
        var outcome = await rig.Module.ConnectAsync(User, "wrong", CancellationToken.None);
        Assert.Equal(ConnectOutcome.Unauthorized, outcome);
        Assert.Null(rig.W.Store.Stored);
        Assert.Equal(0, rig.W.Store.Saves);
        Assert.Equal(new[] { "verify" }, rig.W.Api.Calls);
    }

    [Theory]
    [InlineData("CertificateRefused", "CertificateRefused")]
    [InlineData("Unreachable", "Unreachable")]
    [InlineData("NoWebPassword", "NoWebPassword")]
    [InlineData("Failed", "Failed")]
    public async Task A_check_that_cannot_be_made_stores_nothing(string status, string expected)
    {
        var rig = new Rig().Start();
        rig.W.Api.Status = Enum.Parse<ApiStatus>(status);
        Assert.Equal(Enum.Parse<ConnectOutcome>(expected), await rig.Module.ConnectAsync(User, Password, CancellationToken.None));
        Assert.Null(rig.W.Store.Stored);
    }

    [Theory]
    [InlineData("", "x")]
    [InlineData("x", "")]
    [InlineData("  ", "x")]
    public async Task Empty_fields_send_nothing(string user, string password)
    {
        var rig = new Rig().Start();
        Assert.Equal(ConnectOutcome.EmptyFields, await rig.Module.ConnectAsync(user, password, CancellationToken.None));
        Assert.Empty(rig.W.Api.Calls);
    }

    [Fact]
    public async Task A_password_that_could_not_be_stored_is_not_connected()
    {
        var rig = new Rig().Start();
        rig.W.Store.SaveThrows = new IOException("disk");
        Assert.Equal(ConnectOutcome.CouldNotStore, await rig.Module.ConnectAsync(User, Password, CancellationToken.None));
        Assert.Null(rig.W.Store.Stored);
        Assert.True(rig.Find<ButtonRow>("row.pair.header").Enabled.Value == false);
    }

    [Fact]
    public async Task The_user_name_and_the_password_appear_nowhere_the_module_writes()
    {
        var rig = new Rig().Start();
        await rig.Module.ConnectAsync(User, Password, CancellationToken.None);
        await rig.Module.WhenIdleAsync();
        await rig.Module.ConnectAsync(User, "wrong", CancellationToken.None);
        await rig.Poll();
        var status = await rig.Host.CommandRegistry.Run("status");

        var everything = rig.Host.LogSink.All() + "\n" + status.Output + "\n" + string.Join("\n", rig.Host.ToastService.All().Select(t => rig.Host.Localisation.Resolve(t.Body)))
            + "\n" + System.Text.Json.JsonSerializer.Serialize(rig.Host.SettingsStore.Stored ?? new object());
        foreach (var secret in new[] { Password, "wrong", User })
            Assert.DoesNotContain(secret, everything);
        foreach (var row in rig.AllRows())
            if (row.Line is { } line) Assert.DoesNotContain(Password, rig.Host.Localisation.Resolve(line.Value));
    }

    [Fact]
    public async Task Forget_removes_the_file_and_everything_read_with_it_and_sends_nothing_to_Sunshine()
    {
        var rig = new Rig().WithCredentials().Start();
        await rig.Module.RefreshAllAsync(false);
        Assert.NotEmpty(rig.Module.DeviceList());
        rig.W.Api.Calls.Clear();

        Assert.True(rig.Module.Forget());
        Assert.Equal(1, rig.W.Store.Forgets);
        Assert.Null(rig.W.Store.Stored);
        Assert.Empty(rig.Module.DeviceList());
        Assert.Empty(rig.Module.AppList());
        Assert.Empty(rig.W.Api.Calls);   // forgetting changes nothing in Sunshine
        Assert.Empty(rig.W.Services.Calls);
        Assert.False(rig.Find<ButtonRow>("row.forget.header").Enabled.Value);
    }

    [Fact]
    public async Task Without_a_password_the_service_switch_and_the_status_still_work_and_the_other_parts_say_connect_first()
    {
        var rig = new Rig().Start();
        await rig.Poll();
        rig.Host.PageVisibleValue.Value = true;
        await rig.Module.WhenIdleAsync();
        await rig.Poll();
        Assert.DoesNotContain(rig.W.Api.Calls, c => c is not "check-web");   // not one authenticated call

        foreach (var key in new[] { "row.pair.header", "row.unpair-all.header", "row.restart.header", "row.close-app.header" })
            Assert.False(rig.Find<ButtonRow>(key).Enabled.Value, key);
        Assert.False(rig.Find<TextRow>("row.pair-pin.header").Enabled.Value);
        var infos = rig.AllRows().OfType<InfoRow>().Where(r => r.HeaderKey == "info.connect-first.header").ToList();
        Assert.Equal(3, infos.Count);
        Assert.All(infos, i => Assert.True(i.IsOpen.Value));
        Assert.True(rig.Find<ToggleRow>("row.on.header").Enabled.Value);

        Assert.Equal(SaveStatus.NoAccess, (await rig.Module.SaveSettingsAsync(CancellationToken.None)).Status);
        Assert.Equal(SaveStatus.NoAccess, (await rig.Module.RestartSunshineAsync(CancellationToken.None)).Status);
        Assert.Equal(SaveStatus.NoAccess, (await rig.Module.CloseAppAsync(CancellationToken.None)).Status);
        Assert.Equal(PairStatus.NeedsAccess, (await rig.Module.PairAsync("x", "1234", CancellationToken.None)).Status);
        Assert.Equal(AppStatus.NoAccess, (await rig.Module.SaveAppAsync(rig.Module.NewApp, CancellationToken.None)).Status);
        Assert.DoesNotContain(rig.W.Api.Calls, c => c is not "check-web");
        Assert.Equal(0, rig.Host.ApprovalService.Count);
    }

    [Fact]
    public async Task With_a_stored_password_the_other_parts_are_enabled_and_the_notice_is_closed()
    {
        var rig = new Rig().WithCredentials().Start();
        Assert.True(rig.Find<ButtonRow>("row.pair.header").Enabled.Value);
        Assert.All(rig.AllRows().OfType<InfoRow>(), i => Assert.False(i.IsOpen.Value));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Opening_the_page_reads_everything_once_and_not_again_within_ten_seconds()
    {
        var rig = new Rig().WithCredentials().Start();
        rig.Host.PageVisibleValue.Value = true;
        await rig.Module.WhenIdleAsync();
        Assert.Equal(1, rig.W.Api.Count("get-config"));
        rig.Host.PageVisibleValue.Value = false;
        rig.Host.PageVisibleValue.Value = true;
        await rig.Module.WhenIdleAsync();
        Assert.Equal(1, rig.W.Api.Count("get-config"));
    }

    [Fact]
    public async Task A_refused_stored_password_is_shown_on_the_access_line()
    {
        var rig = new Rig().WithCredentials().Start();
        rig.W.Api.Status = ApiStatus.Unauthorized;
        await rig.Module.RefreshAllAsync(false);
        var shown = rig.Find<ValueRow>("row.access.header").Value.Value;   // the host draws no Line on a custom row, so the state is a row of its own
        Assert.Contains("refused", shown);
    }

    [Fact]
    public async Task The_connection_row_says_not_connected_then_connected_with_the_version_and_follows_the_language()
    {
        var rig = new Rig().Start();
        var row = rig.Find<ValueRow>("row.access.header");
        Assert.Equal("Not connected", row.Value.Value);
        await rig.Module.ConnectAsync(User, Password, CancellationToken.None);
        await rig.Module.WhenIdleAsync();
        Assert.Equal("Connected (Sunshine 2026.914.0)", row.Value.Value);
        rig.Host.Loc.Switch("vi");
        Assert.StartsWith("Đã kết nối", row.Value.Value);
    }

    [Fact]
    public async Task The_connect_control_is_null_without_a_UI_and_for_any_other_id()
    {
        var rig = new Rig().Start();
        Assert.Null(rig.Module.CreateCustomControl(rig.Host, "connect"));   // no WinUI in a test process: the host shows its own error row
        Assert.Null(rig.Module.CreateCustomControl(rig.Host, "other"));
        await Task.CompletedTask;
    }
}

public class DeviceTests
{
    private static async Task<Rig> Connected()
    {
        var rig = new Rig().WithCredentials().Start();
        await rig.Module.RefreshAllAsync(false);
        return rig;
    }

    [Fact]
    public async Task Paired_devices_are_listed_with_a_switch_and_a_question_before_unpairing()
    {
        var rig = await Connected();
        var expanders = rig.AllRows().OfType<ExpanderRow>().Where(e => e.HeaderRow is ToggleRow).ToList();
        Assert.Equal(2, expanders.Count);
        var toggle = (ToggleRow)expanders[0].HeaderRow!;
        Assert.Equal(EffectKind.SystemSetting, toggle.HardwareEffect!.Kind);
        var unpair = expanders[0].Children.OfType<ButtonRow>().Single(b => b.HeaderKey == "row.unpair.header");
        Assert.Equal("confirm.unpair", unpair.ConfirmKey);
        var all = rig.Find<ButtonRow>("row.unpair-all.header");
        Assert.Equal("confirm.unpair-all", all.ConfirmKey);
    }

    [Fact]
    public async Task Switching_a_device_off_posts_the_change_and_a_failure_puts_the_switch_back()
    {
        var rig = await Connected();
        var phone = rig.Module.DeviceList().Single(d => d.Name == "example-phone");
        phone.Enabled.Value = false;
        await rig.Module.WhenIdleAsync();
        Assert.Contains("enable uuid-phone False", rig.W.Api.Calls);
        Assert.False(phone.Enabled.Value);
        Assert.Equal("device.disabled", phone.Line.Value.Key);

        rig.W.Api.Status = ApiStatus.Failed;
        phone.Enabled.Value = true;
        await rig.Module.WhenIdleAsync();
        Assert.False(phone.Enabled.Value);
        Assert.Equal("err.failed", phone.Line.Value.Key);
    }

    [Fact]
    public async Task The_module_does_not_ask_again_for_what_the_page_row_already_asked()
    {
        var rig = await Connected();
        var tv = rig.Module.DeviceList().Single(d => d.Name == "example-tv");
        tv.Enabled.Value = false;
        await rig.Module.WhenIdleAsync();
        Assert.Equal(0, rig.Host.ApprovalService.Count);
    }

    [Fact]
    public async Task Unpairing_one_device_removes_only_that_one()
    {
        var rig = await Connected();
        var result = await rig.Module.UnpairAsync("uuid-tv", CancellationToken.None);
        Assert.True(result.Ok);
        Assert.Contains("unpair uuid-tv", rig.W.Api.Calls);
        Assert.DoesNotContain("unpair-all", rig.W.Api.Calls);
        Assert.Equal(new[] { "example-phone" }, rig.Module.DeviceList().Select(d => d.Name));
        Assert.Equal(1, rig.Host.MetricsBus.Value("sunshine.paired"));
    }

    [Fact]
    public async Task Unpair_all_removes_every_device()
    {
        var rig = await Connected();
        Assert.True((await rig.Module.UnpairAllAsync(CancellationToken.None)).Ok);
        Assert.Empty(rig.Module.DeviceList());
        Assert.Equal(0, rig.Host.MetricsBus.Value("sunshine.paired"));
    }

    [Fact]
    public async Task A_failed_unpair_changes_the_list_in_no_way()
    {
        var rig = await Connected();
        rig.W.Api.Status = ApiStatus.Unauthorized;
        var result = await rig.Module.UnpairAsync("uuid-tv", CancellationToken.None);
        Assert.False(result.Ok);
        Assert.Equal(2, rig.Module.DeviceList().Count);
    }
}

public class PairingTests
{
    private static async Task<Rig> Connected()
    {
        var rig = new Rig().WithCredentials().Start();
        await rig.Module.RefreshAllAsync(false);
        rig.W.Api.Calls.Clear();
        return rig;
    }

    [Fact]
    public async Task There_is_no_verb_and_no_tray_item_that_pairs()
    {
        var rig = await Connected();
        Assert.DoesNotContain(rig.Host.CommandRegistry.Verbs.Keys, v => v.Contains("pair", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(rig.Host.TrayService.Items, i => i.Id.Contains("pair", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("")]
    [InlineData("12")]
    [InlineData("12345")]
    [InlineData("12a4")]
    public async Task A_pin_that_is_not_four_digits_is_refused_before_anything_is_sent(string pin)
    {
        var rig = await Connected();
        Assert.Equal(PairStatus.BadPin, (await rig.Module.PairAsync("x", pin, CancellationToken.None)).Status);
        Assert.Empty(rig.W.Api.Calls);
    }

    [Fact]
    public async Task Nobody_waiting_to_pair_is_said_and_nothing_is_posted()
    {
        var rig = await Connected();
        Assert.Equal(PairStatus.NothingWaiting, (await rig.Module.PairAsync("x", "1234", CancellationToken.None)).Status);
        Assert.Equal(new[] { "pending" }, rig.W.Api.Calls);
    }

    [Fact]
    public async Task The_one_waiting_device_is_paired_with_the_pin_and_the_name_the_owner_typed()
    {
        var rig = await Connected();
        rig.W.Api.Pending.Add(new PendingPairing("pairing-1", "example-phone-moonlight", "192.0.2.9"));
        var result = await rig.Module.PairAsync("Living room", "1234", CancellationToken.None);
        Assert.Equal(PairStatus.Paired, result.Status);
        Assert.Equal(("pairing-1", "1234", "Living room"), rig.W.Api.Paired);
        Assert.Contains(rig.Module.DeviceList(), d => d.Name == "Living room");
        Assert.Equal("", rig.Module.PairPin.Value);   // the pin is not kept
        Assert.Equal(0, rig.Host.ApprovalService.Count);   // typing the PIN is the owner's own act
    }

    [Fact]
    public async Task With_no_name_typed_the_name_moonlight_sent_is_used()
    {
        var rig = await Connected();
        rig.W.Api.Pending.Add(new PendingPairing("p", "moonlight-name", "192.0.2.9"));
        var result = await rig.Module.PairAsync("", "0000", CancellationToken.None);
        Assert.Equal("moonlight-name", rig.W.Api.Paired!.Value.Name);
        Assert.Equal("moonlight-name", result.Info);
    }

    [Fact]
    public async Task Several_waiting_need_the_name_of_the_one_meant()
    {
        var rig = await Connected();
        rig.W.Api.Pending.Add(new PendingPairing("p1", "example-phone", "192.0.2.9"));
        rig.W.Api.Pending.Add(new PendingPairing("p2", "example-tablet", "192.0.2.10"));
        var unclear = await rig.Module.PairAsync("", "1234", CancellationToken.None);
        Assert.Equal(PairStatus.SeveralWaiting, unclear.Status);
        Assert.Contains("example-phone", unclear.Info);
        Assert.Null(rig.W.Api.Paired);

        var clear = await rig.Module.PairAsync("example-tablet", "1234", CancellationToken.None);
        Assert.Equal(PairStatus.Paired, clear.Status);
        Assert.Equal("p2", rig.W.Api.Paired!.Value.Id);
    }

    [Fact]
    public async Task A_pin_that_sunshine_does_not_accept_is_said_plainly()
    {
        var rig = await Connected();
        rig.W.Api.Pending.Add(new PendingPairing("p", "x", "192.0.2.9"));
        rig.W.Api.PairAccepted = false;
        Assert.Equal(PairStatus.NotAccepted, (await rig.Module.PairAsync("", "9999", CancellationToken.None)).Status);
    }

    [Fact]
    public async Task A_name_that_is_too_long_is_refused()
    {
        var rig = await Connected();
        Assert.Equal(PairStatus.BadName, (await rig.Module.PairAsync(new string('x', 129), "1234", CancellationToken.None)).Status);
    }
}

public class SettingsSaveTests
{
    private static async Task<Rig> Connected(Action<Rig>? before = null)
    {
        var rig = new Rig().WithCredentials();
        before?.Invoke(rig);
        rig.Start();
        await rig.Module.RefreshAllAsync(false);
        rig.W.Api.Calls.Clear();
        return rig;
    }

    private static SettingUi Ui(Rig rig, string key) => rig.Module.SettingUis().Single(u => u.Def.Key == key);

    [Fact]
    public async Task The_drafts_show_what_the_file_holds_and_a_missing_key_shows_its_default()
    {
        var rig = await Connected();
        Assert.Equal("auto", Ui(rig, "encoder").Choice!.Value);
        Assert.Equal("EXAMPLE-PC", Ui(rig, "sunshine_name").Text!.Value);
        Assert.False(Ui(rig, "upnp").Toggle!.Value);
        Assert.Equal("0", Ui(rig, "av1_mode").Choice!.Value);   // not in the file: its default
        Assert.False(rig.Module.HasPending.Value);
    }

    [Fact]
    public async Task A_draft_is_not_written_until_save_and_the_pending_line_counts_the_changes()
    {
        var rig = await Connected();
        Ui(rig, "encoder").Choice!.Value = "nvenc";
        Ui(rig, "upnp").Toggle!.Value = true;
        Assert.True(rig.Module.HasPending.Value);
        Assert.Equal("settings.pending", rig.Module.PendingLine.Value.Key);
        Assert.Equal(2, rig.Module.PendingLine.Value.Args![0]);
        Assert.Empty(rig.W.Api.Calls);

        rig.Module.DiscardSettings();
        Assert.False(rig.Module.HasPending.Value);
        Assert.Equal("auto", Ui(rig, "encoder").Choice!.Value);
    }

    [Fact]
    public async Task Save_asks_with_each_exact_change_and_says_the_restart_ends_a_stream_and_posts_nothing_on_a_no()
    {
        var rig = await Connected();
        rig.Host.ApprovalService.Answer = false;
        Ui(rig, "encoder").Choice!.Value = "nvenc";
        Ui(rig, "upnp").Toggle!.Value = true;
        var result = await rig.Module.SaveSettingsAsync(CancellationToken.None);
        Assert.Equal(SaveStatus.Declined, result.Status);

        var (effect, detail) = Assert.Single(rig.Host.ApprovalService.Asked);
        Assert.Equal("effect.save-settings", effect.DescriptionKey);
        Assert.Equal(EffectKind.SystemSetting, effect.Kind);
        var text = rig.Host.Localisation.Resolve(detail!.Value);
        Assert.Contains("encoder: auto -> nvenc", text);
        Assert.Contains("upnp: off -> on", text);
        Assert.Contains("restart", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("save-config", rig.W.Api.Calls);
        Assert.DoesNotContain("restart", rig.W.Api.Calls);
        Assert.Equal("EXAMPLE-PC", rig.W.Api.Config["sunshine_name"]);
    }

    [Fact]
    public async Task The_question_during_a_stream_says_the_stream_ends()
    {
        var rig = await Connected();
        rig.W.Tail.Add(FakeLogTail.Connected(1));
        await rig.Poll();
        rig.Host.ApprovalService.Answer = false;
        Ui(rig, "encoder").Choice!.Value = "nvenc";
        await rig.Module.SaveSettingsAsync(CancellationToken.None);
        var detail = rig.Host.ApprovalService.Asked[0].Detail!.Value;
        Assert.Contains("streaming right now", rig.Host.Localisation.Resolve(detail));
    }

    [Fact]
    public async Task Save_after_a_yes_reads_the_config_again_posts_the_whole_map_with_only_the_changed_keys_and_restarts_after_it()
    {
        var rig = await Connected();
        rig.Host.ApprovalService.Answer = true;
        rig.W.Api.Config["a_key_changed_on_the_web_page_meanwhile"] = "new";
        Ui(rig, "encoder").Choice!.Value = "nvenc";
        var result = await rig.Module.SaveSettingsAsync(CancellationToken.None);
        Assert.Equal(SaveStatus.Saved, result.Status);
        Assert.Equal(1, result.Changed);

        Assert.Equal("get-config", rig.W.Api.Calls[0]);   // a fresh read first
        int save = rig.W.Api.Calls.IndexOf("save-config");
        int restart = rig.W.Api.Calls.IndexOf("restart");
        Assert.True(save > 0 && restart > save, string.Join(",", rig.W.Api.Calls));

        var posted = rig.W.Api.PostedConfig!;
        Assert.Equal("nvenc", posted["encoder"]);
        Assert.Equal("keep me", posted["some_future_key"]);
        Assert.Equal("new", posted["a_key_changed_on_the_web_page_meanwhile"]);
        Assert.Equal("EXAMPLE-PC", posted["sunshine_name"]);
        Assert.Equal("disabled", posted["upnp"]);
        Assert.Equal(8, posted.Count);   // the 7 keys of the fake and the one added meanwhile; nothing added, nothing lost
    }

    [Fact]
    public async Task A_save_with_no_change_asks_nothing_and_posts_nothing()
    {
        var rig = await Connected();
        var result = await rig.Module.SaveSettingsAsync(CancellationToken.None);
        Assert.Equal(SaveStatus.NothingToSave, result.Status);
        Assert.Equal(0, rig.Host.ApprovalService.Count);
        Assert.DoesNotContain("save-config", rig.W.Api.Calls);
    }

    [Fact]
    public async Task A_choice_the_page_does_not_offer_is_written_back_unchanged()
    {
        var rig = await Connected(r => r.W.Api.Config["encoder"] = "vaapi");
        Assert.Equal("", Ui(rig, "encoder").Choice!.Value);   // the file has something this page does not offer
        rig.Host.ApprovalService.Answer = true;
        Ui(rig, "upnp").Toggle!.Value = true;
        await rig.Module.SaveSettingsAsync(CancellationToken.None);
        Assert.Equal("vaapi", rig.W.Api.PostedConfig!["encoder"]);
        Assert.Equal("enabled", rig.W.Api.PostedConfig["upnp"]);
    }

    [Fact]
    public async Task A_number_is_kept_inside_its_range_and_text_is_trimmed()
    {
        var rig = await Connected();
        rig.Host.ApprovalService.Answer = true;
        Ui(rig, "dd_config_revert_delay").Number!.Value = 999_999;
        Ui(rig, "output_name").Text!.Value = "  \\\\.\\DISPLAY2  ";
        await rig.Module.SaveSettingsAsync(CancellationToken.None);
        Assert.Equal("60000", rig.W.Api.PostedConfig!["dd_config_revert_delay"]);
        Assert.Equal("\\\\.\\DISPLAY2", rig.W.Api.PostedConfig["output_name"]);
    }

    private const string RevertOnDisconnect = "dd_config_revert_on_disconnect";

    [Fact]
    public async Task The_revert_on_disconnect_switch_sits_under_Display_right_after_the_revert_delay_and_is_off_when_the_file_has_no_value()
    {
        var rig = await Connected();
        Assert.False(rig.W.Api.Config.ContainsKey(RevertOnDisconnect));
        var display = rig.AllRows().OfType<ExpanderRow>().Single(e => e.HeaderKey == "category.display");
        var keys = display.Children.Select(r => r.HeaderKey).ToList();
        int delay = keys.IndexOf("set.dd_config_revert_delay.header");
        Assert.True(delay >= 0, string.Join(",", keys));
        var row = Assert.IsType<ToggleRow>(display.Children[delay + 1]);
        Assert.Equal("set.dd_config_revert_on_disconnect.header", row.HeaderKey);
        Assert.Equal("set.dd_config_revert_on_disconnect.help", row.HelpKey);
        Assert.True(row.Enabled.Value);
        Assert.False(row.Value.Value);   // Sunshine's default is off
        Assert.False(rig.Module.HasPending.Value);
    }

    [Fact]
    public async Task Turning_revert_on_disconnect_on_asks_then_posts_enabled_in_the_whole_map_with_every_other_key_unchanged()
    {
        var rig = await Connected();
        rig.Host.ApprovalService.Answer = true;
        var before = new Dictionary<string, string>(rig.W.Api.Config);
        Ui(rig, RevertOnDisconnect).Toggle!.Value = true;
        Assert.Equal(1, rig.Module.PendingLine.Value.Args![0]);

        var result = await rig.Module.SaveSettingsAsync(CancellationToken.None);
        Assert.Equal(SaveStatus.Saved, result.Status);
        Assert.Equal(1, result.Changed);
        var (effect, detail) = Assert.Single(rig.Host.ApprovalService.Asked);
        Assert.Equal("effect.save-settings", effect.DescriptionKey);
        Assert.Contains(RevertOnDisconnect + ": off -> on", rig.Host.Localisation.Resolve(detail!.Value));

        var posted = rig.W.Api.PostedConfig!;
        Assert.Equal("enabled", posted[RevertOnDisconnect]);
        Assert.Equal(before.Count + 1, posted.Count);   // the one key added, nothing lost
        foreach (var (key, value) in before) Assert.Equal(value, posted[key]);
        Assert.True(rig.W.Api.Calls.IndexOf("restart") > rig.W.Api.Calls.IndexOf("save-config"), string.Join(",", rig.W.Api.Calls));
    }

    [Theory]
    [InlineData("enabled")]
    [InlineData("true")]
    public async Task Turning_revert_on_disconnect_off_posts_disabled_and_every_other_key_unchanged(string onInFile)
    {
        var rig = await Connected(r => r.W.Api.Config[RevertOnDisconnect] = onInFile);
        Assert.True(Ui(rig, RevertOnDisconnect).Toggle!.Value);
        rig.Host.ApprovalService.Answer = true;
        var before = new Dictionary<string, string>(rig.W.Api.Config);
        Ui(rig, RevertOnDisconnect).Toggle!.Value = false;

        var result = await rig.Module.SaveSettingsAsync(CancellationToken.None);
        Assert.Equal(SaveStatus.Saved, result.Status);
        var posted = rig.W.Api.PostedConfig!;
        Assert.Equal("disabled", posted[RevertOnDisconnect]);
        Assert.Equal(before.Count, posted.Count);
        foreach (var (key, value) in before.Where(kv => kv.Key != RevertOnDisconnect)) Assert.Equal(value, posted[key]);
    }

    [Fact]
    public async Task A_save_that_sunshine_refuses_is_reported_and_restarts_nothing()
    {
        var rig = await Connected();
        rig.Host.ApprovalService.Answer = true;
        Ui(rig, "encoder").Choice!.Value = "nvenc";
        rig.W.Api.BeforeCall = () => { rig.W.Api.Status = ApiStatus.Rejected; return Task.CompletedTask; };
        var result = await rig.Module.SaveSettingsAsync(CancellationToken.None);
        Assert.Equal(SaveStatus.Failed, result.Status);
        Assert.NotNull(result.Problem);
        Assert.DoesNotContain("restart", rig.W.Api.Calls);
    }

    [Fact]
    public async Task Restart_and_close_app_ask_first_and_do_nothing_on_a_no()
    {
        var rig = await Connected();
        rig.Host.ApprovalService.Answer = false;
        Assert.Equal(SaveStatus.Declined, (await rig.Module.RestartSunshineAsync(CancellationToken.None)).Status);
        Assert.Equal(SaveStatus.Declined, (await rig.Module.CloseAppAsync(CancellationToken.None)).Status);
        Assert.Equal(new[] { "effect.restart", "effect.close-app" }, rig.Host.ApprovalService.Asked.Select(a => a.Effect.DescriptionKey));
        Assert.Empty(rig.W.Api.Calls);

        rig.Host.ApprovalService.Answer = true;
        Assert.Equal(SaveStatus.Saved, (await rig.Module.RestartSunshineAsync(CancellationToken.None)).Status);
        Assert.Equal(SaveStatus.Saved, (await rig.Module.CloseAppAsync(CancellationToken.None)).Status);
        Assert.Contains("restart", rig.W.Api.Calls);
        Assert.Contains("close-app", rig.W.Api.Calls);
    }

    [Fact]
    public async Task The_force_close_button_says_the_app_was_closed_not_that_Sunshine_restarted()
    {
        var rig = await Connected();
        rig.Host.ApprovalService.Answer = true;
        var result = await rig.Find<ButtonRow>("row.close-app.header").InvokeAsync(CancellationToken.None);
        Assert.True(result.Succeeded);
        Assert.Equal("close-app.done", result.Message!.Value.Key);
        var text = rig.Host.Localisation.Resolve(result.Message.Value);
        Assert.Contains("The running app was closed", text);
        Assert.DoesNotContain("restarted", text);
        Assert.NotEqual(rig.Host.Localisation.Resolve(LocalisedText.Of("restart.done")), text);
        Assert.Contains("close-app", rig.W.Api.Calls);
        Assert.DoesNotContain("restart", rig.W.Api.Calls);
    }

    [Fact]
    public async Task Restart_and_save_keep_their_own_success_texts()
    {
        var rig = await Connected();
        rig.Host.ApprovalService.Answer = true;
        var restart = await rig.Find<ButtonRow>("row.restart.header").InvokeAsync(CancellationToken.None);
        Assert.Equal("restart.done", restart.Message!.Value.Key);

        Ui(rig, "upnp").Toggle!.Value = true;
        var save = await rig.Find<ButtonRow>("row.save-settings.header").InvokeAsync(CancellationToken.None);
        Assert.Equal("save.done", save.Message!.Value.Key);
        Assert.Equal("Saved 1 change(s). Sunshine restarted.", rig.Host.Localisation.Resolve(save.Message.Value));
    }

    [Fact]
    public async Task The_restart_question_says_a_running_stream_ends()
    {
        var rig = await Connected();
        rig.W.Tail.Add(FakeLogTail.Connected(1));
        await rig.Poll();
        rig.Host.ApprovalService.Answer = false;
        await rig.Module.RestartSunshineAsync(CancellationToken.None);
        Assert.Equal("detail.restart-only-streaming", rig.Host.ApprovalService.Asked[0].Detail!.Value.Key);
    }

    [Fact]
    public async Task Every_page_row_that_changes_something_in_Sunshine_asks()
    {
        var rig = await Connected();
        // The rows with their own question: the host asks (HardwareEffect / ConfirmKey). The buttons whose module code asks itself are listed here by name.
        var askedByModule = new[] { "row.save-settings.header", "row.restart.header", "row.close-app.header", "row.app-save.header", "row.app-delete.header" };
        foreach (var row in rig.AllRows())
        {
            switch (row)
            {
                case ToggleRow t when t.HeaderKey is "row.on.header" or "row.start.header":
                    Assert.NotNull(t.HardwareEffect);
                    break;
                case ButtonRow b when b.HeaderKey is "row.unpair.header" or "row.unpair-all.header":
                    Assert.NotNull(b.ConfirmKey);
                    break;
            }
        }
        Assert.All(askedByModule, key => Assert.Contains(rig.AllRows(), r => r.HeaderKey == key));
    }
}

public class AppTests
{
    private static async Task<Rig> Connected()
    {
        var rig = new Rig().WithCredentials().Start();
        await rig.Module.RefreshAllAsync(false);
        rig.W.Api.Calls.Clear();
        return rig;
    }

    [Fact]
    public async Task Apps_are_listed_with_a_row_for_adding_one()
    {
        var rig = await Connected();
        var app = Assert.Single(rig.Module.AppList());
        Assert.Equal("Desktop", app.Name.Value);
        var expanders = rig.Page().Groups.Single(g => g.HeaderKey == "group.apps").Rows.OfType<ExpanderRow>().ToList();
        Assert.Equal(2, expanders.Count);
        Assert.Equal("row.app-new.header", expanders[1].HeaderKey);
    }

    [Fact]
    public async Task Saving_an_app_asks_with_the_commands_in_plain_text_and_keeps_unknown_keys()
    {
        var rig = await Connected();
        var app = rig.Module.AppList()[0];
        app.Cmd.Value = "notepad.exe C:\\notes.txt";
        app.PrepDo.Value = "cmd /c echo before";

        rig.Host.ApprovalService.Answer = false;
        Assert.Equal(AppStatus.Declined, (await rig.Module.SaveAppAsync(app, CancellationToken.None)).Status);
        var (effect, detail) = Assert.Single(rig.Host.ApprovalService.Asked);
        Assert.Equal("effect.save-app", effect.DescriptionKey);
        var text = rig.Host.Localisation.Resolve(detail!.Value);
        Assert.Contains("notepad.exe C:\\notes.txt", text);
        Assert.Contains("cmd /c echo before", text);
        Assert.DoesNotContain(rig.W.Api.Calls, c => c.StartsWith("save-app", StringComparison.Ordinal));

        rig.Host.ApprovalService.Answer = true;
        Assert.Equal(AppStatus.Saved, (await rig.Module.SaveAppAsync(app, CancellationToken.None)).Status);
        Assert.Contains("save-app 0", rig.W.Api.Calls);
        var saved = rig.W.Api.Apps[0].Json;
        Assert.Equal("notepad.exe C:\\notes.txt", saved["cmd"]!.GetValue<string>());
        Assert.Equal(1, saved["future-key"]!.GetValue<int>());   // a key this module does not know is kept
        Assert.Equal("desktop.png", saved["image-path"]!.GetValue<string>());
    }

    [Fact]
    public async Task An_app_run_as_administrator_says_so_in_the_question()
    {
        var rig = await Connected();
        var app = rig.Module.AppList()[0];
        app.Elevated.Value = true;
        rig.Host.ApprovalService.Answer = false;
        await rig.Module.SaveAppAsync(app, CancellationToken.None);
        var text = rig.Host.Localisation.Resolve(rig.Host.ApprovalService.Asked[0].Detail!.Value);
        Assert.Contains("administrator", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task An_app_with_no_change_asks_nothing()
    {
        var rig = await Connected();
        Assert.Equal(AppStatus.NothingToSave, (await rig.Module.SaveAppAsync(rig.Module.AppList()[0], CancellationToken.None)).Status);
        Assert.Equal(0, rig.Host.ApprovalService.Count);
    }

    [Fact]
    public async Task A_list_that_changed_on_the_web_page_is_not_edited_by_position()
    {
        var rig = await Connected();
        var app = rig.Module.AppList()[0];
        app.Cmd.Value = "x.exe";
        rig.W.Api.Apps = new List<AppEntry> { new(0, new JsonObject { ["name"] = "Another app" }) };   // the list was changed meanwhile
        rig.Host.ApprovalService.Answer = true;
        Assert.Equal(AppStatus.Changed, (await rig.Module.SaveAppAsync(app, CancellationToken.None)).Status);
        Assert.Equal(0, rig.Host.ApprovalService.Count);
        Assert.DoesNotContain(rig.W.Api.Calls, c => c.StartsWith("save-app", StringComparison.Ordinal));
        Assert.Equal(AppStatus.Changed, (await rig.Module.DeleteAppAsync(app, CancellationToken.None)).Status);
        Assert.DoesNotContain(rig.W.Api.Calls, c => c.StartsWith("delete-app", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_new_app_needs_a_name_then_asks_and_is_added()
    {
        var rig = await Connected();
        var fresh = rig.Module.NewApp;
        Assert.Equal(AppStatus.InvalidName, (await rig.Module.SaveAppAsync(fresh, CancellationToken.None)).Status);

        fresh.Name.Value = "Example game";
        fresh.Cmd.Value = "game.exe";
        rig.Host.ApprovalService.Answer = true;
        Assert.Equal(AppStatus.Saved, (await rig.Module.SaveAppAsync(fresh, CancellationToken.None)).Status);
        Assert.Contains("save-app -1", rig.W.Api.Calls);
        Assert.Equal(2, rig.W.Api.Apps.Count);
        Assert.Equal(2, rig.Module.AppList().Count);
        Assert.Equal("", rig.Module.NewApp.Name.Value);   // the form for the next one is empty
    }

    [Fact]
    public async Task Deleting_an_app_asks_with_its_command_and_deletes_by_its_position()
    {
        var rig = await Connected();
        var app = rig.Module.AppList()[0];
        rig.Host.ApprovalService.Answer = false;
        Assert.Equal(AppStatus.Declined, (await rig.Module.DeleteAppAsync(app, CancellationToken.None)).Status);
        Assert.Equal("effect.delete-app", rig.Host.ApprovalService.Asked[0].Effect.DescriptionKey);
        Assert.Contains("Desktop", rig.Host.Localisation.Resolve(rig.Host.ApprovalService.Asked[0].Detail!.Value));
        Assert.DoesNotContain(rig.W.Api.Calls, c => c.StartsWith("delete-app", StringComparison.Ordinal));

        rig.Host.ApprovalService.Answer = true;
        Assert.Equal(AppStatus.Saved, (await rig.Module.DeleteAppAsync(app, CancellationToken.None)).Status);
        Assert.Contains("delete-app 0", rig.W.Api.Calls);
        Assert.Empty(rig.Module.AppList());
    }

    [Fact]
    public void An_app_keeps_its_further_prepare_and_detached_entries_as_they_were()
    {
        var original = JsonNode.Parse("{\"name\":\"X\",\"prep-cmd\":[{\"do\":\"a\",\"undo\":\"b\"},{\"do\":\"c\",\"undo\":\"d\",\"elevated\":true}],\"detached\":[\"one\",\"two\"],\"exclude-global-prep-cmd\":\"false\"}")!.AsObject();
        var ui = new AppUi(0, original);
        Assert.Equal(2, ui.ExtraEntries);
        ui.PrepDo.Value = "a2";
        ui.Detached.Value = "one2";
        var built = ui.Build();
        Assert.Equal("a2", built["prep-cmd"]![0]!["do"]!.GetValue<string>());
        Assert.Equal("c", built["prep-cmd"]![1]!["do"]!.GetValue<string>());
        Assert.True(built["prep-cmd"]![1]!["elevated"]!.GetValue<bool>());
        Assert.Equal("one2", built["detached"]![0]!.GetValue<string>());
        Assert.Equal("two", built["detached"]![1]!.GetValue<string>());
        Assert.Equal("false", built["exclude-global-prep-cmd"]!.GetValue<string>());
    }
}

/// <summary>Every text the page shows exists in both languages.</summary>
public class PageTextTests
{
    [Fact]
    public async Task Every_key_the_page_uses_is_in_en_and_vi()
    {
        var rig = new Rig().WithCredentials().Start();
        await rig.Module.RefreshAllAsync(false);
        rig.W.Api.Pending.Add(new PendingPairing("p", "n", "a"));
        var en = FakeLocalisation.Load("en");
        var vi = FakeLocalisation.Load("vi");
        var keys = new HashSet<string>();
        void Add(string? key) { if (!string.IsNullOrEmpty(key) && !Text.IsLiteral(key)) keys.Add(key); }

        var page = rig.Page();
        foreach (var group in page.Groups) Add(group.HeaderKey);
        foreach (var link in page.Links) Add(link.TextKey);
        foreach (var row in rig.AllRows())
        {
            Add(row.HeaderKey); Add(row.DescriptionKey); Add(row.HelpKey); Add(row.HardwareEffect?.DescriptionKey); Add(row.HardwareEffect?.RevertDescriptionKey);
            switch (row)
            {
                case ButtonRow b: Add(b.ButtonKey); Add(b.ConfirmKey); break;
                case ChoiceRow c: foreach (var o in c.Options) Add(o.LabelKey); break;
                case TextRow t: Add(t.PlaceholderKey); break;
            }
        }
        Assert.NotEmpty(keys);
        foreach (var key in keys)
        {
            Assert.True(en.ContainsKey("module.sunshine." + key), "en: " + key);
            Assert.True(vi.ContainsKey("module.sunshine." + key), "vi: " + key);
        }
    }

    [Fact]
    public void The_words_asked_and_the_command_texts_exist_in_both_languages()
    {
        var rig = new Rig().Start();
        var en = FakeLocalisation.Load("en");
        var vi = FakeLocalisation.Load("vi");
        var keys = new List<string> { "tray.toggle", "hotkey.toggle", "preview.turn-on", "preview.turn-off", "effect.verb-on", "effect.verb-off", "effect.turn-off-streaming", "effect.page-toggle", "effect.page-toggle-streaming", "effect.start", "effect.device", "effect.save-settings", "effect.restart", "effect.close-app", "effect.save-app", "effect.delete-app" };
        keys.AddRange(rig.Host.CommandRegistry.Infos.Values.SelectMany(i => new[] { i.DescriptionKey, i.UsageKey! }));
        keys.AddRange(rig.Host.MetricsBus.Descriptors.SelectMany(d => new[] { d.LabelKey, d.DescriptionKey! }));
        foreach (var key in keys)
        {
            Assert.True(en.ContainsKey("module.sunshine." + key), "en: " + key);
            Assert.True(vi.ContainsKey("module.sunshine." + key), "vi: " + key);
        }
    }

    [Fact]
    public void The_revert_on_disconnect_setting_and_the_force_close_answer_have_text_in_both_languages()
    {
        foreach (var language in new[] { "en", "vi" })
        {
            var table = FakeLocalisation.Load(language);
            foreach (var key in new[] { "set.dd_config_revert_on_disconnect.header", "set.dd_config_revert_on_disconnect.help", "close-app.done" })
                Assert.False(string.IsNullOrWhiteSpace(table.GetValueOrDefault("module.sunshine." + key)), language + ": " + key);
        }
        var en = FakeLocalisation.Load("en");
        Assert.NotEqual(en["module.sunshine.close-app.done"], en["module.sunshine.restart.done"]);
    }

    [Fact]
    public void The_two_language_files_have_the_same_keys_and_the_same_placeholders()
    {
        var en = FakeLocalisation.Load("en");
        var vi = FakeLocalisation.Load("vi");
        Assert.Empty(en.Keys.Except(vi.Keys));
        Assert.Empty(vi.Keys.Except(en.Keys));
        foreach (var (key, value) in en)
        {
            var wanted = System.Text.RegularExpressions.Regex.Matches(value, @"\{\d+\}").Select(m => m.Value).OrderBy(x => x).ToArray();
            var got = System.Text.RegularExpressions.Regex.Matches(vi[key], @"\{\d+\}").Select(m => m.Value).OrderBy(x => x).ToArray();
            Assert.True(wanted.SequenceEqual(got), key);
        }
    }
}
