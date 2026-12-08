using System.Text;
using Rigbay.Cli.Mcp;
using Rigbay.Core.Agent;

namespace Rigbay.Cli;

/// <summary>
/// <c>rigbay skill</c>: the agent skill file (SKILL.md) generated from <see cref="AgentCatalog"/> and <see cref="AgentErrors"/>, the same data
/// <c>describe</c> returns for the built-in ops. Module verbs, page rows and metric ids are not in it: they differ per machine and an agent
/// finds them at run time with <c>rigbay describe --json</c>. docs/agent-skill/SKILL.md is this output; a test fails when the two differ.
/// </summary>
internal static class Skill
{
    /// <summary>One example per op: the words after <c>rigbay &lt;command&gt;</c>. An op without an entry gets its usage line as the example
    /// (and a test asks for an entry).</summary>
    internal static readonly IReadOnlyDictionary<string, string> Examples = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["hello"] = "--json",
        ["status"] = "--json",
        ["describe"] = "--json",
        ["modules.list"] = "--json",
        ["modules.catalog"] = "--json",
        ["modules.check"] = "--json",
        ["modules.install"] = "<id> --json",
        ["modules.update"] = "<id> --json",
        ["modules.remove"] = "<id> --json",
        ["modules.rollback"] = "<id> --json",
        ["modules.undo"] = "<id> --json",
        ["modules.enable"] = "<id> --json",
        ["modules.disable"] = "<id> --json",
        ["page.get"] = "<module> --json",
        ["page.set"] = "<module> <row> <value> --expect <current value> --json",
        ["page.press"] = "<module> <row> --json",
        ["page.revert"] = "<module> <row> --json",
        ["page.apply"] = "--args-file change.json --json",
        ["verbs.list"] = "<module> --json",
        ["verbs.run"] = "<module> <verb> [args...] --json",
        ["metrics.list"] = "cpu. --json",
        ["metrics.get"] = "cpu.* --fresh 2 --json",
        ["metrics.history"] = "<metric id> --minutes 5 --json",
        ["logs.get"] = "--source agent --level warn --tail 50 --json",
        ["settings.get"] = "--json",
        ["settings.set"] = "theme dark --json",
        ["plans.list"] = "--json",
        ["plans.revoke"] = "<owner module>/<plan id> --json",
        ["app.show"] = "--json",
        ["app.restart"] = "--json",
        ["app.quit"] = "--json",
        ["app.start"] = "--json",
        ["wait"] = "<request> --wait 120 --json",
        ["cancel"] = "<request> --json",
    };

    /// <summary>Extra lines under one command.</summary>
    static readonly IReadOnlyDictionary<string, string> Notes = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["describe"] = "`rigbay describe <module> --json` narrows it to one module. Module ids, verbs and row ids come from here.",
        ["page.set"] = "Values: true/false for a toggle, an option id for a choice, a number, a text, a shortcut like Ctrl+Alt+F5, or null. " +
                       "Pass `--expect` with the value you read, so a value that changed in between is a `conflict` instead of an overwrite.",
        ["page.apply"] = "change.json holds the whole args object: `{\"module\":\"<module>\",\"actions\":[{\"do\":\"set\",\"row\":\"<row>\",\"value\":true}," +
                         "{\"do\":\"press\",\"row\":\"<row>\"}]}`. One approval for up to 16 actions; `--args -` reads it from stdin.",
        ["verbs.run"] = "`rigbay verbs list <module> --json` says which verbs are read-only (they run at once); any other verb asks the owner.",
        ["settings.set"] = "Keys: language, theme (system, light, dark), start_with_windows, check_daily, release_memory_in_tray, " +
                           "release_memory_delay_seconds, log_level (debug, info, warn, error), tray_tip (an object), hotkey:<module>.<action>. " +
                           "allow_agents cannot be set: only the owner switches it, in the window.",
        ["app.start"] = "Only when a command answered `not_running` (exit 3). Windows may ask the owner for administrator permission.",
        ["wait"] = "After a `pending` reply (exit 4). Call it again while the answer is still pending; results are kept 10 minutes.",
    };

    static readonly (string Prefix, string Title)[] Groups =
    {
        ("", "Rigbay"),
        ("modules", "Modules (install, update, turn on and off)"),
        ("page", "Module pages (read and change rows)"),
        ("verbs", "Module verbs"),
        ("metrics", "Readings"),
        ("logs", "Log"),
        ("settings", "Settings"),
        ("plans", "Approved plans"),
        ("app", "The app"),
    };

    public static string Generate()
    {
        var sb = new StringBuilder();
        void L(string line = "") => sb.Append(line).Append('\n');

        L("---");
        L("name: rigbay");
        L("description: Read and change Rigbay, the Windows app on this PC that runs hardware and system modules (fans, power limits, " +
          "performance modes, monitoring, streaming, tunnels), through its rigbay.exe command line. Use it to configure, install, update, " +
          "turn on or off, read or check Rigbay or any of its modules, module pages, verbs, readings, settings and log, without driving the window.");
        L("---");
        L();
        L("# Rigbay from the command line");
        L();
        L("Generated by `rigbay skill` from the command catalog of rigbay.exe. What differs per machine (modules, their verbs, page rows and");
        L("readings) is not in this file: ask Rigbay with `rigbay describe --json`.");
        L();
        L("## Rules");
        L();
        L("- **Every change waits for the owner in the Rigbay window.** Reads answer at once. A change (marked *asks* below) opens a dialog in");
        L("  Rigbay and runs only after the owner presses Approve, every time; nothing is remembered as approved. If the owner has not answered");
        L("  within `--wait` seconds (default 90) the reply is `pending` (exit 4) with `data.request`: call `rigbay wait <request> --json`.");
        L("  The dialog stays open meanwhile. `rigbay cancel <request>` withdraws it.");
        L("- **A no is final for now.** `denied` (exit 1) means the owner said no; the identical request is refused for 60 s without asking.");
        L("  Do not repeat it or rephrase it to get around the no; tell the user and ask what they want.");
        L("- **One change at a time.** While one request waits for the owner or runs, another change answers `busy`.");
        L("- **Secrets never leave.** No password, token, key or credential file content is in any reply. A row of kind `custom` is");
        L("  window-only: the owner fills it in the window.");
        L("- **Never drive the Rigbay window** with UI Automation, clicks, keystrokes or screenshots when rigbay.exe can do it: everything the");
        L("  window can change is a command here, with the owner's approval.");
        L("- **Local only.** rigbay.exe talks to the Rigbay of the signed-in user on this PC over a named pipe. There is no network access.");
        L("- Texts for people (headers, labels) are in Rigbay's language (`hello` says which); ids, codes and messages are English and stable.");
        L();
        L("## Start here");
        L();
        L("```");
        L("rigbay status --json             versions, modules by state, the request waiting for the owner");
        L("rigbay describe --json           every command and its arguments, error codes, each running module's verbs and row ids");
        L("rigbay page get <module> --json  a module's page: every row with id, kind, value, options, limits, effect");
        L("```");
        L();
        L("`--json` prints exactly Rigbay's reply: `{\"v\":2,\"ok\":true,\"data\":...}` or `{\"v\":2,\"ok\":false,\"error\":{\"code\":...,\"message\":...},\"data\":...}`.");
        L("Always use it. Arguments that are hard to quote go in a file: `--args-file f.json` (or `--args -` for stdin) gives the whole");
        L("`args` object. If rigbay.exe is not on PATH it is next to Rigbay.App.exe, usually `C:\\Program Files\\Rigbay\\rigbay.exe`.");
        L();
        L("## Commands");
        L();
        L("*asks*: the owner approves it in the Rigbay window. *asks\\**: only when the module did not declare the verb read-only.");
        foreach (var (prefix, title) in Groups)
        {
            var ops = AgentCatalog.Ops.Where(o => Prefix(o) == prefix).ToList();
            if (ops.Count == 0) continue;
            L();
            L("### " + title);
            L();
            foreach (var op in ops) Command(op, L);
        }
        var known = Groups.Select(g => g.Prefix).ToHashSet(StringComparer.Ordinal);
        var other = AgentCatalog.Ops.Where(o => !known.Contains(Prefix(o)) && o.Name is not ("wait" or "cancel")).ToList();
        if (other.Count > 0)
        {
            L();
            L("### Other");
            L();
            foreach (var op in other) Command(op, L);
        }
        L();
        L("### Requests waiting for the owner");
        L();
        foreach (var op in AgentCatalog.Ops.Where(o => o.Name is "wait" or "cancel")) Command(op, L);
        L();
        L("## Row ids");
        L();
        L("A row id is the path of header keys joined by `/`: `primary`, `<group>/<row>`, `<group>/<expander>/<child>`, `<expander>/@header`.");
        L("Siblings with the same key: the n-th gets `[n]`. `/ [ ] %` inside a key are written `%2F %5B %5D %25`. Take ids from");
        L("`page get` or `describe`; they stay the same over reads and page refreshes.");
        L();
        L("## Exit and error codes");
        L();
        L($"Exit {AgentErrors.ExitOk} ok, {AgentErrors.ExitFailed} failed or denied, {AgentErrors.ExitUsage} usage or not found, " +
          $"{AgentErrors.ExitNotRunning} Rigbay is not running, {AgentErrors.ExitPending} pending.");
        L();
        L("| Code | Exit | Meaning |");
        L("|---|---|---|");
        foreach (var e in AgentErrors.All) L($"| `{e.Code}` | {e.Exit} | {e.Meaning.Replace("|", "\\|")} |");
        L();
        L("## MCP");
        L();
        L("`rigbay mcp` is an MCP server on stdio with every command above as a tool (`page_set`, `modules_install`, `wait`). The rules are");
        L($"the same; a change waits {McpTools.DefaultWaitSeconds} s by default before it answers pending with a request id for the `wait` tool.");
        L("When those tools are connected, use them instead of the command line.");
        L();
        L("## A test instance");
        L();
        L("`--pipe-suffix <name>` (or `RIGBAY_PIPE_SUFFIX`) talks to a Rigbay started with `--allow-multi --pipe-suffix <name>` instead of the");
        L("owner's. Use it for anything that is a test.");
        return sb.ToString();
    }

    static string Prefix(OpInfo op) => op.Name.Contains('.') ? op.Name[..op.Name.IndexOf('.')] : op.Name is "wait" or "cancel" ? "wait" : "";

    static void Command(OpInfo op, Action<string> L)
    {
        var tag = op.Kind switch { OpKind.Write => " *asks*", OpKind.ReadOrWrite => " *asks\\**", _ => "" };
        var summary = op.Summary.TrimEnd();
        if (!summary.EndsWith('.')) summary += ".";
        L($"- `rigbay {Usage(op)}`{tag}: {summary}");
        if (op.Returns.Length > 0) L($"  Returns: {op.Returns}.");
        L($"  Example: `rigbay {op.Cli} {(Examples.TryGetValue(op.Name, out var example) ? example : Usage(op)[op.Cli.Length..].Trim() + " --json")}`");
        if (Notes.TryGetValue(op.Name, out var note)) L("  " + note);
    }

    static string Usage(OpInfo op)
    {
        var parts = new List<string> { op.Cli };
        foreach (var a in op.Args)
        {
            if (a.Positional) parts.Add(a.Required ? $"<{a.Name}>{(a.Rest ? "..." : "")}" : $"[{a.Name}{(a.Rest ? "..." : "")}]");
            else parts.Add(a.Required ? $"--{a.Name.Replace('_', '-')} <{a.Type}>" : $"[--{a.Name.Replace('_', '-')} <{a.Type}>]");
        }
        return string.Join(' ', parts);
    }
}
