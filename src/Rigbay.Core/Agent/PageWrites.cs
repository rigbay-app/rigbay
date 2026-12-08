using System.Text.Json.Nodes;
using Rigbay.Abstractions;

namespace Rigbay.Core.Agent;

/// <summary>One action of a page write, checked: the dialog block, the action to run, the audit words.</summary>
internal sealed record PreparedAction(AgentChange Change, AgentAction Action, string AuditTarget, string? AuditValue);

/// <summary>
/// Page writes through the same Core editors as the window (AG-DESIGN section 5): <c>RowEditors.For</c> (one editor per row instance, shared with
/// the window), <c>SubmitAsync</c> with the "header: old → new" detail the window passes, <c>InvokeButtonAsync</c>, <c>RevertAsync</c>,
/// <c>RevertButtonAsync</c>. Everything is checked before the owner is asked, and checked again when it runs.
/// </summary>
internal static class PageWrites
{
    public const int MaxActions = 16;

    /// <summary>Checks one action (on the UI thread) and prepares it. Throws <see cref="AgentException"/> for a request that would be refused.</summary>
    public static PreparedAction Prepare(AgentService service, ModuleEntry e, JsonObject spec)
    {
        var what = spec["do"] is JsonValue d && d.TryGetValue<string>(out var s) ? s : null;
        return what switch
        {
            "set" => PrepareSet(e, RowId(spec), spec["value"], spec.ContainsKey("expect"), spec["expect"]),
            "press" => PreparePress(e, RowId(spec)),
            "revert" => PrepareRevert(e, RowId(spec)),
            "verb" => throw new AgentException(AgentErrors.Internal, "verb actions are prepared by PrepareVerb"),
            _ => throw new AgentException(AgentErrors.BadArgs, "Each action needs \"do\": set, press, revert or verb."),
        };
    }

    private static string RowId(JsonObject spec) =>
        spec["row"] is JsonValue v && v.TryGetValue<string>(out var id) && id.Length > 0 ? id : throw new AgentException(AgentErrors.BadArgs, "The action needs \"row\": a row id from page.get.");

    private static (PageModel Page, PageItem Item) Resolve(ModuleEntry e, string rowId)
    {
        if (e.Lifecycle != ModuleLifecycle.Running) throw new AgentException(AgentErrors.ModuleNotRunning, $"The module '{e.Id}' is not running.");
        var page = e.Page ?? throw new AgentException(AgentErrors.NotFound, $"The module '{e.Id}' has no page.");
        var item = PageIndex.Of(page).Find(rowId) ?? throw new AgentException(AgentErrors.NotFound, $"The page of '{e.Id}' has no row '{rowId}'. page.get lists the row ids.");
        return (page, item);
    }

    private static void EnsureEnabled(ModuleEntry e, Row row, string rowId)
    {
        if (PageView.Read(e, true, () => row.Enabled.Value, false)) return;
        var reason = row.Line is { } line ? PageView.Read(e, true, () => e.Localisation.Resolve(line.Value), "") : "";
        if (reason.Length == 0 && row.DescriptionKey is { Length: > 0 } dk) reason = PageView.T(e, dk);
        throw new AgentException(AgentErrors.Failed, $"The row '{rowId}' is disabled by its module" + (reason.Length > 0 ? ": " + reason : "."));
    }

    private static string Heading(ModuleEntry e, Row row) => e.DisplayName + " · " + (PageView.T(e, row.HeaderKey) is { Length: > 0 } h ? h : PageView.Kind(row));

    private static IReadOnlyList<string> NoteList(params string?[] notes) => notes.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!).ToArray();

    // ---------------------------------------------------------------- set

    private static PreparedAction PrepareSet(ModuleEntry e, string rowId, JsonNode? input, bool hasExpect, JsonNode? expect)
    {
        var (_, item) = Resolve(e, rowId);
        var row = item.Row;
        if (!PageView.IsValueKind(row)) throw new AgentException(AgentErrors.BadArgs, $"'{rowId}' is a {PageView.Kind(row)} row; set takes a toggle, choice, number, text or shortcut row.");
        EnsureEnabled(e, row, rowId);
        if (!PageView.TryInput(e, row, input, out var value, out var error)) throw new AgentException(AgentErrors.BadArgs, $"'{rowId}': {error}");
        var access = Access(e, row);
        var old = PageView.Current(e, row);
        if (hasExpect)
        {
            if (!PageView.TryInput(e, row, expect, out var expected, out _) && expect is not null) expected = null;
            if (!Equals(expected, old))
                throw new AgentException(AgentErrors.Conflict, $"'{rowId}' is {PageView.Display(e, row, old)} now, not {AgentContext.Show(expect)}.", new JsonObject { ["current"] = PageView.Json(old) });
        }
        if (access.IsDirty) throw new AgentException(AgentErrors.Conflict, $"The window holds an unapplied edit of '{rowId}'; the owner has to apply or discard it first.");

        var header = PageView.T(e, row.HeaderKey);
        var oldText = PageView.Display(e, row, old);
        var newText = PageView.Display(e, row, value);
        var change = new AgentChange(Heading(e, row))
        {
            From = oldText,
            To = newText,
            EffectText = row.HardwareEffect is { } fx ? PageView.T(e, fx.DescriptionKey) : null,
            EffectKind = row.HardwareEffect?.Kind,
            Notes = NoteList(Equals(old, value) ? e.Host.Languages.T("core.agent.same-value") : null),
        };
        var scope = row.HardwareEffect is { } effect ? new ScopeRule(e.Id, effect.Kind, PageView.T(e, effect.DescriptionKey), Revert: false) : null;
        var action = new AgentAction
        {
            Label = "set " + rowId,
            Target = rowId,
            Scope = scope,
            Run = async ct =>
            {
                var (_, now) = Resolve(e, rowId);
                if (PageView.Kind(now.Row) != PageView.Kind(row)) return StepResult.Fail(AgentErrors.Conflict, $"'{rowId}' is not the same kind of row any more.");
                EnsureEnabled(e, now.Row, rowId);
                var acc = Access(e, now.Row);
                if (acc.IsDirty) return StepResult.Fail(AgentErrors.Conflict, $"The window holds an unapplied edit of '{rowId}'.");
                var current = PageView.Current(e, now.Row);
                if (!Equals(current, old))
                    return StepResult.Fail(AgentErrors.Conflict, $"'{rowId}' changed after the owner approved (it was {oldText}, now {PageView.Display(e, now.Row, current)}); nothing was written.",
                        new JsonObject { ["current"] = PageView.Json(current) });
                // the exact change the window's approval dialog would show for this row
                var detail = $"{header}: {oldText} → {newText}";
                var result = await acc.SubmitAsync(value, detail, e.StopToken).ConfigureAwait(false);
                return EditStep(e, now.Row, rowId, result, value, acc, old);
            },
        };
        return new PreparedAction(change, action, rowId, newText);
    }

    private static StepResult EditStep(ModuleEntry e, Row row, string rowId, EditResult result, object? target, IValueAccess access, object? old)
    {
        switch (result.Outcome)
        {
            case EditOutcome.Applied:
            {
                var actual = PageView.Current(e, row);
                PageView.LastAgentSet.AddOrUpdate(access.Editor, new[] { old, actual });
                return StepResult.Done(new JsonObject
                {
                    ["row"] = rowId,
                    ["value"] = PageView.Json(actual),
                    ["text"] = PageView.Display(e, row, actual),
                    ["changed"] = true,
                    ["adjusted"] = !Equals(actual, target),
                });
            }
            case EditOutcome.NothingToDo:
                return StepResult.Done(new JsonObject { ["row"] = rowId, ["value"] = PageView.Json(PageView.Current(e, row)), ["changed"] = false });
            case EditOutcome.Invalid:
                return StepResult.Fail(AgentErrors.BadArgs, result.Message ?? "The value was refused.");
            case EditOutcome.Declined:
                return StepResult.Fail(AgentErrors.Denied, result.Message ?? "The change was not confirmed.");
            default:
                return StepResult.Fail(AgentErrors.Failed, (result.Message ?? "The module failed while applying the change.") + $" The module is now {e.Lifecycle.ToString().ToLowerInvariant()}.");
        }
    }

    // ---------------------------------------------------------------- press

    private static PreparedAction PreparePress(ModuleEntry e, string rowId)
    {
        var (_, item) = Resolve(e, rowId);
        if (item.Row is not ButtonRow b) throw new AgentException(AgentErrors.BadArgs, $"'{rowId}' is a {PageView.Kind(item.Row)} row; press takes a button row.");
        EnsureEnabled(e, b, rowId);
        var header = PageView.T(e, b.HeaderKey);
        var label = PageView.T(e, b.ButtonKey);
        string? confirm = b.ConfirmKey is { Length: > 0 } && !b.ChangesHardware ? PageView.ConfirmText(e, item) : null;
        var change = new AgentChange(Heading(e, b))
        {
            Command = e.Host.Languages.F("core.agent.press", label),
            EffectText = b.HardwareEffect is { } fx ? PageView.T(e, fx.DescriptionKey) : null,
            EffectKind = b.HardwareEffect?.Kind,
            Notes = NoteList(PageView.T(e, b.DescriptionKey), confirm is null ? null : e.Host.Languages.F("core.agent.page-asks", confirm),
                b.HardwareEffect is { Revertible: false } ? e.Host.Languages.T("core.agent.cannot-undo") : null),
        };
        var scope = b.HardwareEffect is { } effect ? new ScopeRule(e.Id, effect.Kind, PageView.T(e, effect.DescriptionKey), Revert: false) : null;
        var action = new AgentAction
        {
            Label = "press " + rowId,
            Target = rowId,
            Scope = scope,
            Run = async ct =>
            {
                var (_, now) = Resolve(e, rowId);
                if (now.Row is not ButtonRow button) return StepResult.Fail(AgentErrors.Conflict, $"'{rowId}' is not a button any more.");
                EnsureEnabled(e, button, rowId);
                string? detail = button.ChangesHardware ? $"{header}: {PageView.T(e, button.ButtonKey)}" : null;
                var result = await RowEditors.InvokeButtonAsync(e, button, e.StopToken, detail).ConfigureAwait(false);
                var message = ResultText(e, result);
                if (result.Succeeded)
                {
                    if (button.RevertAsync is not null) PageView.PressedButtons.AddOrUpdate(button, new object());
                    return StepResult.Done(new JsonObject { ["row"] = rowId, ["message"] = message }, message);
                }
                return result.Message?.Key == "core.approval.declined"
                    ? StepResult.Fail(AgentErrors.Denied, message)
                    : StepResult.Fail(AgentErrors.Failed, message.Length > 0 ? message : "The button's action failed." + (e.Lifecycle == ModuleLifecycle.Faulted ? " The module is now faulted." : ""));
            },
        };
        return new PreparedAction(change, action, rowId, "press " + label);
    }

    // ---------------------------------------------------------------- revert

    private static PreparedAction PrepareRevert(ModuleEntry e, string rowId)
    {
        var (_, item) = Resolve(e, rowId);
        var row = item.Row;
        EnsureEnabled(e, row, rowId);
        var header = PageView.T(e, row.HeaderKey);
        var effect = row.HardwareEffect;
        string? revertText = effect is null ? null : PageView.T(e, effect.RevertDescriptionKey is { Length: > 0 } rk ? rk : effect.DescriptionKey);

        if (row is ButtonRow b)
        {
            if (b.RevertAsync is null || !(b.HardwareEffect?.Revertible ?? true)) throw new AgentException(AgentErrors.BadArgs, $"'{rowId}' has no revert action.");
            if (!PageView.PressedButtons.TryGetValue(b, out _)) throw new AgentException(AgentErrors.Failed, $"Nothing to revert: '{rowId}' was not pressed through rigbay.exe since its page was built.");
            var revertLabel = b.RevertButtonKey is { Length: > 0 } rbk ? PageView.T(e, rbk) : e.Host.Languages.T("core.revert.generic");
            var detail = $"{header}: {revertLabel}";
            var change = new AgentChange(Heading(e, b)) { Command = e.Host.Languages.F("core.agent.revert", revertLabel), EffectText = revertText, EffectKind = effect?.Kind };
            return new PreparedAction(change, new AgentAction
            {
                Label = "revert " + rowId,
                Target = rowId,
                Scope = effect is { SafeRevert: false } ? new ScopeRule(e.Id, effect.Kind, revertText, Revert: true, Detail: detail) : null,
                Run = async ct =>
                {
                    var (_, now) = Resolve(e, rowId);
                    if (now.Row is not ButtonRow button || !ReferenceEquals(button, b)) return StepResult.Fail(AgentErrors.Conflict, $"The page of '{e.Id}' was rebuilt; '{rowId}' has nothing to revert any more.");
                    var result = await RowEditors.RevertButtonAsync(e, button, e.StopToken, detail).ConfigureAwait(false);
                    var message = ResultText(e, result);
                    if (result.Succeeded) { PageView.PressedButtons.Remove(button); return StepResult.Done(new JsonObject { ["row"] = rowId, ["message"] = message }, message); }
                    return result.Message?.Key == "core.approval.declined" ? StepResult.Fail(AgentErrors.Denied, message) : StepResult.Fail(AgentErrors.Failed, message.Length > 0 ? message : "The revert failed.");
                },
            }, rowId, "revert");
        }

        if (!PageView.IsValueKind(row)) throw new AgentException(AgentErrors.BadArgs, $"'{rowId}' is a {PageView.Kind(row)} row; revert takes a value row or a button.");
        var access = Access(e, row);
        if (!access.CanRevert) throw new AgentException(AgentErrors.Failed, $"Nothing to revert: '{rowId}' has no applied change to take back.");
        var current = PageView.Current(e, row);
        var currentText = PageView.Display(e, row, current);
        // The exact previous value is known when the last change of this editor was the agent's own and the value is still the one it set.
        object? previous = null;
        bool known = PageView.LastAgentSet.TryGetValue(access.Editor, out var last) && Equals(last[1], current);
        if (known) previous = last![0];
        string? exactDetail = known ? $"{header}: {currentText} → {PageView.Display(e, row, previous)}" : null;
        var valueChange = new AgentChange(Heading(e, row))
        {
            From = currentText,
            To = known ? PageView.Display(e, row, previous) : null,
            EffectText = revertText,
            EffectKind = effect?.Kind,
            Notes = NoteList(known ? null : e.Host.Languages.T("core.agent.revert-window") + (effect is { SafeRevert: false } ? " " + e.Host.Languages.T("core.agent.revert-second") : "")),
        };
        return new PreparedAction(valueChange, new AgentAction
        {
            Label = "revert " + rowId,
            Target = rowId,
            Scope = known && effect is { SafeRevert: false } ? new ScopeRule(e.Id, effect.Kind, revertText, Revert: true, Detail: exactDetail) : null,
            Run = async ct =>
            {
                var (_, now) = Resolve(e, rowId);
                if (!PageView.IsValueKind(now.Row)) return StepResult.Fail(AgentErrors.Conflict, $"'{rowId}' is not a value row any more.");
                var acc = Access(e, now.Row);
                if (!acc.CanRevert) return StepResult.Fail(AgentErrors.Failed, $"Nothing to revert any more on '{rowId}'.");
                var nowValue = PageView.Current(e, now.Row);
                if (!Equals(nowValue, current)) return StepResult.Fail(AgentErrors.Conflict, $"'{rowId}' changed after the owner approved (it was {currentText}, now {PageView.Display(e, now.Row, nowValue)}); nothing was written.");
                var result = await acc.RevertAsync(e.StopToken).ConfigureAwait(false);
                if (result.Outcome == EditOutcome.Applied) PageView.LastAgentSet.Remove(acc.Editor);
                return result.Outcome switch
                {
                    EditOutcome.Applied => StepResult.Done(new JsonObject { ["row"] = rowId, ["value"] = PageView.Json(PageView.Current(e, now.Row)), ["message"] = result.Message }, result.Message),
                    EditOutcome.NothingToDo => StepResult.Done(new JsonObject { ["row"] = rowId, ["value"] = PageView.Json(PageView.Current(e, now.Row)), ["changed"] = false }),
                    EditOutcome.Declined => StepResult.Fail(AgentErrors.Denied, result.Message ?? "The revert was not confirmed."),
                    _ => StepResult.Fail(AgentErrors.Failed, result.Message ?? "The revert failed."),
                };
            },
        }, rowId, "revert");
    }

    // ---------------------------------------------------------------- verbs

    /// <summary>A verb of a running module as an approved action (a verb that is not declared read-only).</summary>
    public static async Task<PreparedAction> PrepareVerbAsync(RigbayHost host, ModuleEntry e, CommandEntry command, IReadOnlyList<string> args)
    {
        var line = "rigbay " + string.Join(" ", new[] { e.Id, command.Verb }.Concat(args).Select(Quote));
        var info = command.Info;
        string? preview = null;
        if (info?.Preview is { } describe)
        {
            try
            {
                var text = await Task.Run(() => e.InvokeFor("Preview " + command.Verb, () => describe(args), null)).WaitAsync(host.Options.PreviewTimeout).ConfigureAwait(false);
                preview = text is { IsEmpty: false } t ? e.Localisation.Resolve(t) : null;
            }
            catch (TimeoutException) { preview = host.Languages.T("core.agent.preview-late"); }
        }
        var effect = info?.Effect;
        var notes = new List<string>();
        if (preview is not null) notes.Add(preview);
        if (info is null || info.Access == VerbAccess.Unknown) notes.Add(host.Languages.T("core.agent.unknown-access"));
        if (info?.UndoVerb is { Length: > 0 } undo) notes.Add(host.Languages.F("core.agent.undo", $"rigbay {e.Id} {undo}"));
        var change = new AgentChange(e.DisplayName + " · " + command.Verb)
        {
            Command = line,
            EffectText = effect is not null ? PageView.T(e, effect.DescriptionKey) : null,
            EffectKind = effect?.Kind,
            Notes = notes,
        };
        var words = new[] { e.Id, command.Verb }.Concat(args).ToArray();
        var action = new AgentAction
        {
            Label = "verb " + command.Verb,
            Target = command.Verb,
            OnUi = false,                                         // verbs run off the UI thread, as on the command line
            Scope = new ScopeRule(e.Id, effect?.Kind, null, Revert: false),   // H1's rule: the declared kind, any kind when none was declared
            Run = async ct => VerbStep(await host.ExecuteCommandAsync(words, ct).ConfigureAwait(false)),
        };
        return new PreparedAction(change, action, line, null);
    }

    /// <summary>A verb's outcome: exit 0 ok, 2 bad arguments, anything else failed; the output is in the data either way.</summary>
    public static StepResult VerbStep(CommandOutcome outcome)
    {
        var data = new JsonObject { ["exit_code"] = outcome.ExitCode, ["output"] = outcome.Output };
        return outcome.ExitCode switch
        {
            CommandOutcome.Ok => StepResult.Done(data),
            CommandOutcome.UsageOrNotFound => StepResult.Fail(AgentErrors.BadArgs, FirstLine(outcome.Output, "The verb refused its arguments."), data),
            _ => StepResult.Fail(AgentErrors.Failed, FirstLine(outcome.Output, "The verb failed."), data),
        };
    }

    private static string FirstLine(string text, string fallback) => text.Split('\n', 2)[0].Trim() is { Length: > 0 } first ? first : fallback;

    private static string Quote(string word) => word.Length > 0 && word.All(c => !char.IsWhiteSpace(c) && c != '"') ? word : "\"" + word.Replace("\"", "\\\"") + "\"";

    private static string ResultText(ModuleEntry e, ActionResult result) =>
        result.Message is { } m && !string.IsNullOrEmpty(m.Key)
            ? (m.Key.StartsWith("core.", StringComparison.Ordinal) ? e.Host.Languages.F(m.Key, m.Args ?? Array.Empty<object>()) : e.Localisation.Resolve(m))
            : "";

    // ---------------------------------------------------------------- editors without generics at the call site

    internal interface IValueAccess
    {
        object Editor { get; }
        bool IsDirty { get; }
        bool CanRevert { get; }
        Task<EditResult> SubmitAsync(object? value, string detail, CancellationToken cancellationToken);
        Task<EditResult> RevertAsync(CancellationToken cancellationToken);
    }

    private static IValueAccess Access(ModuleEntry e, Row row) => row switch
    {
        ToggleRow t => new EditorAccess<bool>(RowEditors.For(e, t)),
        ChoiceRow c => new EditorAccess<string>(RowEditors.For(e, c)),
        NumberRow n => new EditorAccess<double>(RowEditors.For(e, n)),
        TextRow x => new EditorAccess<string>(RowEditors.For(e, x)),
        ShortcutRow s => new EditorAccess<HotkeyGesture?>(RowEditors.For(e, s)),
        _ => throw new AgentException(AgentErrors.BadArgs, $"A {PageView.Kind(row)} row has no editor."),
    };

    private sealed class EditorAccess<T>(ValueEditor<T> editor) : IValueAccess
    {
        public object Editor => editor;
        public bool IsDirty => editor.IsDirty;
        public bool CanRevert => editor.CanRevert;

        public async Task<EditResult> SubmitAsync(object? value, string detail, CancellationToken cancellationToken)
        {
            try { return await editor.SubmitAsync((T)value!, detail, cancellationToken).ConfigureAwait(false); }
            finally { editor.Discard(); }   // what the window does after every outcome: the control shows the module's value again, no draft is left
        }

        public Task<EditResult> RevertAsync(CancellationToken cancellationToken) => editor.RevertAsync(cancellationToken);
    }
}
