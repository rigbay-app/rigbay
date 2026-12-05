using System.Text;
using Rigbay.Abstractions;
using Rigbay.Sunshine.Sun;

namespace Rigbay.Sunshine;

/// <summary>The draft of one curated setting: the value on the page, kept apart from Sunshine's file until the owner saves.</summary>
internal sealed class SettingUi
{
    public SettingUi(SettingDef def)
    {
        Def = def;
        switch (def.Kind)
        {
            case SettingKind.Choice: Choice = new ObservableValue<string>(CuratedSettings.IdOf(def, null)); break;
            case SettingKind.Toggle: Toggle = new ObservableValue<bool>(CuratedSettings.ParseBool(def.Default)); break;
            case SettingKind.Text: Text = new ObservableValue<string>(def.Default); break;
            case SettingKind.Number: Number = new ObservableValue<double>(CuratedSettings.ParseNumber(def.Default, 0)); break;
        }
    }

    public SettingDef Def { get; }
    public ObservableValue<string>? Choice { get; }
    public ObservableValue<bool>? Toggle { get; }
    public ObservableValue<string>? Text { get; }
    public ObservableValue<double>? Number { get; }

    public void Attach(Action changed)
    {
        if (Choice is not null) Choice.Changed += changed;
        if (Toggle is not null) Toggle.Changed += changed;
        if (Text is not null) Text.Changed += changed;
        if (Number is not null) Number.Changed += changed;
    }

    /// <summary>Shows what the file holds (a missing key is the default).</summary>
    public void Load(string raw)
    {
        if (Choice is not null) Choice.Value = CuratedSettings.IdOf(Def, raw);
        if (Toggle is not null) Toggle.Value = CuratedSettings.ParseBool(raw);
        if (Text is not null) Text.Value = raw;
        if (Number is not null) Number.Value = CuratedSettings.ParseNumber(raw, CuratedSettings.ParseNumber(Def.Default, 0));
    }

    /// <summary>The value to write for the draft. <paramref name="current"/> is what the file holds now: a choice that shows nothing (the file has a value this page does not offer) writes that back.</summary>
    public string ToValue(string current)
    {
        if (Choice is not null) return Choice.Value.Length == 0 ? current : CuratedSettings.ValueOf(Def, Choice.Value);
        if (Toggle is not null) return CuratedSettings.FromBool(Toggle.Value);
        if (Number is not null) return CuratedSettings.FromNumber(Math.Clamp(Number.Value, Def.Min, Def.Max));
        return (Text!.Value ?? "").Trim();
    }
}

internal enum SaveStatus
{
    Saved,
    NotStarted,
    NoAccess,
    NothingToSave,
    Declined,
    Failed,
}

internal sealed record SaveResult(SaveStatus Status, int Changed = 0, LocalisedText? Problem = null);

public sealed partial class SunshineModule
{
    private readonly object _configGate = new();
    private Dictionary<string, string> _baseline = new(StringComparer.Ordinal);
    private bool _configLoaded;
    private List<SettingUi>? _settingUis;
    internal readonly ObservableValue<LocalisedText> PendingLine = new(default);
    internal readonly ObservableValue<bool> HasPending = new(false);

    /// <summary>The drafts of the curated settings, made once.</summary>
    internal IReadOnlyList<SettingUi> SettingUis()
    {
        lock (_configGate)
        {
            if (_settingUis is null)
            {
                _settingUis = CuratedSettings.All.Select(d => new SettingUi(d)).ToList();
                foreach (var ui in _settingUis) ui.Attach(() => { if (!_ownChange) UpdatePending(); });
            }
            return _settingUis;
        }
    }

    private void LoadConfig(ConfigSnapshot snapshot)
    {
        var uis = SettingUis();
        lock (_configGate)
        {
            _baseline = new Dictionary<string, string>(snapshot.Values, StringComparer.Ordinal);
            _configLoaded = true;
        }
        bool before = _ownChange;
        _ownChange = true;
        try { foreach (var ui in uis) ui.Load(ConfigEdit.Current(snapshot.Values, ui.Def)); }
        finally { _ownChange = before; }
        UpdatePending();
    }

    /// <summary>Puts every draft back to what Sunshine's file holds.</summary>
    internal void DiscardSettings()
    {
        Dictionary<string, string> baseline;
        lock (_configGate) baseline = new Dictionary<string, string>(_baseline, StringComparer.Ordinal);
        if (!_configLoaded) return;
        LoadConfig(new ConfigSnapshot(baseline, _version, ""));
    }

    private void ClearConfigAndApps()
    {
        lock (_configGate) { _baseline = new Dictionary<string, string>(StringComparer.Ordinal); _configLoaded = false; }
        PendingLine.Value = default;
        HasPending.Value = false;
        ClearApps();
    }

    /// <summary>The changes the drafts make against a baseline, in the page's order.</summary>
    internal List<SettingChange> Pending(IReadOnlyDictionary<string, string> baseline)
    {
        var changes = new List<SettingChange>();
        foreach (var ui in SettingUis())
        {
            var old = ConfigEdit.Current(baseline, ui.Def);
            var next = ui.ToValue(old);
            if (!ConfigEdit.Same(ui.Def, old, next)) changes.Add(new SettingChange(ui.Def, old, next));
        }
        return changes;
    }

    private void UpdatePending()
    {
        Dictionary<string, string> baseline;
        bool loaded;
        lock (_configGate) { baseline = _baseline; loaded = _configLoaded; }
        if (!loaded) { PendingLine.Value = default; HasPending.Value = false; return; }
        int n = Pending(baseline).Count;
        HasPending.Value = n > 0;
        PendingLine.Value = n == 0 ? LocalisedText.Of("settings.no-changes") : LocalisedText.Of("settings.pending", n);
    }

    /// <summary>"encoder: auto -> nvenc": one line of the question, in the words of the page (the option's own id, "on" and "off" for a switch).</summary>
    internal string DescribeChange(SettingChange change)
    {
        var loc = _host!.Localisation;
        return change.Def.Key + ": " + Display(loc, change.Def, change.Old) + " -> " + Display(loc, change.Def, change.New);
    }

    private static string Display(ILocalisation loc, SettingDef def, string value)
    {
        switch (def.Kind)
        {
            case SettingKind.Choice: { var id = CuratedSettings.IdOf(def, value); return id.Length > 0 ? id : value; }
            case SettingKind.Toggle: return loc.T(CuratedSettings.ParseBool(value) ? "word.on" : "word.off");
            default: return value.Length == 0 ? loc.T("word.empty") : value;
        }
    }

    private async Task<bool> AskAsync(string effectKey, LocalisedText detail, CancellationToken ct)
    {
        var host = _host;
        if (host is null) return false;
        var effect = new HardwareEffect(effectKey) { Kind = EffectKind.SystemSetting };
        return await host.Approval.ConfirmAsync(effect, detail, ct).ConfigureAwait(false);
    }

    private static LocalisedText Literal(string text) => new(Text.Literal(text));

    /// <summary>
    /// Saves the drafts: reads the configuration now, changes only the keys the owner changed, posts the whole map back so every other key stays as it was, and restarts Sunshine through
    /// the web API. It asks first with the exact changes and says that the restart ends a running stream.
    /// </summary>
    internal async Task<SaveResult> SaveSettingsAsync(CancellationToken ct)
    {
        var host = _host;
        if (host is null || _api is null || _stopping) return new SaveResult(SaveStatus.NotStarted);
        if (!_hasCredentials.Value) return new SaveResult(SaveStatus.NoAccess);

        var fresh = await ApiAsync(a => a.GetConfigAsync(ct)).ConfigureAwait(false);
        if (!fresh.Ok) return new SaveResult(SaveStatus.Failed, 0, ProblemText(fresh));
        var changes = Pending(fresh.Value!.Values);
        if (changes.Count == 0) { LoadConfig(fresh.Value); return new SaveResult(SaveStatus.NothingToSave); }

        var loc = host.Localisation;
        var text = new StringBuilder();
        foreach (var change in changes) text.AppendLine(DescribeChange(change));
        text.Append(loc.T(_tracker.Streaming ? "detail.restart-streaming" : "detail.restart"));
        if (!await AskAsync("effect.save-settings", Literal(text.ToString()), ct).ConfigureAwait(false))
        {
            host.Log.Info("Sunshine settings: not approved, nothing was changed.");
            return new SaveResult(SaveStatus.Declined, changes.Count);
        }

        var merged = ConfigEdit.Merge(fresh.Value!.Values, changes);
        var saved = await ApiAsync(a => a.SaveConfigAsync(merged, ct)).ConfigureAwait(false);
        if (!saved.Ok) return new SaveResult(SaveStatus.Failed, 0, ProblemText(saved));
        host.Log.Info("Sunshine settings saved: " + changes.Count + " key(s) changed (" + string.Join(", ", changes.Select(c => c.Def.Key)) + "). Restarting Sunshine.");

        var restarted = await ApiAsync(a => a.RestartAsync(ct)).ConfigureAwait(false);
        if (!restarted.Ok) return new SaveResult(SaveStatus.Failed, changes.Count, ProblemText(restarted));
        _tracker.Reset();
        await AfterRestartAsync(ct).ConfigureAwait(false);
        return new SaveResult(SaveStatus.Saved, changes.Count);
    }

    private async Task AfterRestartAsync(CancellationToken ct)
    {
        await WaitForWebAsync(ct).ConfigureAwait(false);
        _lastRefresh = DateTimeOffset.MinValue;
        await RefreshAllAsync(onlyIfStale: false).ConfigureAwait(false);
    }

    /// <summary>Restarts Sunshine through its web API after asking; a running stream ends.</summary>
    internal async Task<SaveResult> RestartSunshineAsync(CancellationToken ct)
    {
        var host = _host;
        if (host is null || _api is null || _stopping) return new SaveResult(SaveStatus.NotStarted);
        if (!_hasCredentials.Value) return new SaveResult(SaveStatus.NoAccess);
        var detail = LocalisedText.Of(_tracker.Streaming ? "detail.restart-only-streaming" : "detail.restart-only");
        if (!await AskAsync("effect.restart", detail, ct).ConfigureAwait(false)) return new SaveResult(SaveStatus.Declined);
        var result = await ApiAsync(a => a.RestartAsync(ct)).ConfigureAwait(false);
        if (!result.Ok) return new SaveResult(SaveStatus.Failed, 0, ProblemText(result));
        host.Log.Info("Sunshine restarted through its web interface.");
        _tracker.Reset();
        await AfterRestartAsync(ct).ConfigureAwait(false);
        return new SaveResult(SaveStatus.Saved);
    }

    /// <summary>Closes the app a client started (Sunshine's own "force close"), after asking.</summary>
    internal async Task<SaveResult> CloseAppAsync(CancellationToken ct)
    {
        var host = _host;
        if (host is null || _api is null || _stopping) return new SaveResult(SaveStatus.NotStarted);
        if (!_hasCredentials.Value) return new SaveResult(SaveStatus.NoAccess);
        if (!await AskAsync("effect.close-app", LocalisedText.Of("detail.close-app"), ct).ConfigureAwait(false)) return new SaveResult(SaveStatus.Declined);
        var result = await ApiAsync(a => a.CloseAppAsync(ct)).ConfigureAwait(false);
        if (!result.Ok) return new SaveResult(SaveStatus.Failed, 0, ProblemText(result));
        host.Log.Info("The running app was closed through Sunshine.");
        return new SaveResult(SaveStatus.Saved);
    }
}
