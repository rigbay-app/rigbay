using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Rigbay.Core;
using Rigbay.Core.Agent;

namespace Rigbay.App.Services;

/// <summary>
/// The running instance listens on a named pipe: only this user, never a remote client (Core's <see cref="AgentPipeServer"/>). A second start sends
/// "show" (the first window comes forward); <c>Rigbay.App.exe &lt;module&gt; &lt;verb&gt;</c> sends "cmd" with its words and gets the result back, and
/// the install scripts send "quit" (both only from an elevated caller). <c>rigbay.exe</c> and agents speak protocol v2 on the same pipe.
/// <c>--pipe-suffix</c> gives a test instance its own pipe name.
/// </summary>
sealed class InstanceServer : IDisposable
{
    /// <summary>From <c>--pipe-suffix</c>: the pipe is <c>Rigbay.App.&lt;SID&gt;.&lt;suffix&gt;</c>, for this process as a server and as a client.</summary>
    public static string? Suffix { get; set; }

    public static string PipeName => AgentWire.PipeName(WindowsIdentity.GetCurrent().User?.Value ?? "", Suffix);

    readonly AgentPipeServer _pipe;

    public InstanceServer(AgentService? service)
    {
        _pipe = new AgentPipeServer(PipeName, Host.Core.Log.ForSource("host")) { Service = service };
    }

    public Action? OnShow { get => _pipe.OnShow; set => _pipe.OnShow = value; }
    /// <summary>"quit": the install and uninstall scripts ask the running instance to shut down the way the tray's Quit does (modules get their shutdown call).</summary>
    public Action? OnQuit { get => _pipe.OnQuit; set => _pipe.OnQuit = value; }
    public Func<IReadOnlyList<string>, Task<(int Exit, string Output)>>? OnCommand { get => _pipe.OnCommand; set => _pipe.OnCommand = value; }

    public void Start()
    {
        _pipe.Start();
        AppLog.Info("instance pipe: " + PipeName);
    }

    /// <summary>Sends a request to a running instance. Returns null when none is listening.</summary>
    public static async Task<(int Exit, string Output)?> SendAsync(string[] words, int connectTimeoutMs = 1500)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(connectTimeoutMs);
            var bytes = new UTF8Encoding(false).GetBytes(JsonSerializer.Serialize(words) + "\n");
            await client.WriteAsync(bytes);
            await client.FlushAsync();
            using var reader = new StreamReader(client, new UTF8Encoding(false));
            var reply = await reader.ReadLineAsync();
            if (reply == null) return null;
            using var doc = JsonDocument.Parse(reply);
            return (doc.RootElement.GetProperty("exit").GetInt32(), doc.RootElement.GetProperty("output").GetString() ?? "");
        }
        catch (Exception) { return null; }
    }

    public void Dispose() => _pipe.Dispose();
}
