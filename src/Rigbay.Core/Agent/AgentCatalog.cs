// Every op of the agent protocol, as data: what `describe` returns, what `rigbay help` prints, what AG2 turns into MCP tools.
// No dependencies: compiled into Rigbay.Core and linked into Rigbay.Cli. A test fails when an op has a handler but no entry here, or the reverse.

namespace Rigbay.Core.Agent;

/// <summary>Whether an op needs the owner's approval.</summary>
public enum OpKind
{
    /// <summary>Never asks and changes nothing worth asking about (hello, show the window, wait for a request).</summary>
    Free,
    /// <summary>Reads; never asks.</summary>
    Read,
    /// <summary>Changes something; the owner approves every request in the Rigbay window.</summary>
    Write,
    /// <summary>A read when the module declared the verb read-only, otherwise a write (verbs.run).</summary>
    ReadOrWrite,
}

/// <summary>One argument of an op.</summary>
/// <param name="Name">The key in <c>args</c> (snake_case) and the CLI option <c>--name</c>.</param>
/// <param name="Type"><c>string</c>, <c>integer</c>, <c>number</c>, <c>boolean</c>, <c>value</c> (any JSON value), <c>string[]</c>, <c>object</c>, <c>object[]</c>.</param>
/// <param name="Required">Whether the op refuses to run without it.</param>
/// <param name="Help">One line for people and agents.</param>
public sealed record OpArg(string Name, string Type, bool Required, string Help)
{
    /// <summary>On the CLI the argument may be given as the next bare word, in the order of the op's positional arguments.</summary>
    public bool Positional { get; init; }

    /// <summary>A <c>string[]</c> argument that takes every remaining bare word on the CLI.</summary>
    public bool Rest { get; init; }

    /// <summary>The allowed values, or null for any.</summary>
    public IReadOnlyList<string>? Values { get; init; }
}

/// <summary>One op.</summary>
/// <param name="Name">The op name in a request (<c>page.set</c>).</param>
/// <param name="Kind">Read, write or free.</param>
/// <param name="Summary">One line: what it does.</param>
/// <param name="Returns">What <c>data</c> holds on success.</param>
/// <param name="Args">The arguments, positional ones first in their CLI order.</param>
public sealed record OpInfo(string Name, OpKind Kind, string Summary, string Returns, IReadOnlyList<OpArg> Args)
{
    /// <summary>The CLI words: the name with dots as spaces (<c>rigbay page set</c>).</summary>
    public string Cli => Name.Replace('.', ' ');

    /// <summary>True for an op that only <c>rigbay.exe</c> runs (it starts Rigbay, so there is no pipe yet).</summary>
    public bool CliOnly { get; init; }
}

public static class AgentCatalog
{
    static OpArg Pos(string name, string type, string help, bool required = true) => new(name, type, required, help) { Positional = true };
    static OpArg Opt(string name, string type, string help) => new(name, type, false, help);
    static OpArg Module(bool required = true) => Pos("module", "string", "Module id (see modules.list).", required);
    static OpArg Row() => Pos("row", "string", "Row id from page.get: group key / row key, for example group.performance/row.light.header, or primary.");
    static OpInfo Op(string name, OpKind kind, string summary, string returns, params OpArg[] args) => new(name, kind, summary, returns, args);

    /// <summary>Every op, in the order <c>describe</c> and the help list them.</summary>
    public static IReadOnlyList<OpInfo> Ops { get; } = new[]
    {
        Op("hello", OpKind.Free, "Protocol and app versions, language, whether agents are allowed. Answers even when agents are switched off.",
            "protocol, app_version, host_api, abstractions, language, agents_allowed, pid"),
        Op("status", OpKind.Read, "Rigbay at a glance: versions, language, modules by state, restart needed, module operation, the agent request waiting for the owner.",
            "app_version, host_api, language, modules{total,running,off,failed,unsupported}, restart_required, operation, pending_request, window"),
        Op("describe", OpKind.Read, "Everything an agent needs: every op with its arguments, the error codes, and per running module its verbs and page row ids.",
            "protocol, ops[], errors[], modules[]{id,name,state,verbs[],rows[]}", Module(required: false)),

        Op("modules.list", OpKind.Read, "Installed modules with state, version, reason, what they declare they use.",
            "modules[]{id,name,version,lifecycle,state,reason,enabled_by_user,pending,declares,host_api,has_page}"),
        Op("modules.catalog", OpKind.Read, "The module registry as the Modules page shows it: available, installed, updates, the running operation.",
            "registry{state,checked_at,offline}, available[], installed[], operation, failures[]"),
        Op("modules.check", OpKind.Read, "Asks the registry for the module list now (one network request, as the Modules page Check button), then returns the catalog.",
            "same as modules.catalog"),
        Op("modules.install", OpKind.Write, "Installs a module from the configured registry, by id (no file or URL). Takes effect after a restart.",
            "id, version, restart_required", Pos("id", "string", "Module id in the registry.")),
        Op("modules.update", OpKind.Write, "Updates an installed module to the registry's newer release. Takes effect after a restart.",
            "id, version, restart_required", Pos("id", "string", "Installed module id.")),
        Op("modules.remove", OpKind.Write, "Removes an installed module. Takes effect after a restart.",
            "id, restart_required", Pos("id", "string", "Installed module id.")),
        Op("modules.rollback", OpKind.Write, "Goes back to the kept previous version of a module. Takes effect after a restart.",
            "id, restart_required", Pos("id", "string", "Installed module id.")),
        Op("modules.undo", OpKind.Write, "Undoes an install, update, removal or rollback that waits for the restart.",
            "id", Pos("id", "string", "Module id with a waiting change.")),
        Op("modules.enable", OpKind.Write, "Turns a module on (and keeps it on at the next start).",
            "id, lifecycle", Pos("id", "string", "Installed module id.")),
        Op("modules.disable", OpKind.Write, "Turns a module off (and keeps it off at the next start).",
            "id, lifecycle", Pos("id", "string", "Installed module id.")),

        Op("page.get", OpKind.Read, "A module's page as the window shows it: every row with its id, kind, texts, value, options, limits, effect. Custom rows are window-only.",
            "module{id,name,state,running}, state_line, primary, groups[]{id,header,rows[]}, links[]", Module()),
        Op("page.set", OpKind.Write, "Sets one value row (toggle, choice, number, text, shortcut) through the same editor the window uses.",
            "row, value, adjusted, changed",
            Module(), Row(), Pos("value", "value", "New value: true/false, an option id, a number, a text, a shortcut like Ctrl+Alt+F5 or null."),
            Opt("expect", "value", "The value you believe is current; conflict when it differs.")),
        Op("page.press", OpKind.Write, "Presses one button row.", "row, message", Module(), Row()),
        Op("page.revert", OpKind.Write, "Reverts a row's last applied change (a value row's previous value, or a button's revert action).",
            "row, value, message", Module(), Row()),
        Op("page.apply", OpKind.Write, "A change set on one module: up to 16 actions run in order after one approval; stops at the first failure.",
            "steps[]{index,action,row,ran,ok,code,message,value}", Module(),
            new OpArg("actions", "object[]", true, "Ordered actions: {\"do\":\"set\",\"row\":id,\"value\":v,\"expect\":v?} | {\"do\":\"press\",\"row\":id} | {\"do\":\"revert\",\"row\":id} | {\"do\":\"verb\",\"verb\":name,\"args\":[...]}.")),

        Op("verbs.list", OpKind.Read, "The verbs of running modules with what they declare (access, usage, effect, preview, undo).",
            "verbs[]{module,verb,description,usage,access,effect,effect_kind,has_preview,undo_verb}", Module(required: false)),
        Op("verbs.run", OpKind.ReadOrWrite, "Runs a module verb. A verb declared read-only runs at once; any other verb asks the owner first.",
            "exit_code, output", Module(), Pos("verb", "string", "Verb name (see verbs.list)."),
            new OpArg("args", "string[]", false, "The verb's arguments.") { Positional = true, Rest = true }),

        Op("metrics.list", OpKind.Read, "Every metric on the bus: id, label, unit, owner module.",
            "metrics[]{id,label,description,unit,owner,available,format_hint}", Pos("prefix", "string", "Only ids that start with this text.", required: false)),
        Op("metrics.get", OpKind.Read, "Latest values. With fresh, asks the modules for new readings first, the way an open page does.",
            "values[]{id,value,unit,text,time,age_ms,available,source}",
            new OpArg("ids", "string[]", true, "Metric ids, or prefixes ending in * (cpu.*).") { Positional = true, Rest = true },
            Opt("fresh", "number", "Seconds (0 to 10) to wait for a new sample of each id while subscribed.")),
        Op("metrics.history", OpKind.Read, "The last minutes of readings the host keeps (10 minutes, one point per 2 s slot).",
            "slot_seconds, series[]{id,unit,points[[time,value]]}",
            new OpArg("ids", "string[]", true, "Metric ids (at most 16).") { Positional = true, Rest = true },
            Opt("minutes", "integer", "1 to 10, default 10.")),

        Op("logs.get", OpKind.Read, "Recent log entries (the last 500 the app keeps in memory), filtered and paged.",
            "entries[]{time,level,source,message,exception}, next_since",
            Opt("source", "string", "host, agent, or a module id."),
            new OpArg("level", "string", false, "Lowest level shown.") { Values = new[] { "debug", "info", "warn", "error" } },
            Opt("tail", "integer", "How many of the newest entries, 1 to 500 (default 100)."),
            Opt("since", "string", "Only entries after this time (ISO 8601), for example next_since of the previous page.")),

        Op("settings.get", OpKind.Read, "Everything the Settings page shows.",
            "language, languages[], theme, start_with_windows, check_daily, release_memory_in_tray, release_memory_delay_seconds, log_level, tray_tip, hotkeys[], allow_agents"),
        Op("settings.set", OpKind.Write, "Changes one setting the way its Settings control does. allow_agents cannot be changed here.",
            "key, value",
            Pos("key", "string", "language, theme, start_with_windows, check_daily, release_memory_in_tray, release_memory_delay_seconds, log_level, tray_tip, hotkey:<module>.<action>."),
            Pos("value", "value", "The new value (tray_tip: an object {mode, show_title, items}; a hotkey: Ctrl+Alt+F5 or null).")),

        Op("plans.list", OpKind.Read, "Approved plans (H1) and their open runs.",
            "trusted, untrusted_reason, approvals[], runs[]"),
        Op("plans.revoke", OpKind.Write, "Revokes the owner's approval of a plan.",
            "plan, revoked", Pos("plan", "string", "<owner module>/<plan id>, as plans.list shows it.")),

        Op("app.show", OpKind.Free, "Brings the Rigbay window forward.", "shown"),
        Op("app.restart", OpKind.Write, "Restarts Rigbay (as Restart now: waiting module changes are applied).", "restarting"),
        Op("app.quit", OpKind.Write, "Quits Rigbay (as Quit in the tray: modules shut down).", "quitting"),
        new OpInfo("app.start", OpKind.Free, "rigbay.exe only: starts Rigbay when it is not running (the Start with Windows task if there is one, else Rigbay.App.exe) and waits for hello.",
            "same as hello", new[] { Opt("app_args", "string", "With --pipe-suffix only: extra arguments for the test instance.") }) { CliOnly = true },

        Op("wait", OpKind.Free, "Waits again for a request that answered pending, and returns its final reply.",
            "the reply of the original op", Pos("request", "string", "The id from data.request of the pending reply.")),
        Op("cancel", OpKind.Free, "Withdraws a request that still waits for the owner: the dialog closes.",
            "request, cancelled", Pos("request", "string", "The id from data.request of the pending reply.")),
    };

    /// <summary>The op with this name, or null.</summary>
    public static OpInfo? Find(string? name) => name is null ? null : Ops.FirstOrDefault(o => o.Name == name);

    /// <summary>
    /// The op that the first words of a command line name (<c>page set ...</c> is <c>page.set</c>, <c>hello</c> is <c>hello</c>); <paramref name="used"/>
    /// is how many words that took. Null when the words name no op.
    /// </summary>
    public static OpInfo? FindByWords(IReadOnlyList<string> words, out int used)
    {
        used = 0;
        if (words.Count >= 2 && Find(words[0] + "." + words[1]) is { } two) { used = 2; return two; }
        if (words.Count >= 1 && Find(words[0]) is { } one && !one.Name.Contains('.')) { used = 1; return one; }
        return null;
    }
}
