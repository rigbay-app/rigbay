using System.Diagnostics;
using System.Text.Json.Nodes;
using Rigbay.Core.Agent;

namespace Rigbay.Cli;

/// <summary>
/// <c>rigbay app start</c> (AG-DESIGN section 9). Nothing to do when <c>hello</c> answers. Without a pipe suffix: the "Start with Windows" task
/// <c>Rigbay</c> when it exists (Rigbay then starts elevated without a prompt), else <c>Rigbay.App.exe</c> from this program's folder through the
/// shell (Windows asks for administrator as usual). With a suffix the task is never used: <c>Rigbay.App.exe --allow-multi --pipe-suffix &lt;x&gt;</c>.
/// Then it waits up to 30 s for <c>hello</c>.
/// </summary>
internal static class Launcher
{
    public const string TaskName = "Rigbay";
    static readonly TimeSpan StartWait = TimeSpan.FromSeconds(30);

    public static async Task<int> StartAsync(string pipe, string? suffix, string? appArgs, bool json, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        if (await HelloAsync(pipe, cancellationToken) is { } running) return Done(running, "Rigbay is running.", json, output);
        if (appArgs is not null && suffix is null) return Fail(AgentErrors.BadArgs, "--app-args is only for a test instance (with --pipe-suffix).", json, output, error);

        string how;
        if (suffix is null && RunTask())
            how = $"started the task '{TaskName}'";
        else
        {
            var exe = Path.Combine(AppContext.BaseDirectory, "Rigbay.App.exe");
            if (!File.Exists(exe)) return Fail(AgentErrors.NotRunning, $"Rigbay is not running and Rigbay.App.exe is not next to rigbay.exe ({AppContext.BaseDirectory}).", json, output, error);
            var psi = new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = AppContext.BaseDirectory };
            if (suffix is not null) psi.Arguments = $"--allow-multi --pipe-suffix {suffix}" + (string.IsNullOrWhiteSpace(appArgs) ? "" : " " + appArgs);
            try { using var started = Process.Start(psi); }
            catch (Exception ex) { return Fail(AgentErrors.Failed, "Rigbay.App.exe could not be started: " + ex.Message, json, output, error); }
            how = "started Rigbay.App.exe";
        }

        var until = DateTime.UtcNow + StartWait;
        while (DateTime.UtcNow < until)
        {
            await Task.Delay(500, cancellationToken);
            if (await HelloAsync(pipe, cancellationToken) is { } hello) return Done(hello, $"Rigbay is running ({how}).", json, output);
        }
        return Fail(AgentErrors.NotRunning, $"{how}, but Rigbay did not answer within {(int)StartWait.TotalSeconds} s.", json, output, error);
    }

    static async Task<string?> HelloAsync(string pipe, CancellationToken cancellationToken)
    {
        var reply = await PipeClient.ExchangeAsync(pipe, "{\"v\":2,\"op\":\"hello\"}", TimeSpan.FromSeconds(10), cancellationToken, connectMs: 500);
        return reply is not null && JsonNode.Parse(reply)?["ok"]?.GetValue<bool>() == true ? reply : null;
    }

    /// <summary>Runs the logon task when it exists (schtasks /Run); false when there is none or it could not run.</summary>
    static bool RunTask()
    {
        try
        {
            var schtasks = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
            var psi = new ProcessStartInfo(schtasks, $"/Run /TN \"{TaskName}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = Process.Start(psi);
            if (p is null) return false;
            p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit(10000);
            return p.HasExited && p.ExitCode == 0;
        }
        catch (Exception) { return false; }
    }

    static int Done(string reply, string text, bool json, TextWriter output)
    {
        output.WriteLine(json ? reply : text);
        return AgentErrors.ExitOk;
    }

    static int Fail(string code, string message, bool json, TextWriter output, TextWriter error)
    {
        if (json) output.WriteLine(CliRun.LocalError(code, message)); else error.WriteLine($"error {code}: {message}");
        return AgentErrors.ExitCode(code);
    }
}
