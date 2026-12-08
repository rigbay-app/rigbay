using System.Text;
using Rigbay.Cli.Mcp;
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
        sb.AppendLine("For agents:");
        sb.AppendLine($"  {"mcp [--wait <s>]".PadRight(width)}{"",-7} An MCP server on stdin and stdout: every command above as a tool (rigbay mcp --help).");
        sb.AppendLine($"  {"skill [--out <file>]".PadRight(width)}{"",-7} Prints the agent skill file (SKILL.md) generated from these commands.");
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

    public static string Mcp()
    {
        var sb = new StringBuilder();
        sb.AppendLine("rigbay mcp - an MCP server on stdio, for AI agents (Claude Code and other MCP clients).");
        sb.AppendLine();
        sb.AppendLine("Usage: rigbay [--pipe-suffix <name>] mcp [--wait <s>]");
        sb.AppendLine();
        sb.AppendLine("It reads MCP messages (JSON-RPC 2.0, one per line) on stdin and answers on stdout; nothing else is written to stdout,");
        sb.AppendLine("diagnostics go to stderr. Each tool call becomes one request to the running Rigbay on its named pipe. The tools are the");
        sb.AppendLine("commands of rigbay help, with _ for the space (page_set, modules_install, wait). Reads answer at once. Every change");
        sb.AppendLine("waits until you press Approve in the Rigbay window, every time. A change that is not answered within --wait seconds");
        sb.AppendLine($"(default {McpTools.DefaultWaitSeconds}, or the call's own wait argument) answers pending with a request id for the wait tool; the dialog stays open.");
        sb.AppendLine($"Protocol versions: {string.Join(", ", McpServer.SupportedVersions)}.");
        sb.AppendLine();
        sb.AppendLine("Add it to Claude Code (the folder where Rigbay is installed):");
        sb.AppendLine("  claude mcp add rigbay -- \"C:\\Program Files\\Rigbay\\rigbay.exe\" mcp");
        sb.AppendLine("Other MCP clients (JSON configuration):");
        sb.AppendLine("  {\"mcpServers\":{\"rigbay\":{\"command\":\"C:\\\\Program Files\\\\Rigbay\\\\rigbay.exe\",\"args\":[\"mcp\"]}}}");
        return sb.ToString();
    }

    public static string Skill()
    {
        var sb = new StringBuilder();
        sb.AppendLine("rigbay skill - prints the agent skill file (SKILL.md, name: rigbay) generated from the commands of rigbay help.");
        sb.AppendLine();
        sb.AppendLine("Usage: rigbay skill [--out <file>]");
        sb.AppendLine();
        sb.AppendLine("  --out <file>   write it to this file (UTF-8), for example %USERPROFILE%\\.claude\\skills\\rigbay\\SKILL.md");
        sb.AppendLine("Works without a running Rigbay. Module verbs and page rows are not in it: an agent finds them with rigbay describe --json.");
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
