using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rigbay.Core.Agent;

namespace Rigbay.Cli;

/// <summary>What <c>rigbay</c> prints: with <c>--json</c> exactly the reply; otherwise short text (a table for lists, the verb's own output, JSON for the rest).</summary>
internal static class Output
{
    /// <summary>Prints the reply and returns the exit code.</summary>
    public static int Write(OpInfo op, string reply, bool json, TextWriter output, TextWriter error)
    {
        JsonObject? o;
        try { o = JsonNode.Parse(reply) as JsonObject; }
        catch (JsonException) { o = null; }
        if (o is null)
        {
            if (json) output.WriteLine(CliRun.LocalError(AgentErrors.Internal, "Rigbay's reply was not JSON."));
            else error.WriteLine("error internal: Rigbay's reply was not JSON");
            return AgentErrors.ExitFailed;
        }
        bool ok = o["ok"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        var code = o["error"]?["code"]?.GetValue<string>();
        int exit = ok ? AgentErrors.ExitOk : AgentErrors.ExitCode(code);
        if (json) { output.WriteLine(reply); return exit; }

        var data = o["data"];
        if (!ok)
        {
            var message = o["error"]?["message"]?.GetValue<string>() ?? "";
            if (code == AgentErrors.Pending && data?["request"]?.GetValue<string>() is { } id)
            {
                error.WriteLine($"pending: {message}");
                error.WriteLine($"  rigbay wait {id} --wait 120");
                return exit;
            }
            error.WriteLine($"error {code}: {message}");
            if (data is JsonObject { Count: > 0 } d && d["steps"] is JsonArray steps) WriteSteps(steps, error);
            else if (data?["output"]?.GetValue<string>() is { Length: > 0 } verbOutput) error.WriteLine(verbOutput.TrimEnd());
            return exit;
        }
        output.Write(Human(op.Name, data));
        return exit;
    }

    static void WriteSteps(JsonArray steps, TextWriter to)
    {
        foreach (var s in steps)
        {
            var state = s!["ran"]?.GetValue<bool>() != true ? "not run" : s["ok"]?.GetValue<bool>() == true ? "ok" : "failed " + s["code"];
            to.WriteLine($"  {(int)s["index"]! + 1}. {s["action"]}: {state}{(s["message"] is { } m ? " - " + m : "")}");
        }
    }

    static string Human(string op, JsonNode? data)
    {
        var sb = new StringBuilder();
        switch (op)
        {
            case "verbs.run" when (data?["output"] is { } verbOutput):
                sb.AppendLine(verbOutput.GetValue<string>().TrimEnd());
                break;
            case "modules.list" when (data?["modules"] is JsonArray modules):
                Table(sb, new[] { "ID", "STATE", "VERSION", "NAME" }, modules.Select(m => new[] { S(m?["id"]), S(m?["lifecycle"]), S(m?["version"]), S(m?["name"]) }));
                break;
            case "verbs.list" when (data?["verbs"] is JsonArray verbs):
                Table(sb, new[] { "MODULE", "VERB", "ACCESS", "DESCRIPTION" }, verbs.Select(x => new[] { S(x?["module"]), S(x?["verb"]), S(x?["access"]), S(x?["description"]) }));
                break;
            case "metrics.list" when (data?["metrics"] is JsonArray metrics):
                Table(sb, new[] { "ID", "UNIT", "LABEL" }, metrics.Select(x => new[] { S(x?["id"]), S(x?["unit"]), S(x?["label"]) }));
                break;
            case "metrics.get" when (data?["values"] is JsonArray values):
                Table(sb, new[] { "ID", "VALUE", "AGE" }, values.Select(x => new[] { S(x?["id"]), S(x?["text"]), x?["age_ms"] is { } age ? age + " ms" : "" }));
                break;
            case "logs.get" when (data?["entries"] is JsonArray entries):
                foreach (var e in entries) sb.AppendLine($"{S(e?["time"])} {S(e?["level"]).ToUpperInvariant(),-5} {S(e?["source"])}: {S(e?["message"])}");
                break;
            default:
                if (data is null) sb.AppendLine("ok");
                else if (data is JsonValue) sb.AppendLine(data.ToJsonString());
                else sb.AppendLine(data.ToJsonString(CliRun.Pretty));
                break;
        }
        return sb.ToString();
    }

    static string S(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : node?.ToJsonString() ?? "";

    static void Table(StringBuilder sb, string[] head, IEnumerable<string[]> rows)
    {
        var all = new[] { head }.Concat(rows).ToList();
        var widths = head.Select((_, i) => all.Max(r => Math.Min(r[i].Length, 48))).ToArray();
        foreach (var r in all)
            sb.AppendLine(string.Join("  ", r.Select((cell, i) => i == r.Length - 1 ? cell : cell.PadRight(widths[i]))).TrimEnd());
        if (all.Count == 1) sb.AppendLine("(none)");
    }
}
