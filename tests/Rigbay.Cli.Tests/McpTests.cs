using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Rigbay.Cli.Mcp;
using Rigbay.Core.Agent;
using Xunit;

namespace Rigbay.Cli.Tests;

/// <summary><c>rigbay mcp</c> against a fake Rigbay on a test pipe suffix (never the owner's pipe).</summary>
public sealed class McpTests
{
    static string NoRigbay() => "clitestnone" + Guid.NewGuid().ToString("N")[..8];

    static string S(JsonNode? n) => n!.GetValue<string>();

    static JsonObject Structured(JsonObject response) => response["result"]!["structuredContent"]!.AsObject();

    static bool IsError(JsonObject response) => response["result"]!["isError"]!.GetValue<bool>();

    static string Text(JsonObject response) => S(response["result"]!["content"]![0]!["text"]);

    // ------------------------------------------------------------------------------------------------------------------ handshake

    [Fact]
    public async Task Legacy_clients_get_initialize_with_version_negotiation_then_ping_and_tools()
    {
        await using var mcp = new McpSession(NoRigbay());
        var init = await mcp.Request("initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-06-18",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "test", ["version"] = "1" },
        }, modern: false);
        var r = init["result"]!;
        Assert.Equal("2025-06-18", S(r["protocolVersion"]));
        Assert.False(r["capabilities"]!["tools"]!["listChanged"]!.GetValue<bool>());
        Assert.Equal("rigbay", S(r["serverInfo"]!["name"]));
        Assert.Contains("Approve", S(r["instructions"]));
        Assert.Null(r["resultType"]);   // legacy results keep their old shape

        mcp.Send(McpSession.Message("notifications/initialized"));
        Assert.Equal("{}", (await mcp.Request("ping", modern: false))["result"]!.ToJsonString());
        var list = await mcp.Request("tools/list", modern: false);
        Assert.Equal(AgentCatalog.Ops.Count, list["result"]!["tools"]!.AsArray().Count);
        Assert.Null(list["result"]!["ttlMs"]);

        // a version the server does not know: it answers with the newest one it speaks
        var other = await mcp.Request("initialize", new JsonObject { ["protocolVersion"] = "2099-01-01", ["capabilities"] = new JsonObject() }, modern: false);
        Assert.Equal(McpServer.LegacyVersions[0], S(other["result"]!["protocolVersion"]));
        Assert.Equal(0, await mcp.Close());
    }

    [Fact]
    public async Task Modern_clients_get_server_discover_and_stateless_requests_with_resultType_and_serverInfo()
    {
        await using var mcp = new McpSession(NoRigbay());
        var d = (await mcp.Request("server/discover"))["result"]!;
        Assert.Equal(McpSession.Modern, S(d["supportedVersions"]![0]));
        Assert.Contains("2025-11-25", d["supportedVersions"]!.AsArray().Select(S));
        Assert.NotNull(d["capabilities"]!["tools"]);
        Assert.Equal("complete", S(d["resultType"]));
        Assert.Equal("rigbay", S(d["_meta"]!["io.modelcontextprotocol/serverInfo"]!["name"]));
        Assert.True(d["ttlMs"]!.GetValue<int>() > 0);
        Assert.Equal("private", S(d["cacheScope"]));

        // no initialize: every request carries its version
        var list = (await mcp.Request("tools/list"))["result"]!;
        Assert.Equal("complete", S(list["resultType"]));
        Assert.True(list["ttlMs"]!.GetValue<int>() > 0);
        Assert.NotNull(list["_meta"]!["io.modelcontextprotocol/serverInfo"]);
    }

    [Fact]
    public async Task An_unknown_version_or_missing_capabilities_are_refused_as_the_specification_says()
    {
        await using var mcp = new McpSession(NoRigbay());
        var bad = await mcp.Request("tools/list", new JsonObject { ["_meta"] = McpSession.Meta("1900-01-01") });
        Assert.Equal(McpServer.UnsupportedVersion, bad["error"]!["code"]!.GetValue<int>());
        Assert.Equal("1900-01-01", S(bad["error"]!["data"]!["requested"]));
        Assert.Contains(McpSession.Modern, bad["error"]!["data"]!["supported"]!.AsArray().Select(S));

        var meta = McpSession.Meta();
        meta.Remove("io.modelcontextprotocol/clientCapabilities");
        var missing = await mcp.Request("tools/list", new JsonObject { ["_meta"] = meta });
        Assert.Equal(McpServer.InvalidParams, missing["error"]!["code"]!.GetValue<int>());
    }

    // ------------------------------------------------------------------------------------------------------------------ the tools

    [Fact]
    public async Task Tools_list_has_one_tool_per_op_with_the_ops_arguments_and_honest_hints()
    {
        await using var mcp = new McpSession(NoRigbay());
        var tools = (await mcp.Request("tools/list"))["result"]!["tools"]!.AsArray().Select(t => t!.AsObject()).ToList();
        Assert.Equal(AgentCatalog.Ops.Select(o => o.Name.Replace('.', '_')), tools.Select(t => S(t["name"])));
        foreach (var (op, tool) in AgentCatalog.Ops.Zip(tools))
        {
            var schema = tool["inputSchema"]!.AsObject();
            Assert.Equal("object", S(schema["type"]));
            Assert.False(schema["additionalProperties"]!.GetValue<bool>());
            var properties = schema["properties"]!.AsObject().Select(p => p.Key).ToList();
            var expected = op.Args.Select(a => a.Name).ToList();
            if (McpTools.TakesWait(op)) expected.Add("wait");
            Assert.Equal(expected, properties);
            var required = schema["required"]?.AsArray().Select(S).ToList() ?? new List<string>();
            Assert.Equal(op.Args.Where(a => a.Required).Select(a => a.Name), required);
            foreach (var a in op.Args.Where(a => a.Values is not null))
                Assert.Equal(a.Values!, schema["properties"]![a.Name]!["enum"]!.AsArray().Select(S));

            var hints = tool["annotations"]!.AsObject();
            bool readOnly = hints["readOnlyHint"]!.GetValue<bool>();
            Assert.Equal(op.Kind is OpKind.Read || op.Name is "hello" or "wait", readOnly);
            var description = S(tool["description"]);
            Assert.StartsWith(op.Summary.TrimEnd('.'), description);
            if (op.Kind == OpKind.Write) Assert.Contains("waits for the owner to press Approve in the Rigbay window", description);
            if (op.Kind == OpKind.Read) Assert.Contains("never asks the owner", description);
            Assert.Equal(op.Name is "modules.check" or "modules.install" or "modules.update", hints["openWorldHint"]!.GetValue<bool>());
        }
        bool Destructive(string name) => tools.Single(t => S(t["name"]) == name)["annotations"]!["destructiveHint"]?.GetValue<bool>() ?? true;
        Assert.True(Destructive("modules_remove"));
        Assert.True(Destructive("plans_revoke"));
        Assert.True(Destructive("app_quit"));
        Assert.False(Destructive("page_set"));
        Assert.False(Destructive("settings_set"));
        Assert.True(tools.Single(t => S(t["name"]) == "page_set")["annotations"]!["idempotentHint"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_read_returns_data_as_text_and_structured_content_and_sends_no_wait()
    {
        var data = new JsonObject { ["app_version"] = "0.1.5", ["modules"] = new JsonObject { ["total"] = 3 } };
        using var fake = new FakeRigbay(_ => FakeRigbay.Ok(data.DeepClone()));
        await using var mcp = new McpSession(fake.Suffix);
        var r = await mcp.Call("status");
        Assert.False(IsError(r));
        Assert.Equal(data.ToJsonString(), JsonNode.Parse(Text(r))!.ToJsonString());
        Assert.Equal(data.ToJsonString(), Structured(r).ToJsonString());
        Assert.Equal("complete", S(r["result"]!["resultType"]));
        var sent = fake.Last;
        Assert.Equal(2, sent["v"]!.GetValue<int>());
        Assert.Equal("status", S(sent["op"]));
        Assert.Null(sent["wait"]);

        // a legacy 2025-03-26 session has no structured content
        var init = await mcp.Request("initialize", new JsonObject { ["protocolVersion"] = "2025-03-26", ["capabilities"] = new JsonObject() }, modern: false);
        Assert.Equal("2025-03-26", S(init["result"]!["protocolVersion"]));
        var old = await mcp.Call("status", modern: false);
        Assert.Null(old["result"]!["structuredContent"]);
        Assert.Null(old["result"]!["resultType"]);
        Assert.Equal(data.ToJsonString(), JsonNode.Parse(Text(old))!.ToJsonString());
    }

    [Fact]
    public async Task A_write_sends_the_op_args_and_a_wait_of_50_seconds_unless_the_call_gives_one()
    {
        using var fake = new FakeRigbay(r => FakeRigbay.Ok(new JsonObject { ["row"] = r["args"]!["row"]!.DeepClone(), ["value"] = r["args"]!["value"]!.DeepClone(), ["changed"] = true }));
        await using var mcp = new McpSession(fake.Suffix);
        var r = await mcp.Call("page_set", new JsonObject { ["module"] = "agent-test", ["row"] = "group.basic/row.echo", ["value"] = true });
        Assert.False(IsError(r));
        Assert.True(Structured(r)["changed"]!.GetValue<bool>());
        var sent = fake.Last;
        Assert.Equal("page.set", S(sent["op"]));
        Assert.Equal(50, sent["wait"]!.GetValue<int>());
        Assert.Equal(new[] { "module", "row", "value" }, sent["args"]!.AsObject().Select(p => p.Key));
        Assert.True(sent["args"]!["value"]!.GetValue<bool>());

        await mcp.Call("page_press", new JsonObject { ["module"] = "agent-test", ["row"] = "group.basic/row.clear", ["wait"] = 5 });
        Assert.Equal(5, fake.Last["wait"]!.GetValue<int>());
        Assert.Null(fake.Last["args"]!["wait"]);   // the MCP-only argument is not passed on

        var bad = await mcp.Call("page_press", new JsonObject { ["module"] = "m", ["row"] = "r", ["wait"] = 9999 });
        Assert.True(IsError(bad));
        Assert.Equal(AgentErrors.BadArgs, S(Structured(bad)["error"]!["code"]));
    }

    [Fact]
    public async Task The_default_wait_can_be_set_for_the_whole_server()
    {
        using var fake = new FakeRigbay(_ => FakeRigbay.Ok(new JsonObject()));
        await using var mcp = new McpSession(fake.Suffix, defaultWait: 20);
        await mcp.Call("app_restart");
        Assert.Equal(20, fake.Last["wait"]!.GetValue<int>());
        await mcp.Call("verbs_run", new JsonObject { ["module"] = "watch", ["verb"] = "pause", ["args"] = new JsonArray("30") });
        Assert.Equal(20, fake.Last["wait"]!.GetValue<int>());
        Assert.Equal(new[] { "30" }, fake.Last["args"]!["args"]!.AsArray().Select(S));
    }

    [Fact]
    public async Task Denied_busy_disabled_and_other_errors_are_tool_errors_with_the_code_and_message()
    {
        var replies = new Queue<string>(new[]
        {
            FakeRigbay.Error(AgentErrors.Denied, "The owner said no."),
            FakeRigbay.Error(AgentErrors.Busy, "Another agent request is waiting for the owner or running."),
            FakeRigbay.Error(AgentErrors.Disabled, "Agents are switched off in Rigbay's Settings."),
            FakeRigbay.Error(AgentErrors.Failed, "The change ran and failed.", new JsonObject { ["steps"] = new JsonArray(new JsonObject { ["index"] = 0, ["ran"] = true, ["ok"] = false }) }),
        });
        using var fake = new FakeRigbay(_ => { lock (replies) return replies.Dequeue(); });
        await using var mcp = new McpSession(fake.Suffix);
        var args = new JsonObject { ["module"] = "agent-test", ["row"] = "group.basic/row.clear" };

        var denied = await mcp.Call("page_press", args.DeepClone().AsObject());
        Assert.True(IsError(denied));
        Assert.Equal(AgentErrors.Denied, S(Structured(denied)["error"]!["code"]));
        Assert.Equal("The owner said no.", S(Structured(denied)["error"]!["message"]));
        Assert.StartsWith("error denied: The owner said no.", Text(denied));
        Assert.Contains("Do not send the identical request again", S(Structured(denied)["hint"]));

        var busy = await mcp.Call("page_press", args.DeepClone().AsObject());
        Assert.Equal(AgentErrors.Busy, S(Structured(busy)["error"]!["code"]));
        var disabled = await mcp.Call("status");
        Assert.True(IsError(disabled));
        Assert.Equal(AgentErrors.Disabled, S(Structured(disabled)["error"]!["code"]));
        Assert.Contains("Allow agents", S(Structured(disabled)["hint"]));
        var failed = await mcp.Call("page_press", args.DeepClone().AsObject());
        Assert.False(Structured(failed)["data"]!["steps"]![0]!["ok"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Pending_is_a_normal_result_that_names_the_wait_tool_and_wait_returns_the_outcome()
    {
        const string id = "r-0123456789abcdef";
        using var fake = new FakeRigbay(r => S(r["op"]) switch
        {
            "page.press" => FakeRigbay.Error(AgentErrors.Pending, $"The owner has not answered yet; the question stays open in the Rigbay window. Call wait with request {id} for the outcome.",
                new JsonObject { ["request"] = id, ["op"] = "page.press", ["asked_at"] = "2026-12-08T10:00:00+07:00", ["state"] = "waiting_for_owner" }),
            "wait" => FakeRigbay.Ok(new JsonObject { ["row"] = "group.basic/row.clear", ["message"] = "Cleared." }),
            _ => FakeRigbay.Error(AgentErrors.UnknownOp, "?"),
        });
        await using var mcp = new McpSession(fake.Suffix);
        var pending = await mcp.Call("page_press", new JsonObject { ["module"] = "agent-test", ["row"] = "group.basic/row.clear", ["wait"] = 0 });
        Assert.False(IsError(pending));
        var s = Structured(pending);
        Assert.Equal("pending", S(s["status"]));
        Assert.Equal(id, S(s["request"]));
        Assert.Equal("wait", S(s["next"]!["tool"]));
        Assert.Equal(id, S(s["next"]!["arguments"]!["request"]));
        Assert.Equal("waiting_for_owner", S(s["state"]));
        Assert.StartsWith("PENDING:", Text(pending));
        Assert.Contains("`wait` tool", Text(pending));
        Assert.Equal(0, fake.Last["wait"]!.GetValue<int>());

        var done = await mcp.Call("wait", new JsonObject { ["request"] = id });
        Assert.False(IsError(done));
        Assert.Equal("Cleared.", S(Structured(done)["message"]));
        Assert.Equal("wait", S(fake.Last["op"]));
        Assert.Equal(id, S(fake.Last["args"]!["request"]));
        Assert.Equal(50, fake.Last["wait"]!.GetValue<int>());
    }

    [Fact]
    public async Task Rigbay_not_running_answers_not_running_with_the_hint_to_call_app_start()
    {
        await using var mcp = new McpSession(NoRigbay());
        var r = await mcp.Call("describe");
        Assert.True(IsError(r));
        Assert.Equal(AgentErrors.NotRunning, S(Structured(r)["error"]!["code"]));
        Assert.Contains("app_start", S(Structured(r)["error"]!["message"]));
        Assert.Contains("app_start", S(Structured(r)["hint"]));
    }

    [Fact]
    public async Task Unknown_tools_and_bad_params_are_protocol_errors()
    {
        await using var mcp = new McpSession(NoRigbay());
        var unknown = await mcp.Call("frobnicate");
        Assert.Equal(McpServer.InvalidParams, unknown["error"]!["code"]!.GetValue<int>());
        Assert.Contains("frobnicate", S(unknown["error"]!["message"]));
        var notObject = await mcp.Request("tools/call", new JsonObject { ["name"] = "status", ["arguments"] = new JsonArray(1) });
        Assert.Equal(McpServer.InvalidParams, notObject["error"]!["code"]!.GetValue<int>());
        var noName = await mcp.Request("tools/call", new JsonObject());
        Assert.Equal(McpServer.InvalidParams, noName["error"]!["code"]!.GetValue<int>());
        var method = await mcp.Request("resources/list");
        Assert.Equal(McpServer.MethodNotFound, method["error"]!["code"]!.GetValue<int>());
    }

    // ------------------------------------------------------------------------------------------------------------------ robustness

    [Fact]
    public async Task Malformed_input_gets_json_rpc_errors_and_the_server_keeps_going()
    {
        await using var mcp = new McpSession(NoRigbay());
        mcp.SendRaw("this is not json");
        var parse = (await mcp.Next()).AsObject();
        Assert.Equal(McpServer.ParseError, parse["error"]!["code"]!.GetValue<int>());
        Assert.Null(parse["id"]);
        mcp.SendRaw("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"");   // cut off
        Assert.Equal(McpServer.ParseError, (await mcp.Next())["error"]!["code"]!.GetValue<int>());
        mcp.SendRaw("42");
        Assert.Equal(McpServer.InvalidRequest, (await mcp.Next())["error"]!["code"]!.GetValue<int>());
        mcp.SendRaw("{}");
        Assert.Equal(McpServer.InvalidRequest, (await mcp.Next())["error"]!["code"]!.GetValue<int>());
        mcp.SendRaw("{\"jsonrpc\":\"1.0\",\"id\":7,\"method\":\"ping\"}");
        var version = (await mcp.Next()).AsObject();
        Assert.Equal(McpServer.InvalidRequest, version["error"]!["code"]!.GetValue<int>());
        Assert.Equal(7, version["id"]!.GetValue<int>());
        mcp.SendRaw("{\"jsonrpc\":\"2.0\",\"id\":{\"x\":1},\"method\":\"ping\"}");
        Assert.Equal(McpServer.InvalidRequest, (await mcp.Next())["error"]!["code"]!.GetValue<int>());
        mcp.SendRaw("{\"jsonrpc\":\"2.0\",\"id\":8,\"method\":\"ping\",\"params\":[1,2]}");
        Assert.Equal(McpServer.InvalidParams, (await mcp.Next())["error"]!["code"]!.GetValue<int>());
        mcp.SendRaw("[]");
        Assert.Equal(McpServer.InvalidRequest, (await mcp.Next())["error"]!["code"]!.GetValue<int>());
        mcp.Input.Push(new byte[] { 0xFF, 0xFE, 0x80, (byte)'\n' });   // not UTF-8
        Assert.Equal(McpServer.ParseError, (await mcp.Next())["error"]!["code"]!.GetValue<int>());
        mcp.SendRaw("");
        mcp.SendRaw("   ");
        mcp.SendRaw("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/whatever\"}");
        mcp.SendRaw("{\"jsonrpc\":\"2.0\",\"id\":99,\"result\":{}}");   // a response from the client: no answer
        Assert.True(await mcp.Quiet(300));

        // a batch of two pings, and a message longer than the limit
        mcp.SendRaw("[{\"jsonrpc\":\"2.0\",\"id\":\"a\",\"method\":\"ping\"},{\"jsonrpc\":\"2.0\",\"id\":\"b\",\"method\":\"ping\"}]");
        var batch = (await mcp.Next()).AsArray();
        Assert.Equal(new[] { "a", "b" }, batch.Select(x => S(x!["id"])).OrderBy(x => x));
        mcp.SendRaw("{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":\"ping\",\"params\":{\"pad\":\"" + new string('x', McpServer.MaxLineBytes + 10) + "\"}}");
        var big = (await mcp.Next()).AsObject();
        Assert.Equal(McpServer.InvalidRequest, big["error"]!["code"]!.GetValue<int>());

        // still alive, CRLF line ends and a BOM are accepted
        mcp.Input.Push("﻿{\"jsonrpc\":\"2.0\",\"id\":10,\"method\":\"ping\"}\r\n");
        Assert.Equal(10, (await mcp.Response(10))["id"]!.GetValue<int>());
        Assert.Equal(0, await mcp.Close());
        // every line on stdout is one JSON-RPC message
        foreach (var line in mcp.Output.Everything.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var node = JsonNode.Parse(line);
            foreach (var m in node is JsonArray a ? a.Select(x => x!) : new[] { node! }) Assert.Equal("2.0", S(m["jsonrpc"]));
        }
    }

    [Fact]
    public async Task A_large_reply_and_a_large_request_pass_through_whole()
    {
        var blob = new string('x', 900_000) + "é漢";
        using var fake = new FakeRigbay(r => FakeRigbay.Ok(new JsonObject { ["blob"] = blob, ["got"] = r["args"]!["value"]!.GetValue<string>().Length }));
        await using var mcp = new McpSession(fake.Suffix);
        var value = new string('v', 60_000);
        var r = await mcp.Call("page_set", new JsonObject { ["module"] = "m", ["row"] = "r", ["value"] = value });
        Assert.False(IsError(r));
        Assert.Equal(blob, S(Structured(r)["blob"]));
        Assert.Equal(60_000, Structured(r)["got"]!.GetValue<int>());
        Assert.Contains(blob, Text(r));
    }

    [Fact]
    public async Task Calls_run_concurrently_and_a_cancelled_call_gets_no_response()
    {
        var release = new TaskCompletionSource();
        using var fake = new FakeRigbay(async r =>
        {
            if (S(r["op"]) == "wait") { await release.Task.WaitAsync(TimeSpan.FromSeconds(20)); return FakeRigbay.Ok(new JsonObject { ["late"] = true }); }
            return FakeRigbay.Ok(new JsonObject { ["op"] = r["op"]!.DeepClone() });
        });
        await using var mcp = new McpSession(fake.Suffix);
        mcp.Send(McpSession.Message("tools/call", new JsonObject { ["name"] = "wait", ["arguments"] = new JsonObject { ["request"] = "r-1" }, ["_meta"] = McpSession.Meta() }, 1));
        var fast = await mcp.Call("status");   // answers while call 1 still waits
        Assert.Equal("status", S(Structured(fast)["op"]));

        mcp.Send(McpSession.Message("notifications/cancelled", new JsonObject { ["requestId"] = 1, ["reason"] = "test" }));
        Assert.True(await mcp.Quiet(500));
        release.SetResult();
        Assert.True(await mcp.Quiet(800));   // no response to the cancelled call, ever
        Assert.NotNull((await mcp.Request("ping"))["result"]);   // and the server still answers
    }

    [Fact]
    public async Task Closing_stdin_waits_for_calls_in_flight_then_exits_zero()
    {
        using var fake = new FakeRigbay(async _ => { await Task.Delay(700); return FakeRigbay.Ok(new JsonObject { ["done"] = true }); });
        await using var mcp = new McpSession(fake.Suffix);
        mcp.Send(McpSession.Message("tools/call", new JsonObject { ["name"] = "status", ["_meta"] = McpSession.Meta() }, "last"));
        Assert.Equal(0, await mcp.Close());
        var r = await mcp.Response("last");
        Assert.True(Structured(r)["done"]!.GetValue<bool>());
    }

    // ------------------------------------------------------------------------------------------------------------------ the real exe

    static (string File, string Prefix) Exe()
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "rigbay.exe");
        if (File.Exists(exe)) return (exe, "");
        return ("dotnet", "\"" + Path.Combine(AppContext.BaseDirectory, "rigbay.dll") + "\" ");
    }

    [Fact]
    public async Task The_real_rigbay_exe_writes_only_protocol_lines_on_stdout_in_UTF8()
    {
        using var fake = new FakeRigbay(r => FakeRigbay.Ok(new JsonObject { ["echo"] = r["args"]!.DeepClone() }));
        var (file, prefix) = Exe();
        var psi = new ProcessStartInfo(file, prefix + $"--pipe-suffix {fake.Suffix} mcp")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            StandardInputEncoding = new UTF8Encoding(false),
            CreateNoWindow = true,
        };
        psi.Environment.Remove("RIGBAY_PIPE_SUFFIX");
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        const string vietnamese = "Tiếng Việt ✓";
        var lines = new[]
        {
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-11-25\",\"capabilities\":{},\"clientInfo\":{\"name\":\"t\",\"version\":\"1\"}}}",
            "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}",
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}",
            "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"page_set\",\"arguments\":{\"module\":\"m\",\"row\":\"r\",\"value\":\"" + vietnamese + "\"}}}",
            "not json at all",
            "{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"server/discover\",\"params\":{\"_meta\":{\"io.modelcontextprotocol/protocolVersion\":\"2026-07-28\",\"io.modelcontextprotocol/clientCapabilities\":{}}}}",
        };
        foreach (var line in lines) await p.StandardInput.WriteAsync(line + "\n");
        p.StandardInput.Close();
        Assert.True(p.WaitForExit(30_000), "rigbay mcp did not exit after stdin closed");
        Assert.Equal(0, p.ExitCode);
        var output = await stdout;
        Assert.DoesNotContain("\r", output);
        var messages = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!.AsObject()).ToList();
        Assert.All(messages, m => Assert.Equal("2.0", S(m["jsonrpc"])));
        Assert.Equal(5, messages.Count);   // four responses and the parse error; nothing for the notification
        var call = messages.Single(m => m["id"]?.ToJsonString() == "3");
        Assert.Equal(vietnamese, S(call["result"]!["structuredContent"]!["echo"]!["value"]));
        Assert.Contains("rigbay mcp", await stderr);
        Assert.Equal(vietnamese, S(fake.Last["args"]!["value"]));
    }
}
