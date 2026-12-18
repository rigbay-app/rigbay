using System.Diagnostics;
using Rigbay.Abstractions;
using Rigbay.Sunshine.Sun;

namespace Rigbay.Sunshine;

public sealed partial class SunshineModule
{
    /// <inheritdoc />
    public PageModel? GetPageModel(IHostServices host)
    {
        var groups = new List<RowGroup>
        {
            ServiceGroup(host),
            VddGroup(host),
            AccessGroup(),
            DevicesGroup(),
        };
        groups.AddRange(SettingsGroups());
        groups.Add(AppsGroup());
        groups.Add(StatusGroup());

        var links = new List<PageLink> { new("link.sunshine", "https://docs.lizardbyte.dev/projects/sunshine/"), new("link.moonlight", "https://moonlight-stream.org/") };
        return new PageModel
        {
            Primary = PrimaryRow(),
            Groups = groups,
            Links = links,
            Summary = new PageSummary(_stateLine, new[] { StreamingMetric, ClientsMetric }),
        };
    }

    /// <inheritdoc />
    public object? CreateCustomControl(IHostServices host, string controlId)
    {
        if (controlId != "connect") return null;
        return ConnectForm.Create(SubmitConnectAsync, host.RunOnUi, key => host.Localisation.T(key));
    }

    private async Task SubmitConnectAsync(string user, string password)
    {
        var host = _host;
        if (host is null) return;
        _access.Value = LocalisedText.Of("connect.checking");
        var outcome = await ConnectAsync(user, password, host.StopToken).ConfigureAwait(false);
        _access.Value = outcome switch
        {
            ConnectOutcome.Connected => _accessText,
            ConnectOutcome.EmptyFields => LocalisedText.Of("connect.empty"),
            ConnectOutcome.Unauthorized => LocalisedText.Of("connect.unauthorized"),
            ConnectOutcome.NoWebPassword => LocalisedText.Of("connect.no-password"),
            ConnectOutcome.CertificateRefused => LocalisedText.Of("connect.certificate"),
            ConnectOutcome.Unreachable => LocalisedText.Of("connect.unreachable"),
            ConnectOutcome.CouldNotStore => LocalisedText.Of("connect.not-stored"),
            _ => LocalisedText.Of("connect.failed"),
        };
        if (outcome != ConnectOutcome.Connected && _hasCredentials.Value) { /* an older stored password stays; the line says what this try did */ }
        host.RequestPageRefresh();
    }

    // ------------------------------------------------------------------ the main control

    private Row PrimaryRow() => new ToggleRow("row.on.header", _on)
    {
        DescriptionKey = "row.on.description",
        HelpKey = "row.on.help",
        Line = _stateLine,
        // The question the host asks says what the switch does; while a stream is running it says that turning off ends it, and under the virtual display rule it says
        // that the device goes on and off with Sunshine (the page is rebuilt when a stream starts or ends and when the rule is approved or ends).
        HardwareEffect = new HardwareEffect(IsVddApproved()
            ? (_tracker.Streaming ? "effect.page-toggle-streaming-vdd" : "effect.page-toggle-vdd")
            : (_tracker.Streaming ? "effect.page-toggle-streaming" : "effect.page-toggle")) { Kind = EffectKind.SystemSetting },
    };

    // ------------------------------------------------------------------ the virtual display

    private RowGroup VddGroup(IHostServices host)
    {
        var options = new List<ChoiceOption> { new(NoDevice, "vdd.choice-none") };
        foreach (var device in _vddDevices.Where(VddPolicy.Allows))
            options.Add(new ChoiceOption(device.InstanceId, Text.Literal(device.Name + " (" + device.InstanceId + ")")));
        var chosen = _vddChoice.Value;
        if (chosen != NoDevice && !options.Any(o => VddPolicy.Same(o.Id, chosen)))
            options.Add(new ChoiceOption(chosen, Text.Literal(host.Localisation.F("vdd.choice-missing", chosen))));   // a device that is gone stays visible as the choice

        return new RowGroup("group.vdd", new Row[]
        {
            new ChoiceRow("row.vdd-device.header", options, _vddChoice) { DescriptionKey = "row.vdd-device.description", HelpKey = "row.vdd-device.help" },
            // No host effect: the module asks itself, with the exact device and the three actions (as power-rules does for its rules).
            new ToggleRow("row.vdd-follow.header", _vddFollow) { DescriptionKey = "row.vdd-follow.description", HelpKey = "row.vdd-follow.help", Line = _vddLine, Enabled = _vddFollowEnabled },
            new ValueRow("row.vdd-now.header", _vddNow),
            new InfoRow(Severity.Warning, "info.vdd-held.header") { DescriptionKey = "info.vdd-held.description", IsOpen = _vddWarnOpen, Line = _vddWarnLine },
        });
    }

    private RowGroup ServiceGroup(IHostServices host)
    {
        var rows = new List<Row>
        {
            new ToggleRow("row.start.header", _startWithWindows)
            {
                HelpKey = "row.start.help",
                Line = _startLine,
                Enabled = _startEnabled,
                HardwareEffect = new HardwareEffect("effect.start") { Kind = EffectKind.SystemSetting },
            },
            new ToggleRow("row.notify.header", _notify) { DescriptionKey = "row.notify.description" },
        };
        if (_hotkey is { } hotkey) rows.Add(new ShortcutRow("row.hotkey.header", hotkey.Gesture) { DescriptionKey = "row.hotkey.description" });
        return new RowGroup("group.service", rows);
    }

    // ------------------------------------------------------------------ Connect

    private RowGroup AccessGroup() => new("group.access", new Row[]
    {
        new CustomRow("connect", "row.connect.header") { DescriptionKey = "row.connect.description", HelpKey = "row.connect.help" },
        new ValueRow("row.access.header", _accessValue),
        new ButtonRow("row.forget.header", "button.forget", ct => Task.FromResult(Forget() ? ActionResult.Ok(LocalisedText.Of("forget.done")) : ActionResult.Fail("forget.failed")))
        {
            DescriptionKey = "row.forget.description",
            Enabled = _hasCredentials,
        },
    });

    // ------------------------------------------------------------------ devices and pairing

    private RowGroup DevicesGroup()
    {
        var rows = new List<Row>
        {
            new InfoRow(Severity.Info, "info.connect-first.header") { DescriptionKey = "info.connect-first.description", IsOpen = _needsConnect },
            new TextRow("row.pair-name.header", PairName) { DescriptionKey = "row.pair-name.description", MaxLength = 60, Enabled = _hasCredentials },
            new TextRow("row.pair-pin.header", PairPin) { DescriptionKey = "row.pair-pin.description", HelpKey = "row.pair-pin.help", MaxLength = 4, Enabled = _hasCredentials,
                Validate = v => v.Length == 0 || v.All(c => c is >= '0' and <= '9') ? null : LocalisedText.Of("validate.pin") },
            new ButtonRow("row.pair.header", "button.pair", PairClickAsync) { DescriptionKey = "row.pair.description", Enabled = _hasCredentials },
        };
        foreach (var device in DeviceList()) rows.Add(DeviceRow(device));
        rows.Add(new ButtonRow("row.unpair-all.header", "button.unpair-all", async ct => ToAction(await UnpairAllAsync(ct).ConfigureAwait(false), "unpair.all-done"))
        {
            DescriptionKey = "row.unpair-all.description",
            ConfirmKey = "confirm.unpair-all",
            Enabled = _hasCredentials,
        });
        return new RowGroup("group.devices", rows);
    }

    private Row DeviceRow(DeviceUi device)
    {
        var toggle = new ToggleRow(Text.Literal(device.Name), device.Enabled)
        {
            HardwareEffect = new HardwareEffect("effect.device") { Kind = EffectKind.SystemSetting },
        };
        var unpair = new ButtonRow("row.unpair.header", "button.unpair", async ct => ToAction(await UnpairAsync(device.Uuid, ct).ConfigureAwait(false), "unpair.done"))
        {
            DescriptionKey = "row.unpair.description",
            ConfirmKey = "confirm.unpair",
        };
        return new ExpanderRow(Text.Literal(device.Name), new Row[] { unpair }) { HeaderRow = toggle, Line = device.Line, HelpKey = "row.device.help", Enabled = _hasCredentials };
    }

    private async Task<ActionResult> PairClickAsync(CancellationToken ct)
    {
        var result = await PairAsync(PairName.Value, PairPin.Value, ct).ConfigureAwait(false);
        return result.Status switch
        {
            PairStatus.Paired => ActionResult.Ok(LocalisedText.Of("pair.done", result.Info)),
            PairStatus.NeedsAccess => ActionResult.Fail("err.no-credentials"),
            PairStatus.BadPin => ActionResult.Fail("pair.bad-pin"),
            PairStatus.BadName => ActionResult.Fail("pair.bad-name"),
            PairStatus.NothingWaiting => ActionResult.Fail("pair.nothing-waiting"),
            PairStatus.SeveralWaiting => ActionResult.Fail("pair.several-waiting", result.Info),
            PairStatus.NotAccepted => ActionResult.Fail("pair.not-accepted"),
            PairStatus.Failed when result.Problem is { } p => new ActionResult(false, p),
            _ => ActionResult.Fail("err.failed", ""),
        };
    }

    private ActionResult ToAction(ApiResult<bool> result, string doneKey) =>
        result.Ok ? ActionResult.Ok(LocalisedText.Of(doneKey)) : new ActionResult(false, ProblemText(result));

    // ------------------------------------------------------------------ stream settings

    private static readonly (string Category, string HeaderKey)[] Categories =
    {
        (CuratedSettings.Video, "category.video"), (CuratedSettings.Display, "category.display"), (CuratedSettings.Input, "category.input"), (CuratedSettings.Network, "category.network"),
    };

    private IEnumerable<RowGroup> SettingsGroups()
    {
        var uis = SettingUis();
        var rows = new List<Row>
        {
            new InfoRow(Severity.Info, "info.connect-first.header") { DescriptionKey = "info.connect-first.description", IsOpen = _needsConnect },
        };
        foreach (var (category, headerKey) in Categories)
        {
            var children = uis.Where(u => u.Def.Category == category).Select(SettingRow).ToList();
            rows.Add(new ExpanderRow(headerKey, children) { Enabled = _hasCredentials, IsExpanded = category == CuratedSettings.Display });
        }
        rows.Add(new ButtonRow("row.save-settings.header", "button.save-settings", async ct => SaveToAction(await SaveSettingsAsync(ct).ConfigureAwait(false), "save.done"))
        {
            DescriptionKey = "row.save-settings.description",
            HelpKey = "row.save-settings.help",
            Line = PendingLine,
            Enabled = HasPending,
        });
        rows.Add(new ButtonRow("row.discard-settings.header", "button.discard", ct => { DiscardSettings(); return Task.FromResult(ActionResult.Ok(LocalisedText.Of("settings.discarded"))); }) { Enabled = HasPending });
        yield return new RowGroup("group.settings", rows);
    }

    private Row SettingRow(SettingUi ui)
    {
        var def = ui.Def;
        switch (def.Kind)
        {
            case SettingKind.Choice:
                var options = def.Options!.Select(o => new ChoiceOption(o.Id, OptionLabel(def, o.Id))).ToList();
                return new ChoiceRow(def.HeaderKey, options, ui.Choice!) { HelpKey = def.HelpKey, Enabled = _hasCredentials };
            case SettingKind.Toggle:
                return new ToggleRow(def.HeaderKey, ui.Toggle!) { HelpKey = def.HelpKey, Enabled = _hasCredentials };
            case SettingKind.Number:
                return new NumberRow(def.HeaderKey, ui.Number!, def.Min, def.Max, 100) { HelpKey = def.HelpKey, Unit = MetricUnit.Milliseconds, Enabled = _hasCredentials, Validate = v => v == Math.Floor(v) ? null : LocalisedText.Of("validate.whole") };
            default:
                return new TextRow(def.HeaderKey, ui.Text!) { HelpKey = def.HelpKey, MaxLength = def.MaxLength, Enabled = _hasCredentials };
        }
    }

    /// <summary>Words for the options that need them; product names and numbers are shown as they are.</summary>
    private static string OptionLabel(SettingDef def, string id) => def.Key switch
    {
        "nvenc_preset" => Text.Literal(id == "1" ? "P1 (fastest)" : id == "7" ? "P7 (slowest)" : "P" + id),
        "gamepad" => id switch
        {
            "auto" => def.LabelKey(id),
            "generic" => Text.Literal("Generic HID gamepad"),
            "x360" => Text.Literal("X360 (Xbox 360)"),
            "xone" => Text.Literal("XOne (Xbox One)"),
            "xseries" => Text.Literal("Xbox Series"),
            "ds4" => Text.Literal("DS4 (PS4)"),
            "ds5" => Text.Literal("DS5 (PS5)"),
            "switch" => Text.Literal("Nintendo Pro (Switch)"),
            _ => Text.Literal(id),
        },
        "encoder" when id is "nvenc" => Text.Literal("NVIDIA NVENC"),
        "encoder" when id is "quicksync" => Text.Literal("Intel QuickSync"),
        "encoder" when id is "amdvce" => Text.Literal("AMD AMF/VCE"),
        _ => def.LabelKey(id),
    };

    /// <summary>The button's answer; <paramref name="doneKey"/> is that button's own success text (save, restart and force close each say what they did).</summary>
    private ActionResult SaveToAction(SaveResult result, string doneKey) => result.Status switch
    {
        SaveStatus.Saved => ActionResult.Ok(LocalisedText.Of(doneKey, result.Changed)),
        SaveStatus.NothingToSave => ActionResult.Ok(LocalisedText.Of("settings.no-changes")),
        SaveStatus.Declined => ActionResult.Fail("save.declined"),
        SaveStatus.NoAccess => ActionResult.Fail("err.no-credentials"),
        SaveStatus.Failed when result.Problem is { } p => new ActionResult(false, p),
        _ => ActionResult.Fail("err.failed", ""),
    };

    // ------------------------------------------------------------------ apps

    private RowGroup AppsGroup()
    {
        var rows = new List<Row>
        {
            new InfoRow(Severity.Info, "info.connect-first.header") { DescriptionKey = "info.connect-first.description", IsOpen = _needsConnect },
        };
        foreach (var app in AppList()) rows.Add(AppRow(app));
        rows.Add(AppRow(NewApp, isNew: true));
        return new RowGroup("group.apps", rows);
    }

    private Row AppRow(AppUi app, bool isNew = false)
    {
        var children = new List<Row>
        {
            new TextRow("row.app-name.header", app.Name) { MaxLength = 200, Enabled = _hasCredentials },
            new TextRow("row.app-cmd.header", app.Cmd) { DescriptionKey = "row.app-cmd.description", MaxLength = 1000, Enabled = _hasCredentials },
            new TextRow("row.app-dir.header", app.WorkingDir) { MaxLength = 500, Enabled = _hasCredentials },
            new TextRow("row.app-image.header", app.Image) { MaxLength = 500, Enabled = _hasCredentials },
            new TextRow("row.app-prep-do.header", app.PrepDo) { DescriptionKey = "row.app-prep-do.description", MaxLength = 1000, Enabled = _hasCredentials },
            new TextRow("row.app-prep-undo.header", app.PrepUndo) { MaxLength = 1000, Enabled = _hasCredentials },
            new ToggleRow("row.app-prep-admin.header", app.PrepElevated) { Enabled = _hasCredentials },
            new TextRow("row.app-detached.header", app.Detached) { DescriptionKey = "row.app-detached.description", MaxLength = 1000, Enabled = _hasCredentials },
            new ToggleRow("row.app-admin.header", app.Elevated) { DescriptionKey = "row.app-admin.description", Enabled = _hasCredentials },
        };
        if (app.ExtraEntries > 0) children.Add(new ValueRow("row.app-extra.header", new ObservableValue<string>(_host!.Localisation.F("app.extra", app.ExtraEntries))) { DescriptionKey = "row.app-extra.description" });
        children.Add(new ButtonRow("row.app-save.header", isNew ? "button.app-add" : "button.app-save", async ct => AppToAction(await SaveAppAsync(app, ct).ConfigureAwait(false))) { Enabled = _hasCredentials });
        if (!isNew) children.Add(new ButtonRow("row.app-delete.header", "button.app-delete", async ct => AppToAction(await DeleteAppAsync(app, ct).ConfigureAwait(false))) { Enabled = _hasCredentials });
        return new ExpanderRow(isNew ? "row.app-new.header" : Text.Literal(app.OriginalName), children) { Enabled = _hasCredentials };
    }

    private ActionResult AppToAction(AppResult result) => result.Status switch
    {
        AppStatus.Saved => ActionResult.Ok(LocalisedText.Of("app.saved")),
        AppStatus.NothingToSave => ActionResult.Ok(LocalisedText.Of("settings.no-changes")),
        AppStatus.InvalidName => ActionResult.Fail("app.bad-name"),
        AppStatus.Changed => ActionResult.Fail("app.changed"),
        AppStatus.Declined => ActionResult.Fail("save.declined"),
        AppStatus.NoAccess => ActionResult.Fail("err.no-credentials"),
        AppStatus.Failed when result.Problem is { } p => new ActionResult(false, p),
        _ => ActionResult.Fail("err.failed", ""),
    };

    // ------------------------------------------------------------------ status and actions

    private RowGroup StatusGroup()
    {
        var rows = new List<Row>
        {
            new ReadingRow("row.streaming.header", StreamingMetric) { DescriptionKey = "row.streaming.description", Tile = TileHint.Always, Decimals = 0, RangeMin = 0, RangeMax = 1, ChartGroupKey = "chart.streaming" },
            new ReadingRow("row.clients.header", ClientsMetric) { DescriptionKey = "row.clients.description", Tile = TileHint.Always, Decimals = 0, ChartGroupKey = "chart.streaming" },
            new ReadingRow("row.paired.header", PairedMetric) { DescriptionKey = "row.paired.description", Tile = TileHint.Never, Decimals = 0, ChartGroupKey = "" },
            new ButtonRow("row.web.header", "button.open-web", OpenWebAsync) { DescriptionKey = "row.web.description", Line = _webLine },
            new ButtonRow("row.restart.header", "button.restart", async ct => SaveToAction(await RestartSunshineAsync(ct).ConfigureAwait(false), "restart.done")) { DescriptionKey = "row.restart.description", Enabled = _hasCredentials },
            new ButtonRow("row.close-app.header", "button.close-app", async ct => SaveToAction(await CloseAppAsync(ct).ConfigureAwait(false), "close-app.done")) { DescriptionKey = "row.close-app.description", Enabled = _hasCredentials },
        };
        return new RowGroup("group.status", rows);
    }

    /// <summary>Opens Sunshine's own web page (the address built from the port in its configuration) in the default browser. The owner's click; the browser asks about the certificate itself.</summary>
    private Task<ActionResult> OpenWebAsync(CancellationToken ct)
    {
        var install = _install;
        if (install is null) return Task.FromResult(ActionResult.Fail("err.failed", ""));
        try
        {
            Process.Start(new ProcessStartInfo(install.WebUri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
            return Task.FromResult(ActionResult.Ok());
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return Task.FromResult(ActionResult.Fail("err.open-web", install.WebUri.AbsoluteUri));
        }
    }
}
