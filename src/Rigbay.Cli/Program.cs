using System.Text;
using Rigbay.Cli.Mcp;

namespace Rigbay.Cli;

static class Program
{
    static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
        try
        {
            // rigbay mcp: stdin and stdout carry the MCP protocol and nothing else (everything else goes to stderr)
            if (CliRun.FindLocal(args, Environment.GetEnvironmentVariable) is { Name: "mcp", Help: false, Error: null } mcp)
                return await McpServer.RunStdioAsync(new McpOptions(PipeClient.NameFor(mcp.Suffix), mcp.Suffix, mcp.Wait ?? McpTools.DefaultWaitSeconds), cancel.Token);
            return await CliRun.RunAsync(args, Console.Out, Console.Error, Console.In, Environment.GetEnvironmentVariable, cancel.Token);
        }
        catch (OperationCanceledException) { Console.Error.WriteLine("cancelled (a question that is open in Rigbay stays open; rigbay status shows it)"); return 1; }
    }
}
