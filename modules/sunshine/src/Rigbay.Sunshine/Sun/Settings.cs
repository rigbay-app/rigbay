using System.Globalization;

namespace Rigbay.Sunshine.Sun;

internal enum SettingKind { Choice, Toggle, Text, Number }

/// <summary><see cref="Id"/> is what the page row stores; <see cref="Value"/> is what Sunshine's configuration file holds ("auto" is an empty encoder).</summary>
internal sealed record SettingOption(string Id, string Value);

/// <summary>
/// One setting of the curated page. The key names, the allowed values and the defaults were checked against this version's own configuration page and
/// source (Sunshine 2026.914: <c>config.html</c>, <c>configs/tabs/*.vue</c> and <c>config.cpp</c>, 2026-12-05; <c>dd_config_revert_on_disconnect</c> on 2026-12-09 against the installed
/// <c>assets\web\assets\config-*.js</c> and <c>Checkbox-*.js</c> and <c>config.cpp</c>/<c>stream.cpp</c> at tag v2026.914.233613). Language keys follow the key: <c>set.&lt;key&gt;.header</c>,
/// <c>set.&lt;key&gt;.help</c> and, for a choice, <c>choice.&lt;key&gt;.&lt;id&gt;</c>.
/// </summary>
internal sealed record SettingDef(string Key, string Category, SettingKind Kind, string Default, IReadOnlyList<SettingOption>? Options = null, double Min = 0, double Max = 0, int MaxLength = 0, bool Step1 = true)
{
    public string HeaderKey => "set." + Key + ".header";
    public string HelpKey => "set." + Key + ".help";
    public string LabelKey(string id) => "choice." + Key + "." + id;
}

internal static class CuratedSettings
{
    private static SettingOption[] Same(params string[] values) => values.Select(v => new SettingOption(v, v)).ToArray();

    public const string Video = "video", Display = "display", Input = "input", Network = "network";

    public static readonly IReadOnlyList<SettingDef> All = new SettingDef[]
    {
        new("sunshine_name", Video, SettingKind.Text, "", MaxLength: 100),
        new("encoder", Video, SettingKind.Choice, "", new[] { new SettingOption("auto", ""), new SettingOption("nvenc", "nvenc"), new SettingOption("quicksync", "quicksync"), new SettingOption("amdvce", "amdvce"), new SettingOption("software", "software") }),
        new("hevc_mode", Video, SettingKind.Choice, "0", Same("0", "1", "2", "3")),
        new("av1_mode", Video, SettingKind.Choice, "0", Same("0", "1", "2", "3")),
        new("nvenc_preset", Video, SettingKind.Choice, "1", Same("1", "2", "3", "4", "5", "6", "7")),
        new("nvenc_twopass", Video, SettingKind.Choice, "quarter_res", Same("disabled", "quarter_res", "full_res")),

        new("dd_configuration_option", Display, SettingKind.Choice, "disabled", Same("disabled", "verify_only", "ensure_active", "ensure_primary", "ensure_only_display")),
        new("dd_resolution_option", Display, SettingKind.Choice, "auto", Same("disabled", "auto", "manual")),
        new("dd_refresh_rate_option", Display, SettingKind.Choice, "auto", Same("disabled", "auto", "manual")),
        new("dd_hdr_option", Display, SettingKind.Choice, "auto", Same("disabled", "auto")),
        new("dd_config_revert_delay", Display, SettingKind.Number, "3000", Min: 0, Max: 60000),
        // Off by default (config.cpp: a bool that starts false, read with bool_f; the web page's default is "disabled" and its switch writes enabled/disabled).
        // On: when the last client leaves, Sunshine reverts the display even though the app is still running (stream.cpp, end of a session).
        new("dd_config_revert_on_disconnect", Display, SettingKind.Toggle, "disabled"),
        new("output_name", Display, SettingKind.Text, "", MaxLength: 200),

        new("gamepad", Input, SettingKind.Choice, "auto", Same("auto", "generic", "x360", "xone", "xseries", "ds4", "ds5", "switch")),
        new("controller", Input, SettingKind.Toggle, "enabled"),
        new("keyboard", Input, SettingKind.Toggle, "enabled"),
        new("mouse", Input, SettingKind.Toggle, "enabled"),

        new("lan_encryption_mode", Network, SettingKind.Choice, "0", Same("0", "1", "2")),
        new("wan_encryption_mode", Network, SettingKind.Choice, "1", Same("0", "1", "2")),
        new("upnp", Network, SettingKind.Toggle, "disabled"),
        new("origin_web_ui_allowed", Network, SettingKind.Choice, "lan", Same("pc", "lan", "wan")),
    };

    public static SettingDef Find(string key) => All.First(d => d.Key == key);

    /// <summary>Sunshine reads these words as "on"; anything else (including "disabled") is off.</summary>
    public static bool ParseBool(string? text)
    {
        var t = (text ?? "").Trim().ToLowerInvariant();
        return t is "true" or "yes" or "enable" or "enabled" or "on" || t.Contains('1');
    }

    public static string FromBool(bool on) => on ? "enabled" : "disabled";

    public static double ParseNumber(string? text, double fallback) =>
        double.TryParse((text ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) ? n : fallback;

    public static string FromNumber(double value) => Math.Round(value).ToString("0", CultureInfo.InvariantCulture);

    /// <summary>The page id of the option whose configuration value is <paramref name="raw"/>, or "" when the file holds something this page does not offer.</summary>
    public static string IdOf(SettingDef def, string? raw)
    {
        var value = raw ?? def.Default;
        return def.Options?.FirstOrDefault(o => o.Value == value)?.Id ?? "";
    }

    public static string ValueOf(SettingDef def, string id) => def.Options?.FirstOrDefault(o => o.Id == id)?.Value ?? def.Default;
}

/// <summary>What the owner is about to change in <c>sunshine.conf</c>: the setting, its value now and the value to write (both as the configuration file spells them).</summary>
internal sealed record SettingChange(SettingDef Def, string Old, string New);

internal static class ConfigEdit
{
    /// <summary>
    /// The configuration to post: every key that Sunshine returned stays as it was (also the ones this module has never heard of), and only the changed
    /// keys get their new value. The caller must have read <paramref name="current"/> just before.
    /// </summary>
    public static Dictionary<string, string> Merge(IReadOnlyDictionary<string, string> current, IEnumerable<SettingChange> changes)
    {
        var all = new Dictionary<string, string>(current, StringComparer.Ordinal);
        foreach (var change in changes) all[change.Def.Key] = change.New;
        return all;
    }

    /// <summary>The value the file holds for a setting now (the default when the key is absent).</summary>
    public static string Current(IReadOnlyDictionary<string, string> values, SettingDef def) => values.TryGetValue(def.Key, out var v) ? v : def.Default;

    /// <summary>True when two spellings mean the same setting (<c>enabled</c> and <c>true</c>; <c>3000</c> and <c>3000.0</c>).</summary>
    public static bool Same(SettingDef def, string a, string b) => def.Kind switch
    {
        SettingKind.Toggle => CuratedSettings.ParseBool(a) == CuratedSettings.ParseBool(b),
        SettingKind.Number => CuratedSettings.ParseNumber(a, double.NaN) == CuratedSettings.ParseNumber(b, double.NaN),
        _ => string.Equals(a, b, StringComparison.Ordinal),
    };
}
