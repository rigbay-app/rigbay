using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using Rigbay.Core.Agent;

namespace Rigbay.Cli;

/// <summary>One request line to the instance pipe of the owner's user, one reply line back.</summary>
internal static class PipeClient
{
    public static string NameFor(string? suffix) => AgentWire.PipeName(WindowsIdentity.GetCurrent().User?.Value ?? "", suffix);

    /// <summary>The reply line, or null when nobody listens (Rigbay is not running, or runs with another pipe suffix).</summary>
    public static async Task<string?> ExchangeAsync(string pipe, string line, TimeSpan replyTimeout, CancellationToken cancellationToken, int connectMs = 2000)
    {
        using var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
        try { await client.ConnectAsync(connectMs, cancellationToken); }
        catch (TimeoutException) { return null; }
        catch (IOException) { return null; }
        var bytes = new UTF8Encoding(false).GetBytes(line + "\n");
        await client.WriteAsync(bytes, cancellationToken);
        await client.FlushAsync(cancellationToken);
        using var reader = new StreamReader(client, new UTF8Encoding(false));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(replyTimeout);
        try { return await reader.ReadLineAsync(timeout.Token) ?? CliRun.LocalError(AgentErrors.Failed, "Rigbay closed the connection without an answer."); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return CliRun.LocalError(AgentErrors.Failed, $"Rigbay did not answer within {(int)replyTimeout.TotalSeconds} s.");
        }
    }
}
