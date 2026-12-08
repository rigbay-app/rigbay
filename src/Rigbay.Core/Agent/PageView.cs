using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Rigbay.Abstractions;

namespace Rigbay.Core.Agent;

/// <summary>Where a row sits on its page.</summary>
internal enum RowPlace { Primary, Group, Child, HeaderRow }

/// <summary>One row of a page with its stable id (AG-DESIGN section 4).</summary>
/// <param name="Id">The path id.</param>
/// <param name="Row">The row instance of the page that was indexed.</param>
/// <param name="ParentId">The group's or expander's id; null for the primary row.</param>
/// <param name="Place">Where it sits.</param>
/// <param name="HolderKey">The header key of the expander that holds it (the <c>{0}</c> of a button's question), or null.</param>
internal sealed record PageItem(string Id, Row Row, string? ParentId, RowPlace Place, string? HolderKey);

/// <summary>A group with its id.</summary>
internal sealed record PageGroupItem(string Id, RowGroup Group);

/// <summary>
/// The row id rule. An id is a path of segments joined by <c>/</c>: <c>primary</c> for the primary row; a group's header key; a row's header key; an
/// expander's children below the expander; its header row as <c>@header</c>. A custom row without a header key is <c>custom:&lt;control id&gt;</c>, any other
/// row without one <c>row</c>. Among siblings with the same segment the first keeps it and the n-th gets <c>[n]</c>. <c>/ [ ] %</c> inside a segment are
/// written <c>%2F %5B %5D %25</c>. Ids depend only on keys and order, so they survive a page refresh that rebuilds the same rows.
/// </summary>
internal sealed class PageIndex
{
    private readonly Dictionary<Row, PageItem> _byRow = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, PageItem> _byId = new(StringComparer.Ordinal);

    private PageIndex(PageModel page)
    {
        Page = page;
        var top = new SiblingNames();
        if (page.Primary is { } primary) Add(new PageItem(top.Name("primary"), primary, null, RowPlace.Primary, null));
        foreach (var group in page.Groups)
        {
            var groupId = top.Name(Escape(group.HeaderKey is { Length: > 0 } k ? k : "group"));
            Groups.Add(new PageGroupItem(groupId, group));
            var names = new SiblingNames();
            foreach (var row in group.Rows) Walk(row, groupId, names, RowPlace.Group, null);
        }
    }

    public PageModel Page { get; }
    public List<PageGroupItem> Groups { get; } = new();
    public IEnumerable<PageItem> Items => _byId.Values;

    public static PageIndex Of(PageModel page) => new(page);

    public PageItem? Find(string id) => _byId.GetValueOrDefault(id);
    public PageItem? ItemOf(Row row) => _byRow.GetValueOrDefault(row);

    /// <summary>The children of an expander item, in page order (not its header row).</summary>
    public IEnumerable<PageItem> ChildrenOf(PageItem expander) => expander.Row is ExpanderRow x ? x.Children.Select(c => _byRow[c]) : Enumerable.Empty<PageItem>();

    private void Walk(Row row, string parentId, SiblingNames names, RowPlace place, string? holderKey)
    {
        var id = parentId + "/" + names.Name(Escape(Segment(row)));
        Add(new PageItem(id, row, parentId, place, holderKey));
        if (row is ExpanderRow expander)
        {
            if (expander.HeaderRow is { } head) Add(new PageItem(id + "/@header", head, id, RowPlace.HeaderRow, expander.HeaderKey));
            var children = new SiblingNames();
            foreach (var child in expander.Children) Walk(child, id, children, RowPlace.Child, expander.HeaderKey);
        }
    }

    private void Add(PageItem item)
    {
        _byRow.TryAdd(item.Row, item);
        _byId.TryAdd(item.Id, item);
    }

    internal static string Segment(Row row) => row.HeaderKey is { Length: > 0 } key ? key : row is CustomRow custom ? "custom:" + custom.ControlId : "row";

    internal static string Escape(string segment) => segment.Replace("%", "%25").Replace("/", "%2F").Replace("[", "%5B").Replace("]", "%5D");

    private sealed class SiblingNames
    {
        private readonly Dictionary<string, int> _seen = new(StringComparer.Ordinal);

        public string Name(string segment)
        {
            int n = _seen.TryGetValue(segment, out var count) ? count + 1 : 1;
            _seen[segment] = n;
            return n == 1 ? segment : $"{segment}[{n}]";
        }
    }
}

/// <summary>Reads a page into JSON and converts values between JSON and rows. Call on the UI thread (the window reads the same instances there).</summary>
internal static class PageView
{
    /// <summary>Buttons pressed through the agent layer in this run: their Revert is allowed (the window tracks its own presses the same way, per row instance).</summary>
    internal static readonly ConditionalWeakTable<ButtonRow, object> PressedButtons = new();

    /// <summary>The last value change the agent layer made through an editor: the editor, the value before and the value set.</summary>
    internal static readonly ConditionalWeakTable<object, object?[]> LastAgentSet = new();

    /// <summary>The page the window shows: the live page, else the last one (rows of a module that is off).</summary>
    public static PageModel? PageOf(ModuleEntry e) => e.Page ?? e.LastPage;

    public static JsonObject Page(ModuleEntry e, AgentService service)
    {
        bool running = e.Lifecycle == ModuleLifecycle.Running;
        var o = new JsonObject
        {
            ["module"] = new JsonObject
            {
                ["id"] = e.Id,
                ["name"] = e.DisplayName,
                ["state"] = e.Bay.State.ToString().ToLowerInvariant(),
                ["running"] = running,
            },
        };
        var page = PageOf(e);
        if (page is null)
        {
            o["has_page"] = false;
            return o;
        }
        o["has_page"] = true;
        var index = PageIndex.Of(page);
        o["state_line"] = page.Summary?.StateLine is { } line ? Read(e, running, () => e.Localisation.Resolve(line.Value), "") : null;
        o["primary"] = page.Primary is { } primary ? RowJson(e, index, index.ItemOf(primary)!, running) : null;
        var groups = new JsonArray();
        foreach (var g in index.Groups)
        {
            var rows = new JsonArray();
            foreach (var row in g.Group.Rows) rows.Add(RowJson(e, index, index.ItemOf(row)!, running));
            groups.Add(new JsonObject { ["id"] = g.Id, ["header"] = T(e, g.Group.HeaderKey), ["rows"] = rows });
        }
        o["groups"] = groups;
        o["links"] = new JsonArray(page.Links.Select(l => (JsonNode)new JsonObject { ["text"] = T(e, l.TextKey), ["url"] = l.Url }).ToArray());
        return o;
    }

    /// <summary>The rows of a page as a flat list for <c>describe</c>: id, kind, header, writable.</summary>
    public static JsonArray RowList(ModuleEntry e)
    {
        var list = new JsonArray();
        if (PageOf(e) is not { } page) return list;
        bool running = e.Lifecycle == ModuleLifecycle.Running;
        var index = PageIndex.Of(page);
        foreach (var item in Ordered(index))
        {
            var kind = Kind(item.Row);
            var o = new JsonObject { ["id"] = item.Id, ["kind"] = kind, ["header"] = T(e, item.Row.HeaderKey) };
            if (kind != "custom") o["writable"] = running && IsWritableKind(item.Row) && Read(e, running, () => item.Row.Enabled.Value, false);
            list.Add(o);
        }
        return list;
    }

    private static IEnumerable<PageItem> Ordered(PageIndex index)
    {
        IEnumerable<PageItem> Deep(PageItem item)
        {
            yield return item;
            if (item.Row is ExpanderRow x)
            {
                if (x.HeaderRow is { } head && index.ItemOf(head) is { } h) yield return h;
                foreach (var child in index.ChildrenOf(item)) foreach (var d in Deep(child)) yield return d;
            }
        }
        if (index.Page.Primary is { } p) yield return index.ItemOf(p)!;
        foreach (var g in index.Groups) foreach (var row in g.Group.Rows) foreach (var d in Deep(index.ItemOf(row)!)) yield return d;
    }

    public static string Kind(Row row) => row switch
    {
        ToggleRow => "toggle",
        ChoiceRow => "choice",
        NumberRow => "number",
        TextRow => "text",
        ShortcutRow => "shortcut",
        ButtonRow => "button",
        ValueRow => "value",
        ReadingRow => "reading",
        ExpanderRow => "expander",
        InfoRow => "info",
        CustomRow => "custom",
        _ => "unknown",
    };

    public static bool IsValueKind(Row row) => row is ToggleRow or ChoiceRow or NumberRow or TextRow or ShortcutRow;
    public static bool IsWritableKind(Row row) => IsValueKind(row) || row is ButtonRow;

    /// <summary>A module key in the current language; empty for an empty key.</summary>
    public static string T(ModuleEntry e, string? key) => string.IsNullOrEmpty(key) ? "" : e.Localisation.T(key);

    /// <summary>Reads a module value: inside the fault boundary while the module runs (a getter that throws faults it, as in the window); a stopped module's last page is read plainly.</summary>
    public static TValue Read<TValue>(ModuleEntry e, bool running, Func<TValue> read, TValue fallback)
    {
        if (running) return e.InvokeFor("agent read", read, fallback);
        try { return read(); } catch (Exception) { return fallback; }
    }

    private static JsonObject RowJson(ModuleEntry e, PageIndex index, PageItem item, bool running)
    {
        var row = item.Row;
        var kind = Kind(row);
        var o = new JsonObject { ["id"] = item.Id, ["kind"] = kind, ["header"] = T(e, row.HeaderKey) };
        if (row is CustomRow)
        {
            // window-only: the module's own control; nothing of its content ever leaves through this layer
            o["window_only"] = true;
            return o;
        }
        if (row.DescriptionKey is { Length: > 0 } dk) o["description"] = T(e, dk);
        if (row.HelpKey is { Length: > 0 } hk) o["help"] = T(e, hk);
        if (row.Line is { } line)
        {
            var text = Read(e, running, () => e.Localisation.Resolve(line.Value), "");
            if (text.Length > 0) o["line"] = text;
        }
        bool enabled = Read(e, running, () => row.Enabled.Value, false);
        o["enabled"] = enabled;
        o["writable"] = running && enabled && IsWritableKind(row);
        switch (row)
        {
            case ToggleRow t:
                o["value"] = Read(e, running, () => t.Value.Value, false);
                ValueState(e, o, running, () => RowEditors.For(e, t), ApplyMode.Immediate);
                break;
            case ChoiceRow c:
                o["value"] = Read(e, running, () => c.Value.Value, "");
                o["options"] = new JsonArray(c.Options.Select(opt => (JsonNode)new JsonObject { ["id"] = opt.Id, ["label"] = T(e, opt.LabelKey) }).ToArray());
                ValueState(e, o, running, () => RowEditors.For(e, c), ApplyMode.Immediate);
                break;
            case NumberRow n:
                o["value"] = Read(e, running, () => n.Value.Value, double.NaN) is var d && double.IsFinite(d) ? d : null;
                o["min"] = n.Minimum;
                o["max"] = n.Maximum;
                o["step"] = n.Step;
                o["unit"] = Unit(n.Unit);
                ValueState(e, o, running, () => RowEditors.For(e, n), n.Apply);
                break;
            case TextRow x:
                o["value"] = Read(e, running, () => x.Value.Value, "");
                if (x.MaxLength > 0) o["max_length"] = x.MaxLength;
                if (x.PlaceholderKey is { Length: > 0 } pk) o["placeholder"] = T(e, pk);
                ValueState(e, o, running, () => RowEditors.For(e, x), x.Apply);
                break;
            case ShortcutRow s:
                o["value"] = Read(e, running, () => s.Value.Value, null)?.ToString();
                ValueState(e, o, running, () => RowEditors.For(e, s), s.Apply);
                break;
            case ButtonRow b:
                o["button"] = T(e, b.ButtonKey);
                if (b.RevertAsync is not null) o["revert_label"] = b.RevertButtonKey is { Length: > 0 } rk ? T(e, rk) : e.Host.Languages.T("core.revert.generic");
                if (b.ConfirmKey is { Length: > 0 } && !b.ChangesHardware) o["confirm"] = ConfirmText(e, item);
                o["can_revert"] = b.RevertAsync is not null && (b.HardwareEffect?.Revertible ?? true) && PressedButtons.TryGetValue(b, out _);
                break;
            case ValueRow v:
                o["value"] = Read(e, running, () => v.Value.Value, "");
                break;
            case ReadingRow r:
            {
                var sample = e.Host.Metrics.Latest(r.Metric);
                bool available = ReadingFormat.IsAvailable(sample);
                o["metric"] = r.Metric.Value;
                o["value"] = available ? sample!.Value : null;
                o["unit"] = Unit(sample?.Unit ?? e.Host.Metrics.UnitOf(r.Metric));
                o["text"] = ReadingFormat.Format(e.Host.Languages, r, sample);
                o["available"] = available;
                break;
            }
            case InfoRow i:
                o["severity"] = i.Severity.ToString().ToLowerInvariant();
                o["open"] = Read(e, running, () => i.IsOpen.Value, false);
                break;
            case ExpanderRow x:
                if (x.HeaderRow is { } head && index.ItemOf(head) is { } headItem) o["header_row"] = RowJson(e, index, headItem, running);
                o["children"] = new JsonArray(index.ChildrenOf(item).Select(child => (JsonNode)RowJson(e, index, child, running)).ToArray());
                break;
        }
        o["effect"] = row.HardwareEffect is { } effect ? EffectJson(e, effect) : null;
        return o;
    }

    private static void ValueState<TValue>(ModuleEntry e, JsonObject o, bool running, Func<ValueEditor<TValue>> editor, ApplyMode mode)
    {
        o["apply"] = mode == ApplyMode.Immediate ? "immediate" : "apply_revert";
        if (!running) { o["can_revert"] = false; o["draft_pending"] = false; return; }
        var ed = editor();
        o["can_revert"] = ed.CanRevert;
        o["draft_pending"] = ed.IsDirty;
    }

    public static JsonObject EffectJson(ModuleEntry e, HardwareEffect effect) => new()
    {
        ["text"] = T(e, effect.DescriptionKey),
        ["kind"] = KindWord(effect.Kind),
        ["revertible"] = effect.Revertible,
        ["safe_revert"] = effect.SafeRevert,
        ["revert_text"] = effect.RevertDescriptionKey is { Length: > 0 } rk ? T(e, rk) : null,
    };

    public static string KindWord(EffectKind kind) => kind == EffectKind.SystemSetting ? "system_setting" : "hardware";

    public static string Unit(MetricUnit unit) => unit.ToString().ToLowerInvariant();

    /// <summary>The question of a button's <c>ConfirmKey</c>, with <c>{0}</c> the expander that holds it, else the row's own header (as the window asks it).</summary>
    public static string ConfirmText(ModuleEntry e, PageItem item)
    {
        var b = (ButtonRow)item.Row;
        var holder = item.HolderKey is { Length: > 0 } hk ? T(e, hk) : T(e, b.HeaderKey);
        return e.Localisation.Resolve(new LocalisedText(b.ConfirmKey!, new object[] { holder }));
    }

    // ---------------------------------------------------------------- values

    /// <summary>The row's current value as an object (bool, string, double, gesture or null).</summary>
    public static object? Current(ModuleEntry e, Row row) => row switch
    {
        ToggleRow t => Read(e, true, () => t.Value.Value, false),
        ChoiceRow c => Read(e, true, () => c.Value.Value, ""),
        NumberRow n => Read(e, true, () => n.Value.Value, double.NaN),
        TextRow x => Read(e, true, () => x.Value.Value, ""),
        ShortcutRow s => Read(e, true, () => s.Value.Value, null),
        _ => null,
    };

    /// <summary>A value as JSON (bool, option id, number, text, shortcut text or null).</summary>
    public static JsonNode? Json(object? value) => value switch
    {
        null => null,
        bool b => b,
        double d => double.IsFinite(d) ? d : null,
        string s => s,
        HotkeyGesture g => g.ToString(),
        _ => value.ToString(),
    };

    /// <summary>A value as the window and the approval dialog write it (the same words as the Core editors' own formatter).</summary>
    public static string Display(ModuleEntry e, Row row, object? value) => row switch
    {
        ToggleRow => e.Host.Languages.T(value is true ? "core.value.on" : "core.value.off"),
        ChoiceRow c => c.Options.FirstOrDefault(o => o.Id == value as string) is { } option ? T(e, option.LabelKey) : value as string ?? "",
        NumberRow => value is double d ? d.ToString("0.###", CultureInfo.InvariantCulture) : "",
        TextRow => value as string ?? "",
        ShortcutRow => value is HotkeyGesture g ? g.ToString() : e.Host.Languages.T("core.value.unbound"),
        _ => value?.ToString() ?? "",
    };

    /// <summary>
    /// Converts a JSON value for a value row and checks it the way the row's editor will (range, option, length, the module's own Validate inside its
    /// boundary). False with a message when it is refused.
    /// </summary>
    public static bool TryInput(ModuleEntry e, Row row, JsonNode? input, out object? value, out string error)
    {
        value = null;
        error = "";
        string? text = input is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        switch (row)
        {
            case ToggleRow:
                if (input is JsonValue jb && jb.TryGetValue<bool>(out var b)) { value = b; return true; }
                if (text?.Trim().ToLowerInvariant() is "true" or "on") { value = true; return true; }
                if (text?.Trim().ToLowerInvariant() is "false" or "off") { value = false; return true; }
                error = "A switch takes true or false.";
                return false;
            case ChoiceRow c:
            {
                var id = text ?? (input is JsonValue jn && jn.TryGetValue<double>(out var num) ? num.ToString(CultureInfo.InvariantCulture) : null);
                if (id is not null && c.Options.Any(o => o.Id == id)) { value = id; return true; }
                error = "Not an option of this row. Options: " + string.Join(", ", c.Options.Select(o => o.Id)) + ".";
                return false;
            }
            case NumberRow n:
            {
                double d;
                if (input is JsonValue jd && jd.TryGetValue<double>(out var parsed)) d = parsed;
                else if (text is not null && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var fromText)) d = fromText;
                else { error = "A number row takes a number."; return false; }
                if (double.IsNaN(d) || d < n.Minimum || d > n.Maximum) { error = $"Enter a value from {n.Minimum.ToString(CultureInfo.InvariantCulture)} to {n.Maximum.ToString(CultureInfo.InvariantCulture)}."; return false; }
                if (n.Validate is { } validate && ModuleCheck(e, () => validate(d)) is { } problem) { error = problem; return false; }
                value = d;
                return true;
            }
            case TextRow x:
            {
                var t = text ?? (input is JsonValue other ? other.ToJsonString() : null);
                if (t is null) { error = "A text row takes a text."; return false; }
                if (x.MaxLength > 0 && t.Length > x.MaxLength) { error = $"Use at most {x.MaxLength} characters."; return false; }
                if (x.Validate is { } validate && ModuleCheck(e, () => validate(t)) is { } problem) { error = problem; return false; }
                value = t;
                return true;
            }
            case ShortcutRow:
                if (input is null || text is { Length: 0 }) { value = null; return true; }
                if (text is not null && HotkeyGesture.TryParse(text, out var gesture)) { value = gesture; return true; }
                error = "A shortcut takes a chord such as Ctrl+Alt+F5, or null to clear it.";
                return false;
            default:
                error = $"A {Kind(row)} row has no value to set.";
                return false;
        }
    }

    // The module's own Validate, inside its boundary: an error text or null. A Validate that throws faults the module (as the editor does).
    private static string? ModuleCheck(ModuleEntry e, Func<LocalisedText?> validate)
    {
        LocalisedText? result = null;
        if (!e.Invoke("Validate", () => result = validate())) return e.Host.Languages.T("core.edit.failed");
        return result is { IsEmpty: false } text ? e.Localisation.Resolve(text) : null;
    }
}
