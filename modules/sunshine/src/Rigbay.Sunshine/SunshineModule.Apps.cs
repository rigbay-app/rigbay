using System.Text;
using System.Text.Json.Nodes;
using Rigbay.Abstractions;
using Rigbay.Sunshine.Sun;

namespace Rigbay.Sunshine;

/// <summary>
/// The draft of one app of Sunshine's <c>apps.json</c>: name, command, working directory, image, the first prepare command (do, undo, run as administrator) and the first detached command.
/// Every other key and every further entry stays as Sunshine sent it (the draft edits a copy of the app's own JSON). <see cref="Index"/> is -1 for an app that does not exist yet.
/// </summary>
internal sealed class AppUi
{
    public AppUi(int index, JsonObject? original)
    {
        Index = index;
        Original = original is null ? new JsonObject() : (JsonObject)original.DeepClone();
        Load();
    }

    public int Index { get; }
    public JsonObject Original { get; }
    public ObservableValue<string> Name { get; } = new("");
    public ObservableValue<string> Cmd { get; } = new("");
    public ObservableValue<string> WorkingDir { get; } = new("");
    public ObservableValue<string> Image { get; } = new("");
    public ObservableValue<string> PrepDo { get; } = new("");
    public ObservableValue<string> PrepUndo { get; } = new("");
    public ObservableValue<bool> PrepElevated { get; } = new(false);
    public ObservableValue<string> Detached { get; } = new("");
    public ObservableValue<bool> Elevated { get; } = new(false);
    public ObservableValue<LocalisedText> Line { get; } = new(default);

    public string OriginalName => Original["name"]?.GetValue<string>() ?? "";

    private static string Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private static bool Flag(JsonNode? node) => node switch
    {
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        JsonValue v when v.TryGetValue<string>(out var s) => s.Equals("true", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    /// <summary>How many prepare commands and detached commands the app has beyond the first (kept as they are, edited on Sunshine's own page).</summary>
    public int ExtraEntries
    {
        get
        {
            int prep = Original["prep-cmd"] is JsonArray p ? Math.Max(0, p.Count - 1) : 0;
            int det = Original["detached"] is JsonArray d ? Math.Max(0, d.Count - 1) : 0;
            return prep + det;
        }
    }

    public void Load()
    {
        Name.Value = Str(Original["name"]);
        Cmd.Value = Str(Original["cmd"]);
        WorkingDir.Value = Str(Original["working-dir"]);
        Image.Value = Str(Original["image-path"]);
        var prep = Original["prep-cmd"] is JsonArray p && p.Count > 0 ? p[0] as JsonObject : null;
        PrepDo.Value = Str(prep?["do"]);
        PrepUndo.Value = Str(prep?["undo"]);
        PrepElevated.Value = Flag(prep?["elevated"]);
        Detached.Value = Original["detached"] is JsonArray d && d.Count > 0 ? Str(d[0]) : "";
        Elevated.Value = Flag(Original["elevated"]);
    }

    /// <summary>The app as it would be saved: a copy of Sunshine's own JSON with the drafted fields applied.</summary>
    public JsonObject Build()
    {
        var app = (JsonObject)Original.DeepClone();
        SetOrRemove(app, "name", Name.Value.Trim());
        SetOrRemove(app, "cmd", Cmd.Value.Trim());
        SetOrRemove(app, "working-dir", WorkingDir.Value.Trim());
        SetOrRemove(app, "image-path", Image.Value.Trim());
        if (Elevated.Value || app.ContainsKey("elevated")) app["elevated"] = Elevated.Value;

        var prepArray = app["prep-cmd"] as JsonArray ?? new JsonArray();
        var first = prepArray.Count > 0 ? prepArray[0] as JsonObject : null;
        bool wantPrep = PrepDo.Value.Trim().Length > 0 || PrepUndo.Value.Trim().Length > 0;
        if (wantPrep)
        {
            if (first is null) { first = new JsonObject(); prepArray.Insert(0, first); }
            first["do"] = PrepDo.Value.Trim();
            first["undo"] = PrepUndo.Value.Trim();
            if (PrepElevated.Value || first.ContainsKey("elevated")) first["elevated"] = PrepElevated.Value;
        }
        else if (first is not null) prepArray.RemoveAt(0);
        if (prepArray.Count == 0) app.Remove("prep-cmd"); else app["prep-cmd"] = prepArray;

        var detached = app["detached"] as JsonArray ?? new JsonArray();
        string det = Detached.Value.Trim();
        if (det.Length > 0) { if (detached.Count == 0) detached.Add(det); else detached[0] = det; }
        else if (detached.Count > 0) detached.RemoveAt(0);
        if (detached.Count == 0) app.Remove("detached"); else app["detached"] = detached;
        return app;
    }

    private static void SetOrRemove(JsonObject o, string key, string value)
    {
        if (value.Length == 0) o.Remove(key); else o[key] = value;
    }

    /// <summary>The drafted app as readable lines: the commands in plain text.</summary>
    public static IReadOnlyList<(string Label, string Value)> Fields(JsonObject app)
    {
        var prep = app["prep-cmd"] is JsonArray p && p.Count > 0 ? p[0] as JsonObject : null;
        return new[]
        {
            ("name", Str(app["name"])),
            ("command", Str(app["cmd"])),
            ("working directory", Str(app["working-dir"])),
            ("image", Str(app["image-path"])),
            ("prepare: do", Str(prep?["do"])),
            ("prepare: undo", Str(prep?["undo"])),
            ("prepare: as administrator", Flag(prep?["elevated"]) ? "yes" : ""),
            ("detached command", app["detached"] is JsonArray d && d.Count > 0 ? Str(d[0]) : ""),
            ("as administrator", Flag(app["elevated"]) ? "yes" : ""),
        };
    }
}

internal enum AppStatus
{
    Saved,
    NotStarted,
    NoAccess,
    InvalidName,
    Changed,
    NothingToSave,
    Declined,
    Failed,
}

internal sealed record AppResult(AppStatus Status, LocalisedText? Problem = null);

public sealed partial class SunshineModule
{
    private readonly object _appsGate = new();
    private List<AppUi> _apps = new();
    private string _appsKey = "";
    internal AppUi NewApp { get; private set; } = new(-1, null);

    internal IReadOnlyList<AppUi> AppList() { lock (_appsGate) return _apps.ToArray(); }

    private void UpdateApps(IReadOnlyList<AppEntry> list)
    {
        var key = string.Concat(list.Select(a => a.Json.ToJsonString() + "\n"));
        bool changed;
        lock (_appsGate)
        {
            changed = key != _appsKey;
            if (changed) { _appsKey = key; _apps = list.Select(a => new AppUi(a.Index, a.Json)).ToList(); }
        }
        if (changed) _host?.RequestPageRefresh();
    }

    private void ClearApps()
    {
        lock (_appsGate) { _apps = new List<AppUi>(); _appsKey = ""; }
        NewApp = new AppUi(-1, null);
    }

    /// <summary>The question for a save: what changes, field by field, with the commands as plain text; a new app lists every field it has.</summary>
    internal string DescribeApp(AppUi ui, JsonObject built)
    {
        var loc = _host!.Localisation;
        var text = new StringBuilder();
        var after = AppUi.Fields(built);
        var before = ui.Index < 0 ? null : AppUi.Fields(ui.Original);
        text.AppendLine(loc.F(ui.Index < 0 ? "app.new" : "app.edit", Quote(AppUi.Fields(built)[0].Value)));
        for (int i = 0; i < after.Count; i++)
        {
            var (label, value) = after[i];
            string old = before is null ? "" : before[i].Value;
            if (before is null ? value.Length == 0 : value == old) continue;
            text.AppendLine(before is null ? label + ": " + value : label + ": " + Shown(loc, old) + " -> " + Shown(loc, value));
        }
        if (built["elevated"] is JsonValue ev && ev.TryGetValue<bool>(out var elevated) && elevated) text.AppendLine(loc.T("app.warn-elevated"));
        return text.ToString().TrimEnd();
    }

    private static string Quote(string name) => "\"" + name + "\"";
    private static string Shown(ILocalisation loc, string value) => value.Length == 0 ? loc.T("word.empty") : value;

    /// <summary>Saves an app (a new one when its index is -1). Asks first with the exact change and the commands in plain text.</summary>
    internal async Task<AppResult> SaveAppAsync(AppUi ui, CancellationToken ct)
    {
        var host = _host;
        if (host is null || _api is null || _stopping) return new AppResult(AppStatus.NotStarted);
        if (!_hasCredentials.Value) return new AppResult(AppStatus.NoAccess);
        var name = ui.Name.Value.Trim();
        if (name.Length == 0 || name.Length > 200) return new AppResult(AppStatus.InvalidName);

        var fresh = await ApiAsync(a => a.ListAppsAsync(ct)).ConfigureAwait(false);
        if (!fresh.Ok) return new AppResult(AppStatus.Failed, ProblemText(fresh));
        if (ui.Index >= 0)
        {
            // The index is a position in Sunshine's file: edit only the app we showed.
            var there = fresh.Value!.FirstOrDefault(a => a.Index == ui.Index);
            if (there is null || there.Name != ui.OriginalName) { UpdateApps(fresh.Value!); return new AppResult(AppStatus.Changed); }
        }
        var built = ui.Build();
        if (ui.Index >= 0 && built.ToJsonString() == ui.Original.ToJsonString()) return new AppResult(AppStatus.NothingToSave);

        if (!await AskAsync("effect.save-app", Literal(DescribeApp(ui, built)), ct).ConfigureAwait(false))
        {
            host.Log.Info("Sunshine app: not approved, nothing was changed.");
            return new AppResult(AppStatus.Declined);
        }
        var saved = await ApiAsync(a => a.SaveAppAsync(ui.Index, built, ct)).ConfigureAwait(false);
        if (!saved.Ok) return new AppResult(AppStatus.Failed, ProblemText(saved));
        host.Log.Info(ui.Index < 0 ? "A Sunshine app was added." : "A Sunshine app was changed.");
        if (ui.Index < 0) NewApp = new AppUi(-1, null);
        await ReloadAppsAsync(ct).ConfigureAwait(false);
        return new AppResult(AppStatus.Saved);
    }

    /// <summary>Deletes an app of Sunshine's list after asking (the question shows its command in plain text).</summary>
    internal async Task<AppResult> DeleteAppAsync(AppUi ui, CancellationToken ct)
    {
        var host = _host;
        if (host is null || _api is null || _stopping) return new AppResult(AppStatus.NotStarted);
        if (!_hasCredentials.Value) return new AppResult(AppStatus.NoAccess);
        var fresh = await ApiAsync(a => a.ListAppsAsync(ct)).ConfigureAwait(false);
        if (!fresh.Ok) return new AppResult(AppStatus.Failed, ProblemText(fresh));
        var there = fresh.Value!.FirstOrDefault(a => a.Index == ui.Index);
        if (there is null || there.Name != ui.OriginalName) { UpdateApps(fresh.Value!); return new AppResult(AppStatus.Changed); }

        var loc = host.Localisation;
        var text = new StringBuilder();
        text.AppendLine(loc.F("app.delete", Quote(ui.OriginalName)));
        foreach (var (label, value) in AppUi.Fields(ui.Original).Skip(1)) if (value.Length > 0) text.AppendLine(label + ": " + value);
        if (!await AskAsync("effect.delete-app", Literal(text.ToString().TrimEnd()), ct).ConfigureAwait(false)) return new AppResult(AppStatus.Declined);

        var result = await ApiAsync(a => a.DeleteAppAsync(ui.Index, ct)).ConfigureAwait(false);
        if (!result.Ok) return new AppResult(AppStatus.Failed, ProblemText(result));
        host.Log.Info("A Sunshine app was deleted.");
        await ReloadAppsAsync(ct).ConfigureAwait(false);
        return new AppResult(AppStatus.Saved);
    }

    internal async Task ReloadAppsAsync(CancellationToken ct)
    {
        var apps = await ApiAsync(a => a.ListAppsAsync(ct)).ConfigureAwait(false);
        if (apps.Ok) UpdateApps(apps.Value!);
    }
}
