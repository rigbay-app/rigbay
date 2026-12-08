using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using Rigbay.Abstractions;
using Rigbay.App.Agent;
using Rigbay.App.Services;
using Rigbay.Core;

namespace Rigbay.App;

/// <summary>
/// AG1: the agent layer through this instance's own pipe (protocol v2), the way rigbay.exe talks to it. Runs only when the instance has a pipe
/// server of its own: a single instance, or <c>--allow-multi</c> with <c>--pipe-suffix</c>. Without a suffix next to another Rigbay the checks
/// are skipped, because the default pipe name belongs to the owner's Rigbay. Writes go to demo-fan's light row only (a demo module, no
/// hardware); answers come from <see cref="AgentPrompt.TestAnswer"/>, and one check opens the real dialog and withdraws the request.
/// </summary>
static partial class SelfTest
{
    static async Task AgentChecks(MainWindow w, ModuleEntry fan)
    {
        if (Host.Options.AllowMulti && Host.Options.PipeSuffix == null)
        {
            Skip("agent: requests over the instance pipe", "--allow-multi without --pipe-suffix: this instance has no pipe server, and the default name belongs to another Rigbay");
            return;
        }
        if (AgentHost.Service == null) { R("agent: the service is up", false, "AgentHost.Service is null"); return; }
        if (fan.Lifecycle != ModuleLifecycle.Running) { Skip("agent: requests over the instance pipe", $"demo-fan is {fan.Lifecycle}"); return; }

        var previous = AgentPrompt.TestAnswer;
        try
        {
            var hello = await Ask("hello");
            R("agent: hello over the instance pipe (protocol 2)", Ok(hello) && hello!["data"]?["protocol"]?.GetValue<int>() == 2 && hello["data"]?["pid"]?.GetValue<int>() == Environment.ProcessId,
                $"pipe={InstanceServer.PipeName}; {Short(hello)}");

            var describe = await Ask("describe");
            long took = describe?["data"]?["took_ms"]?.GetValue<long>() ?? -1;
            int listed = (describe?["data"]?["modules"] as JsonArray)?.Count ?? -1;
            R("agent: describe lists every module with its rows in under 2 s", Ok(describe) && listed == Host.Core.Modules.Count && took is >= 0 and < 2000,
                $"{listed} modules for {Host.Core.Modules.Count}; took_ms={took}; reply {describe?.ToJsonString().Length} chars");

            var page = await Ask("page.get", new JsonObject { ["module"] = "demo-fan" });
            var rows = (page?["data"]?["groups"] as JsonArray)?.SelectMany(g => (g?["rows"] as JsonArray) ?? new JsonArray()).ToList() ?? new();
            var light = rows.FirstOrDefault(r => r?["id"]?.GetValue<string>().EndsWith("/row.light.header") == true);
            string? lightId = light?["id"]?.GetValue<string>();
            R("agent: page get shows demo-fan's rows with ids and values", Ok(page) && lightId != null && light!["value"]?.GetValue<string>() is { Length: > 0 } && page!["data"]?["primary"]?["id"]?.GetValue<string>() == "primary",
                $"{rows.Count} rows; light='{lightId}' value={light?["value"]}; primary={page?["data"]?["primary"]?["id"]}");
            if (lightId == null) return;
            string Light() => (fan.Page?.Groups.SelectMany(g => g.Rows).OfType<ChoiceRow>().FirstOrDefault(r => r.HeaderKey == "row.light.header")?.Value.Value) ?? "?";
            string start = Light();
            string other = start == "blue" ? "red" : "blue";

            // approved: one agent question, and the module's own approval inside the action is answered by it (no second dialog)
            AgentPrompt.TestAnswer = true;
            int agentAsked = AgentPrompt.Asked, moduleAsked = ApprovalPrompt.Asked;
            var set = await Ask("page.set", new JsonObject { ["module"] = "demo-fan", ["row"] = lightId, ["value"] = other });
            await Settle();
            R("agent: page set asks the owner once and applies through the window's editor", Ok(set) && Light() == other && AgentPrompt.Asked == agentAsked + 1 && ApprovalPrompt.Asked == moduleAsked,
                $"light {start} -> {Light()}; agent asked {AgentPrompt.Asked - agentAsked}x, module dialog {ApprovalPrompt.Asked - moduleAsked}x; {Short(set)}");
            var last = AgentPrompt.Last;
            R("agent: the question names the caller and the exact change", last != null && last.Caller.ProcessId == Environment.ProcessId && last.Changes.Count == 1 && last.Changes[0].To?.Length > 0,
                last == null ? "no question" : $"from {last.Caller.Name} pid {last.Caller.ProcessId}; '{last.Changes[0].Title}': {last.Changes[0].From} -> {last.Changes[0].To}; effect='{last.Changes[0].EffectText}'");

            // a no changes nothing
            AgentPrompt.TestAnswer = false;
            string target = other == "blue" ? "red" : "blue";
            var no = await Ask("page.set", new JsonObject { ["module"] = "demo-fan", ["row"] = lightId, ["value"] = target });
            await Settle();
            R("agent: a no leaves the row alone", Code(no) == "denied" && Light() == other, $"light={Light()}; {Short(no)}");

            // the real dialog: the request waits (pending), the dialog is open, the agent withdraws it and the dialog closes
            AgentPrompt.TestAnswer = null;
            int notified = AgentPrompt.Notified, toasts = Host.Toast.Shown;
            var pending = await Ask("page.set", new JsonObject { ["module"] = "demo-fan", ["row"] = lightId, ["value"] = start }, wait: 2);
            string? requestId = pending?["data"]?["request"]?.GetValue<string>();
            await Settle(500);
            bool open = AgentPrompt.IsOpen;
            var cancel = requestId == null ? null : await Ask("cancel", new JsonObject { ["request"] = requestId });
            await Settle(800);
            R("agent: the real dialog opens, the request answers pending, a withdrawal closes it", Code(pending) == "pending" && open && Ok(cancel) && !AgentPrompt.IsOpen && Light() == other,
                $"pending={Code(pending)} request={requestId}; dialog open={open}, after cancel open={AgentPrompt.IsOpen}; light={Light()}; {Short(cancel)}");
            R("agent: at most one notification, only when the window stayed behind", AgentPrompt.Notified - notified is 0 or 1 && (AgentPrompt.Notified == notified || Host.Toast.Shown > toasts),
                $"notifications {AgentPrompt.Notified - notified} (toasts {Host.Toast.Shown - toasts})");

            // back to the start value (approved), and the audit line is in the log
            AgentPrompt.TestAnswer = true;
            var back = await Ask("page.set", new JsonObject { ["module"] = "demo-fan", ["row"] = lightId, ["value"] = start });
            await Settle();
            var logs = await Ask("logs.get", new JsonObject { ["source"] = "agent", ["tail"] = 50 });
            var audit = (logs?["data"]?["entries"] as JsonArray)?.Select(e => e?["message"]?.GetValue<string>() ?? "").Where(m => m.StartsWith("agent page.set module=demo-fan")).ToList() ?? new();
            R("agent: back to the start value; each change has one audit line", Ok(back) && Light() == start && audit.Any(a => a.EndsWith("-> done")) && audit.Any(a => a.EndsWith("-> denied")),
                $"light={Light()}; {audit.Count} audit lines; last='{audit.LastOrDefault()}'");

            // Settings > Allow agents off: every op but hello is refused, a write is not asked
            AgentHost.SetAllowed(false);
            int askedOff = AgentPrompt.Asked;
            var offRead = await Ask("status");
            var offWrite = await Ask("page.set", new JsonObject { ["module"] = "demo-fan", ["row"] = lightId, ["value"] = other });
            var offHello = await Ask("hello");
            AgentHost.SetAllowed(true);
            var onAgain = await Ask("status");
            R("agent: Allow agents off refuses reads and writes without asking; on again answers", Code(offRead) == "disabled" && Code(offWrite) == "disabled" && Ok(offHello) && AgentPrompt.Asked == askedOff && Ok(onAgain) && Light() == start,
                $"status={Code(offRead)}, set={Code(offWrite)}, hello ok={Ok(offHello)} agents_allowed={offHello?["data"]?["agents_allowed"]}; asked {AgentPrompt.Asked - askedOff}x; after on: {Code(onAgain) ?? "ok"}");

            var settings = await Ask("settings.get");
            string text = settings?.ToJsonString() ?? "";
            R("agent: settings get answers with the switch, read only", Ok(settings) && settings!["data"]?["allow_agents"]?.GetValue<bool>() == true && settings["data"]?["language"] != null,
                $"{text.Length} chars; allow_agents={settings?["data"]?["allow_agents"]}");
            var refuse = await Ask("settings.set", new JsonObject { ["key"] = "allow_agents", ["value"] = false });
            R("agent: allow_agents cannot be changed through the pipe", Code(refuse) == "bad_args" && AppState.Settings.AllowAgents, Short(refuse));
        }
        catch (Exception ex) { R("agent: requests over the instance pipe", false, ex.ToString().ReplaceLineEndings(" | ")); }
        finally
        {
            AgentPrompt.TestAnswer = previous;
            if (!AppState.Settings.AllowAgents) AgentHost.SetAllowed(true);
        }
    }

    /// <summary>One request on a fresh connection to this instance's pipe, as rigbay.exe sends it; null when nothing answered.</summary>
    static async Task<JsonObject?> Ask(string op, JsonObject? args = null, int? wait = null)
    {
        var request = new JsonObject { ["v"] = 2, ["id"] = "selftest", ["op"] = op };
        if (args != null) request["args"] = args;
        if (wait != null) request["wait"] = wait;
        using var pipe = new NamedPipeClientStream(".", InstanceServer.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds((wait ?? 10) + 20));
        await pipe.ConnectAsync(2000, cts.Token);
        var bytes = new UTF8Encoding(false).GetBytes(request.ToJsonString() + "\n");
        await pipe.WriteAsync(bytes, cts.Token);
        await pipe.FlushAsync(cts.Token);
        using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
        var line = await reader.ReadLineAsync(cts.Token);
        return line == null ? null : JsonNode.Parse(line) as JsonObject;
    }

    static bool Ok(JsonObject? reply) => reply?["ok"]?.GetValue<bool>() == true;
    static string? Code(JsonObject? reply) => reply?["error"]?["code"]?.GetValue<string>();
    static string Short(JsonObject? reply)
    {
        var s = reply?.ToJsonString() ?? "(no reply)";
        return s.Length > 300 ? s[..300] + "…" : s;
    }
}
