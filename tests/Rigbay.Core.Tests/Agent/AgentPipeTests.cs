using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using Rigbay.Core.Agent;
using Xunit;
using Xunit.Abstractions;

namespace Rigbay.Core.Tests.Agent;

/// <summary>The instance pipe with a test suffix (never the default name: the owner's Rigbay listens there).</summary>
[SupportedOSPlatform("windows")]
public sealed class AgentPipeTests(ITestOutputHelper output)
{
    private static string NewName() => AgentWire.PipeName(WindowsIdentity.GetCurrent().User!.Value, "t" + Guid.NewGuid().ToString("N")[..12]);

    private sealed class Server : IDisposable
    {
        public Server(AgentService? service = null, Func<NamedPipeServerStream, int>? probe = null)
        {
            Name = NewName();
            Pipe = new AgentPipeServer(Name, Log) { Service = service };
            if (probe is not null) Pipe.IntegrityProbe = probe;
            Pipe.OnShow = () => Interlocked.Increment(ref Shows);
            Pipe.OnQuit = () => Interlocked.Increment(ref Quits);
            Pipe.OnCommand = words => { Commands.Add(string.Join(' ', words)); return Task.FromResult((0, "ran " + string.Join(' ', words))); };
        }

        public string Name { get; }
        public AgentPipeServer Pipe { get; }
        public ListLog Log { get; } = new();
        public int Shows, Quits;
        public List<string> Commands { get; } = new();

        public void Start() => Pipe.Start();
        public void Dispose() => Pipe.Dispose();
    }

    private static async Task<NamedPipeClientStream> Connect(string name, string server = ".", int timeoutMs = 5000)
    {
        var client = new NamedPipeClientStream(server, name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(timeoutMs);
        return client;
    }

    private static async Task<string?> Exchange(NamedPipeClientStream client, string line, StreamReader? reader = null)
    {
        var bytes = new UTF8Encoding(false).GetBytes(line + "\n");
        await client.WriteAsync(bytes);
        await client.FlushAsync();
        reader ??= new StreamReader(client, new UTF8Encoding(false), false, 4096, leaveOpen: true);
        return await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static async Task<string?> Once(string name, string line)
    {
        using var client = await Connect(name);
        return await Exchange(client, line);
    }

    [Fact]
    public async Task V2_requests_are_answered_on_one_connection_one_after_the_other()
    {
        using var kit = new AgentKit(start: false);
        using var server = new Server(kit.Service);
        server.Start();
        using var client = await Connect(server.Name);
        using var reader = new StreamReader(client, new UTF8Encoding(false), false, 4096, leaveOpen: true);
        var hello = JsonNode.Parse((await Exchange(client, "{\"v\":2,\"id\":\"1\",\"op\":\"hello\"}", reader))!)!;
        Assert.True(hello["ok"]!.GetValue<bool>());
        Assert.Equal("1", hello["id"]!.GetValue<string>());
        var status = JsonNode.Parse((await Exchange(client, "{\"v\":2,\"id\":\"2\",\"op\":\"status\"}", reader))!)!;
        Assert.True(status["ok"]!.GetValue<bool>());
        var bad = JsonNode.Parse((await Exchange(client, "nonsense", reader))!)!;
        Assert.Equal(AgentErrors.BadRequest, bad["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task Without_a_service_v2_is_unavailable()
    {
        using var server = new Server();
        server.Start();
        var reply = JsonNode.Parse((await Once(server.Name, "{\"v\":2,\"op\":\"hello\"}"))!)!;
        Assert.Equal(AgentErrors.Unavailable, reply["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_old_protocol_answers_show_for_anyone_and_cmd_and_quit_only_for_an_elevated_caller()
    {
        int integrity = PipeNative.MediumIntegrity;
        using var server = new Server(probe: _ => integrity);
        server.Start();

        Assert.Equal("{\"exit\":0,\"output\":\"\"}", await Once(server.Name, "[\"show\"]"));
        Assert.Equal(1, server.Shows);

        var refused = JsonNode.Parse((await Once(server.Name, "[\"cmd\",\"watch\",\"pause\",\"arg-q7x\"]"))!)!;
        Assert.Equal(2, refused["exit"]!.GetValue<int>());
        Assert.Equal(AgentPipeServer.LegacyRefusal, refused["output"]!.GetValue<string>());
        Assert.Equal(2, JsonNode.Parse((await Once(server.Name, "[\"quit\"]"))!)!["exit"]!.GetValue<int>());
        Assert.Empty(server.Commands);
        Assert.Equal(0, server.Quits);
        Assert.Contains(server.Log.Lines, l => l.Contains("old pipe request 'cmd watch pause' refused: the caller runs at medium integrity", StringComparison.Ordinal));
        Assert.DoesNotContain(server.Log.Lines, l => l.Contains("arg-q7x", StringComparison.Ordinal));   // arguments stay out of the log

        integrity = PipeNative.HighIntegrity;
        var ran = JsonNode.Parse((await Once(server.Name, "[\"cmd\",\"watch\",\"status\"]"))!)!;
        Assert.Equal(0, ran["exit"]!.GetValue<int>());
        Assert.Equal("ran watch status", ran["output"]!.GetValue<string>());
        Assert.Equal(0, JsonNode.Parse((await Once(server.Name, "[\"quit\"]"))!)!["exit"]!.GetValue<int>());
        Assert.Equal(1, server.Quits);
        Assert.Equal(2, JsonNode.Parse((await Once(server.Name, "[\"what\"]"))!)!["exit"]!.GetValue<int>());
    }

    [Fact]
    public async Task The_real_probe_reads_the_clients_own_integrity()
    {
        int seen = -1;
        using var server = new Server(probe: pipe => seen = PipeNative.ClientIntegrity(pipe));
        server.Start();
        var reply = JsonNode.Parse((await Once(server.Name, "[\"cmd\",\"x\",\"y\"]"))!)!;
        int mine = PipeNative.ProcessIntegrity();
        output.WriteLine($"this test process runs at {PipeNative.IntegrityName(mine)} integrity (0x{mine:X})");
        Assert.Equal(mine, seen);
        Assert.Equal(mine >= PipeNative.HighIntegrity ? 0 : 2, reply["exit"]!.GetValue<int>());
    }

    [Fact]
    public async Task A_line_over_64_KiB_is_refused_and_the_fifth_connection_is_busy()
    {
        using var kit = new AgentKit(start: false);
        using var server = new Server(kit.Service);
        server.Start();
        var tooLong = JsonNode.Parse((await Once(server.Name, "{\"v\":2,\"op\":\"hello\",\"x\":\"" + new string('a', AgentWire.MaxRequestBytes) + "\"}"))!)!;
        Assert.Equal(AgentErrors.BadRequest, tooLong["error"]!["code"]!.GetValue<string>());

        var open = new List<NamedPipeClientStream>();
        try
        {
            for (int i = 0; i < AgentWire.MaxConnections; i++)
            {
                var c = await Connect(server.Name);
                open.Add(c);
                Assert.Contains("\"ok\":true", await Exchange(c, "{\"v\":2,\"op\":\"hello\"}"));
            }
            var fifth = JsonNode.Parse((await Once(server.Name, "{\"v\":2,\"op\":\"hello\"}"))!)!;
            Assert.Equal(AgentErrors.Busy, fifth["error"]!["code"]!.GetValue<string>());
            open[0].Dispose();
            open.RemoveAt(0);
            await Task.Delay(200);
            Assert.Contains("\"ok\":true", await Once(server.Name, "{\"v\":2,\"op\":\"hello\"}"));
        }
        finally { foreach (var c in open) c.Dispose(); }
    }

    [Fact]
    public async Task A_silent_or_idle_connection_is_closed()
    {
        using var kit = new AgentKit(start: false);
        using var server = new Server(kit.Service);
        server.Pipe.FirstLineTimeout = TimeSpan.FromMilliseconds(300);
        server.Pipe.IdleTimeout = TimeSpan.FromMilliseconds(300);
        server.Start();

        using (var silent = await Connect(server.Name))
        {
            var buffer = new byte[16];
            var read = await silent.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, read);                                  // the server hung up
        }
        using (var idle = await Connect(server.Name))
        {
            using var reader = new StreamReader(idle, new UTF8Encoding(false), false, 4096, leaveOpen: true);
            Assert.Contains("\"ok\":true", await Exchange(idle, "{\"v\":2,\"op\":\"hello\"}", reader));
            Assert.Null(await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        }
    }

    [Fact]
    public async Task The_acl_allows_the_owner_and_denies_network_logons()
    {
        using var server = new Server();
        server.Start();
        using var client = await Connect(server.Name);
        var rules = client.GetAccessControl().GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToList();
        var user = WindowsIdentity.GetCurrent().User!;
        var network = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
        Assert.Equal(2, rules.Count);
        Assert.Contains(rules, r => r.IdentityReference.Equals(user) && r.AccessControlType == AccessControlType.Allow && r.PipeAccessRights.HasFlag(PipeAccessRights.FullControl));
        Assert.Contains(rules, r => r.IdentityReference.Equals(network) && r.AccessControlType == AccessControlType.Deny);
    }

    [Fact]
    public async Task A_remote_client_through_the_SMB_loopback_is_refused()
    {
        // control: a pipe made the .NET way (no PIPE_REJECT_REMOTE_CLIENTS, default ACL) reached through \\localhost\pipe\..., which is a remote client
        var controlName = NewName() + ".control";
        using var control = new NamedPipeServerStream(controlName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var accept = control.WaitForConnectionAsync();
        bool controlReached;
        try
        {
            using var remote = await Connect(controlName, "localhost", 3000);
            await accept.WaitAsync(TimeSpan.FromSeconds(3));
            controlReached = true;
        }
        catch (Exception ex)
        {
            output.WriteLine("inconclusive: the SMB loopback did not reach even the control pipe (Server service off?): " + ex.GetType().Name + " " + ex.Message);
            controlReached = false;
        }
        if (!controlReached) return;

        using var server = new Server();
        server.Start();
        await Task.Delay(100);
        Exception? refused = null;
        try
        {
            using var remote = await Connect(server.Name, "localhost", 3000);
            await Exchange(remote, "[\"show\"]");
        }
        catch (Exception ex) { refused = ex; }
        Assert.NotNull(refused);
        output.WriteLine("the real pipe refused the remote client: " + refused!.GetType().Name + " " + refused.Message);
        Assert.Equal(0, server.Shows);
    }

    [Fact]
    public void Pipe_names_take_a_checked_suffix()
    {
        Assert.Equal("Rigbay.App.S-1-5-21-1", AgentWire.PipeName("S-1-5-21-1", null));
        Assert.Equal("Rigbay.App.S-1-5-21-1.agtest", AgentWire.PipeName("S-1-5-21-1", "agtest"));
        Assert.False(AgentWire.IsValidSuffix("a.b"));
        Assert.False(AgentWire.IsValidSuffix(""));
        Assert.False(AgentWire.IsValidSuffix(new string('a', 33)));
        Assert.True(AgentWire.IsValidSuffix("ag1-live_2"));
    }
}
