using System.Text;

namespace Rigbay.Cli;

static class Program
{
    static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
        try { return await CliRun.RunAsync(args, Console.Out, Console.Error, Console.In, Environment.GetEnvironmentVariable, cancel.Token); }
        catch (OperationCanceledException) { Console.Error.WriteLine("cancelled (a question that is open in Rigbay stays open; rigbay status shows it)"); return 1; }
    }
}
