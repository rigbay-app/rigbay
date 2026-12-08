extern alias core;

using System.Security.Principal;
using System.Text.Json.Nodes;
using Rigbay.Cli.Mcp;
using Xunit;
using CoreAgent = core::Rigbay.Core.Agent;
using CoreHost = core::Rigbay.Core;

namespace Rigbay.Cli.Tests;

/// <summary>The owner's dialog, played by the test.</summary>
sealed class TestPrompt : CoreAgent.IAgentPrompt
{
    TaskCompletionSource<bool>? _held;

    public bool? Answer { get; set; } = true;   // null: hold the question until Release
    public int Asked;

    public Task<bool> AskAsync(CoreAgent.AgentApproval approval, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Asked);
        if (Answer is { } answer) return Task.FromResult(answer);
        var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        cancellationToken.Register(() => held.TrySetResult(false));
        _held = held;
        return held.Task;
    }

    public void Release(bool answer) => _held?.TrySetResult(answer);
}

/// <summary>
/// <c>rigbay mcp</c> against Rigbay's real agent service and pipe server (Rigbay.Core, protocol v2) on a test suffix, with the agent test module
/// running: the tools match <c>describe</c>, and a change goes through the owner's prompt.
/// </summary>
public sealed class McpCoreTests : IDisposable
{
    const string Module = "agent-test";
    const string Echo = "group.basic/row.echo";
    const string Label = "group.basic/row.label";

    readonly string _root = Path.Combine(Path.GetTempPath(), "rigbay-mcp-tests-" + Guid.NewGuid().ToString("N")[..10]);
    readonly CoreHost.RigbayHost _host;
    readonly CoreAgent.AgentService _service;
    readonly CoreAgent.AgentPipeServer _pipe;
    readonly TestPrompt _prompt = new();
    readonly string _suffix = "clitestcore" + Guid.NewGuid().ToString("N")[..8];

    public McpCoreTests()
    {
        var modules = Path.Combine(_root, "modules");
        Copy(Path.Combine(AppContext.BaseDirectory, "module-templates", Module), Path.Combine(modules, Module));
        _host = new CoreHost.RigbayHost(new CoreHost.RigbayHostOptions
        {
            ModulesRoot = modules,
            DataRoot = Path.Combine(_root, "data"),
            FolderSecurity = new CoreHost.Install.NoFolderSecurity(),
        });
        _host.Discover();
        foreach (var m in _host.Modules) m.Enable();
        _service = new CoreAgent.AgentService(_host, _prompt);
        _pipe = new CoreAgent.AgentPipeServer(CoreAgent.AgentWire.PipeName(WindowsIdentity.GetCurrent().User!.Value, _suffix), _host.Log.ForSource("pipe")) { Service = _service };
        _pipe.Start();
    }

    static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)));
        foreach (var d in Directory.GetDirectories(from)) Copy(d, Path.Combine(to, Path.GetFileName(d)));
    }

    public void Dispose()
    {
        _pipe.Dispose();
        _service.Dispose();
        _host.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    static string S(JsonNode? n) => n!.GetValue<string>();

    [Fact]
    public async Task Tools_list_matches_the_ops_of_the_real_describe()
    {
        await using var mcp = new McpSession(_suffix);
        var tools = (await mcp.Request("tools/list"))["result"]!["tools"]!.AsArray().Select(t => t!.AsObject()).ToList();
        var describe = await mcp.Call("describe");
        Assert.False(describe["result"]!["isError"]!.GetValue<bool>(), describe.ToJsonString());
        var data = describe["result"]!["structuredContent"]!;
        var ops = data["ops"]!.AsArray().Select(o => o!.AsObject()).ToList();

        Assert.Equal(ops.Select(o => S(o["op"]).Replace('.', '_')), tools.Select(t => S(t["name"])));
        foreach (var (op, tool) in ops.Zip(tools))
        {
            var schema = tool["inputSchema"]!.AsObject();
            var props = schema["properties"]!.AsObject();
            var args = op["args"]!.AsArray().Select(a => a!.AsObject()).ToList();
            Assert.Equal(args.Select(a => S(a["name"])), props.Select(p => p.Key).Where(k => k != McpTools.WaitArgument));
            Assert.Equal(args.Where(a => a["required"]!.GetValue<bool>()).Select(a => S(a["name"])), schema["required"]?.AsArray().Select(S) ?? Enumerable.Empty<string>());
            foreach (var a in args)
            {
                var p = props[S(a["name"])]!;
                Assert.Equal(S(a["help"]), S(p["description"]));
                var type = S(a["type"]);
                var expected = type switch
                {
                    "string[]" or "object[]" => "array",
                    "value" => null,
                    _ => type,
                };
                if (expected is not null) Assert.Equal(expected, S(p["type"]));
                if (a["values"] is JsonArray values) Assert.Equal(values.Select(S), p["enum"]!.AsArray().Select(S));
            }
            var kind = S(op["kind"]);
            Assert.Equal(kind == "write" || kind == "read_or_write" || S(op["op"]) == "wait", props.ContainsKey(McpTools.WaitArgument));
            Assert.Contains(S(op["summary"]).TrimEnd('.'), S(tool["description"]));
            if (kind == "read") Assert.True(tool["annotations"]!["readOnlyHint"]!.GetValue<bool>());
            if (kind == "write") Assert.False(tool["annotations"]!["readOnlyHint"]!.GetValue<bool>());
        }
        // the module's own parts are arguments, found through describe: the agent test module is there with its rows
        var module = data["modules"]!.AsArray().Single(m => S(m!["id"]) == Module)!;
        Assert.Contains(module["rows"]!.AsArray(), r => S(r!["id"]) == Echo);
    }

    [Fact]
    public async Task A_change_through_MCP_waits_for_the_owner_approved_denied_and_pending_then_wait()
    {
        await using var mcp = new McpSession(_suffix);
        JsonObject Set(bool value, int? wait = null)
        {
            var a = new JsonObject { ["module"] = Module, ["row"] = Echo, ["value"] = value };
            if (wait is not null) a["wait"] = wait;
            return a;
        }

        _prompt.Answer = true;
        var approved = await mcp.Call("page_set", Set(true));
        Assert.False(approved["result"]!["isError"]!.GetValue<bool>(), approved.ToJsonString());
        Assert.True(approved["result"]!["structuredContent"]!["value"]!.GetValue<bool>());
        Assert.Equal(1, _prompt.Asked);

        _prompt.Answer = false;
        var denied = await mcp.Call("page_set", Set(false));
        Assert.True(denied["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal("denied", S(denied["result"]!["structuredContent"]!["error"]!["code"]));
        Assert.Equal(2, _prompt.Asked);
        // the identical request again (another wait is not another request): refused at once, the owner is not asked again
        _prompt.Answer = true;
        var again = await mcp.Call("page_set", Set(false, wait: 3));
        Assert.Equal("denied", S(again["result"]!["structuredContent"]!["error"]!["code"]));
        Assert.Equal(2, _prompt.Asked);

        // the read shows the value the owner approved, not the denied one
        var page = await mcp.Call("page_get", new JsonObject { ["module"] = Module });
        var row = page["result"]!["structuredContent"]!["groups"]!.AsArray().SelectMany(g => g!["rows"]!.AsArray()).Single(r => S(r!["id"]) == Echo)!;
        Assert.True(row["value"]!.GetValue<bool>());

        _prompt.Answer = null;   // the owner does not answer in time
        var pending = await mcp.Call("page_set", new JsonObject { ["module"] = Module, ["row"] = Label, ["value"] = "from-mcp", ["wait"] = 1 });
        Assert.False(pending["result"]!["isError"]!.GetValue<bool>(), pending.ToJsonString());
        var s = pending["result"]!["structuredContent"]!;
        Assert.Equal("pending", S(s["status"]));
        var request = S(s["request"]);
        var busy = await mcp.Call("page_press", new JsonObject { ["module"] = Module, ["row"] = "group.basic/row.clear", ["wait"] = 1 });
        Assert.Equal("busy", S(busy["result"]!["structuredContent"]!["error"]!["code"]));
        _ = Task.Run(async () => { await Task.Delay(300); _prompt.Release(true); });
        var done = await mcp.Call("wait", new JsonObject { ["request"] = request, ["wait"] = 10 });
        Assert.False(done["result"]!["isError"]!.GetValue<bool>(), done.ToJsonString());
        Assert.Equal("from-mcp", S(done["result"]!["structuredContent"]!["value"]));
    }
}
