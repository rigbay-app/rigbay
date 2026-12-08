using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rigbay.Abstractions;

namespace Rigbay.Core.Agent;

/// <summary>
/// The instance pipe: <c>Rigbay.App.&lt;SID&gt;[.&lt;suffix&gt;]</c>, only the owner's user, never a remote client. The first line decides the
/// protocol: <c>[</c> is the old one (<c>show</c>, <c>quit</c>, <c>cmd</c>; one request per connection; <c>quit</c> and <c>cmd</c> only from an
/// elevated caller), <c>{</c> is protocol v2 for <c>rigbay.exe</c> and agents, answered by <see cref="Service"/>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class AgentPipeServer : IDisposable
{
    /// <summary>What a non-elevated caller of the old <c>cmd</c> or <c>quit</c> gets (exit 2).</summary>
    public const string LegacyRefusal = "use rigbay.exe: changes from other programs need the owner's approval";

    private readonly ILog _log;
    private readonly CancellationTokenSource _cts = new();
    private int _instances;     // server instances that exist (listening or serving)
    private int _v2;            // open v2 connections
    private bool _warnedHeld;

    public AgentPipeServer(string pipeName, ILog log)
    {
        PipeName = pipeName;
        _log = log;
    }

    public string PipeName { get; }

    /// <summary>Answers v2 requests; while null they get <c>unavailable</c>.</summary>
    public AgentService? Service { get; set; }

    public Action? OnShow { get; set; }
    /// <summary>The old <c>["quit"]</c> (install and uninstall scripts through <c>--uninstall-cleanup</c>); elevated callers only.</summary>
    public Action? OnQuit { get; set; }
    /// <summary>The old <c>["cmd", words...]</c> (<c>Rigbay.App.exe &lt;module&gt; &lt;verb&gt;</c> forwarding); elevated callers only.</summary>
    public Func<IReadOnlyList<string>, Task<(int Exit, string Output)>>? OnCommand { get; set; }

    /// <summary>Tests replace the integrity probe to check the decision without a second token; the default impersonates the client.</summary>
    internal Func<NamedPipeServerStream, int> IntegrityProbe { get; set; } = PipeNative.ClientIntegrity;
    internal TimeSpan FirstLineTimeout { get; set; } = TimeSpan.FromSeconds(AgentWire.FirstLineSeconds);
    internal TimeSpan IdleTimeout { get; set; } = TimeSpan.FromSeconds(AgentWire.IdleSeconds);
    internal static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(30);

    /// <summary>One allow entry for the owner's user (full control) and a deny entry for NETWORK logons.</summary>
    public static PipeSecurity Security(SecurityIdentifier user)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        return security;
    }

    public void Start() => _ = Task.Run(LoopAsync);

    private async Task LoopAsync()
    {
        var user = WindowsIdentity.GetCurrent().User!;
        while (!_cts.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                // with no instance of ours alive, nobody else may hold the name (a program that took it first would get the requests)
                bool first = Volatile.Read(ref _instances) == 0;
                server = PipeNative.CreateServer(PipeName, Security(user), first);
                Interlocked.Increment(ref _instances);
                _warnedHeld = false;
                await server.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);
                var connected = server;
                server = null;
                _ = Task.Run(() => ServeAsync(connected));
            }
            catch (OperationCanceledException) { Release(server); return; }
            catch (Win32Exception ex) when (ex.NativeErrorCode is 5 or 231)
            {
                // ACCESS_DENIED or PIPE_BUSY on a first instance: the name is held by another process (an old Rigbay still quitting, or a squatter)
                if (!_warnedHeld) { _log.Warn($"the pipe {PipeName} is held by another process; trying again every 2 s"); _warnedHeld = true; }
                try { await Task.Delay(2000, _cts.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            }
            catch (Exception ex)
            {
                Release(server);
                _log.Warn("instance pipe error", ex);
                try { await Task.Delay(500, _cts.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private void Release(NamedPipeServerStream? pipe)
    {
        if (pipe is null) return;
        try { pipe.Dispose(); } catch (Exception) { }
        Interlocked.Decrement(ref _instances);
    }

    private async Task ServeAsync(NamedPipeServerStream pipe)
    {
        bool counted = false;
        try
        {
            var caller = PipeNative.Identify(pipe);
            var reader = new LineReader(pipe, AgentWire.MaxRequestBytes);
            string? line;
            try { line = await ReadAsync(reader, FirstLineTimeout).ConfigureAwait(false); }
            catch (LineTooLongException) { await WriteAsync(pipe, TooLong()).ConfigureAwait(false); return; }
            if (line is null) return;

            if (line.TrimStart().StartsWith('['))
            {
                await LegacyAsync(pipe, line, caller).ConfigureAwait(false);
                return;
            }

            counted = true;
            if (Interlocked.Increment(ref _v2) > AgentWire.MaxConnections)
            {
                await WriteAsync(pipe, AgentService.Serialize(AgentReply.Error(AgentErrors.Busy, $"{AgentWire.MaxConnections} agent connections are open; close one and try again."), null)).ConfigureAwait(false);
                return;
            }
            caller = caller with { Elevated = IntegrityProbe(pipe) >= PipeNative.HighIntegrity };
            while (true)
            {
                string reply = Service is { } service
                    ? await service.HandleLineAsync(line, caller, _cts.Token).ConfigureAwait(false)
                    : AgentService.Serialize(AgentReply.Error(AgentErrors.Unavailable, "Rigbay is still starting; try again in a moment."), null);
                await WriteAsync(pipe, reply).ConfigureAwait(false);
                try { line = await ReadAsync(reader, IdleTimeout).ConfigureAwait(false); }
                catch (LineTooLongException) { await WriteAsync(pipe, TooLong()).ConfigureAwait(false); return; }
                if (line is null) return;
            }
        }
        catch (OperationCanceledException) { }   // a timeout, or Rigbay is quitting
        catch (IOException) { }                  // the client went away
        catch (ObjectDisposedException) { }
        catch (Exception ex) { _log.Warn("instance pipe request failed", ex); }
        finally
        {
            if (counted) Interlocked.Decrement(ref _v2);
            Release(pipe);
        }
    }

    private static string TooLong() => AgentService.Serialize(AgentReply.Error(AgentErrors.BadRequest, $"A request line is at most {AgentWire.MaxRequestBytes / 1024} KiB."), null);

    private async Task<string?> ReadAsync(LineReader reader, TimeSpan timeout)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        cts.CancelAfter(timeout);
        return await reader.ReadLineAsync(cts.Token).ConfigureAwait(false);
    }

    private async Task WriteAsync(NamedPipeServerStream pipe, string line)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        cts.CancelAfter(WriteTimeout);
        var bytes = new UTF8Encoding(false).GetBytes(line + "\n");
        await pipe.WriteAsync(bytes, cts.Token).ConfigureAwait(false);
        await pipe.FlushAsync(cts.Token).ConfigureAwait(false);
    }

    private async Task LegacyAsync(NamedPipeServerStream pipe, string line, AgentCaller caller)
    {
        string[] words;
        try { words = JsonSerializer.Deserialize<string[]>(line) ?? Array.Empty<string>(); }
        catch (JsonException) { words = Array.Empty<string>(); }
        (int Exit, string Output) result;
        if (words.Length > 0 && words[0] == "show") { OnShow?.Invoke(); result = (0, ""); }
        else if (words.Length > 0 && words[0] == "quit" || words.Length > 1 && words[0] == "cmd")
        {
            int integrity = IntegrityProbe(pipe);
            string what = words[0] == "cmd" ? "cmd " + string.Join(' ', words.Skip(1).Take(2)) : "quit";   // module and verb only: arguments stay out of the log
            if (integrity < PipeNative.HighIntegrity)
            {
                _log.Warn($"old pipe request '{what}' refused: the caller runs at {PipeNative.IntegrityName(integrity)} integrity ({caller.AuditText}); programs use rigbay.exe");
                result = (2, LegacyRefusal);
            }
            else if (words[0] == "quit" && OnQuit is not null) { OnQuit(); result = (0, ""); }
            else if (words[0] == "cmd" && OnCommand is not null) result = await OnCommand(words.Skip(1).ToList()).ConfigureAwait(false);
            else result = (2, "unknown request");
        }
        else result = (2, "unknown request");
        await WriteAsync(pipe, new JsonObject { ["exit"] = result.Exit, ["output"] = result.Output }.ToJsonString()).ConfigureAwait(false);
    }

    /// <summary>Stops listening (the waiting instance closes; connections end at their next read). Does not block.</summary>
    public void Dispose() => _cts.Cancel();

    internal sealed class LineTooLongException : Exception { }

    /// <summary>Reads UTF-8 lines of at most <c>max</c> bytes; keeps bytes after a newline for the next call.</summary>
    internal sealed class LineReader(Stream stream, int max)
    {
        private readonly byte[] _buffer = new byte[8192];
        private readonly MemoryStream _line = new();
        private int _start, _end;

        /// <summary>The next line without its newline, or null at the end of the stream.</summary>
        public async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            _line.SetLength(0);
            while (true)
            {
                if (_start < _end)
                {
                    int newline = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
                    int take = (newline >= 0 ? newline : _end) - _start;
                    if (_line.Length + take > max) throw new LineTooLongException();
                    _line.Write(_buffer, _start, take);
                    if (newline >= 0)
                    {
                        _start = newline + 1;
                        var text = Encoding.UTF8.GetString(_line.GetBuffer(), 0, (int)_line.Length);
                        return text.EndsWith('\r') ? text[..^1] : text;
                    }
                    _start = _end = 0;
                }
                int read = await stream.ReadAsync(_buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (read == 0) return null;
                _start = 0;
                _end = read;
            }
        }
    }
}
