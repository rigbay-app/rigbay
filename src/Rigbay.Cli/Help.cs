using System.Text;
using Rigbay.Core.Agent;

namespace Rigbay.Cli;

/// <summary>The help text, generated from <see cref="AgentCatalog"/> (works without Rigbay running).</summary>
internal static class Help
{
    public static string All()
    {
        var sb = new StringBuilder();
        sb.AppendLine("rigbay - read Rigbay and ask it for changes, from a terminal or an agent.");
        sb.AppendLine("Reads answer at once. Every change waits until you press Approve in the Rigbay window, every time.");
        sb.AppendLine();
        sb.AppendLine("Usage: rigbay [--json] [--wait <s>] [--pipe-suffix <name>] [--args-file <f> | --args -] <command> [values] [--<option> <value>]");
        sb.AppendLine();
        sb.AppendLine("Commands:");
        int width = AgentCatalog.Ops.Max(o => Usage(o).Length) + 2;
        foreach (var op in AgentCatalog.Ops)
            sb.AppendLine($"  {Usage(op).PadRight(width)}{Approval(op),-7} {First(op.Summary)}");
        sb.AppendLine();
        sb.AppendLine("Options:");
        sb.AppendLine("  --json               print exactly Rigbay's reply (one JSON document), also for errors");
        sb.AppendLine($"  --wait <s>           how long a change waits for your answer before it reports pending (default {AgentWire.DefaultWaitSeconds}, at most {AgentWire.MaxWaitSeconds})");
        sb.AppendLine($"  --pipe-suffix <name> talk to a test instance (Rigbay.App.exe --allow-multi --pipe-suffix <name>); also {AgentWire.SuffixVariable}");
        sb.AppendLine("  --args-file <f>      the command's arguments as one JSON object in a file; --args - reads it from stdin");
        sb.AppendLine("  rigbay <command> --help shows one command's arguments.");
        sb.AppendLine();
        sb.AppendLine("Exit codes: 0 ok, 1 failed or denied, 2 usage or not found, 3 Rigbay is not running, 4 pending (rigbay wait <request>).");
        return sb.ToString();
    }

    public static string Of(OpInfo op)
    {
        var sb = new StringBuilder();
        sb.AppendLine("rigbay " + Usage(op));
        sb.AppendLine();
        sb.AppendLine(op.Summary);
        sb.AppendLine("Approval: " + op.Kind switch
        {
            OpKind.Write => "you approve it in the Rigbay window, every time",
            OpKind.ReadOrWrite => "none for a verb its module declares read-only; otherwise you approve it in the Rigbay window",
            _ => "none",
        });
        if (op.Returns.Length > 0) sb.AppendLine("Returns: " + op.Returns);
        if (op.Args.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Arguments:");
            foreach (var a in op.Args)
            {
                var name = a.Positional ? $"<{a.Name}>" + (a.Rest ? "..." : "") : $"--{a.Name.Replace('_', '-')} <{a.Type}>";
                var values = a.Values is { } v ? " (" + string.Join(", ", v) + ")" : "";
                sb.AppendLine($"  {name,-24}{(a.Required ? "" : "optional. ")}{a.Help}{values}");
            }
        }
        sb.AppendLine();
        sb.AppendLine($"JSON request: {{\"v\":2,\"op\":\"{op.Name}\",\"args\":{{...}}}}   (rigbay describe --json lists every op)");
        return sb.ToString();
    }

    static string Usage(OpInfo op)
    {
        var parts = new List<string> { op.Cli };
        foreach (var a in op.Args)
        {
            if (a.Positional) parts.Add(a.Required ? $"<{a.Name}>{(a.Rest ? "..." : "")}" : $"[{a.Name}{(a.Rest ? "..." : "")}]");
            else parts.Add($"[--{a.Name.Replace('_', '-')}]");
        }
        return string.Join(' ', parts);
    }

    static string Approval(OpInfo op) => op.Kind switch { OpKind.Write => "asks", OpKind.ReadOrWrite => "asks*", _ => "" };

    static string First(string text) => text.Split(new[] { ". " }, 2, StringSplitOptions.None)[0].TrimEnd('.') + ".";
}
