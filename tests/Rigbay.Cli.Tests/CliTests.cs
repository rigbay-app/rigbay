using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using Rigbay.Cli;
using Rigbay.Core.Agent;
using Xunit;

namespace Rigbay.Cli.Tests;

/// <summary>A fake Rigbay on a test pipe: records each request line and answers with what the test says.</summary>
sealed class FakeRigbay : IDisposable
{
    readonly CancellationTokenSource _cts = new();

    public FakeRigbay(Func<JsonObject, string> answer) : this(r => Task.FromResult(answer(r))) { }

    /// <summary>Each connection is served on its own task (one request line, one answer), so a slow answer does not hold up the next client.</summary>
    public FakeRigbay(Func<JsonObject, Task<string>> answer)
    {
        Suffix = "clitest" + Guid.NewGuid().ToString("N")[..10];
        Pipe = AgentWire.PipeName(WindowsIdentity.GetCurrent().User!.Value, Suffix);
        _ = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                var server = new NamedPipeServerStream(Pipe, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                try { await server.WaitForConnectionAsync(_cts.Token); }
                catch (Exception) { server.Dispose(); continue; }
                _ = Task.Run(async () =>
                {
                    try
                    {
                        using var reader = new StreamReader(server, new UTF8Encoding(false), false, 4096, leaveOpen: true);
                        var line = await reader.ReadLineAsync();
                        if (line is null) return;
                        var request = JsonNode.Parse(line)!.AsObject();
                        lock (Requests) Requests.Add(request);
                        var bytes = new UTF8Encoding(false).GetBytes(await answer(request) + "\n");
                        await server.WriteAsync(bytes);
                        await server.FlushAsync();
                        server.WaitForPipeDrain();
                    }
                    catch (OperationCanceledException) { }
                    catch (IOException) { }
                    catch (ObjectDisposedException) { }
                    finally { server.Dispose(); }
                });
            }
        });
    }

    public string Suffix { get; }
    public string Pipe { get; }
    public List<JsonObject> Requests { get; } = new();
    public JsonObject Last { get { lock (Requests) return Requests[^1]; } }
    public JsonObject[] All { get { lock (Requests) return Requests.ToArray(); } }

    public static string Ok(JsonNode? data) => new JsonObject { ["v"] = 2, ["ok"] = true, ["data"] = data }.ToJsonString();
    public static string Error(string code, string message, JsonNode? data = null) =>
        new JsonObject { ["v"] = 2, ["ok"] = false, ["error"] = new JsonObject { ["code"] = code, ["message"] = message }, ["data"] = data }.ToJsonString();

    public void Dispose() => _cts.Cancel();
}

public sealed class CliTests
{
    static async Task<(int Exit, string Out, string Err)> Run(string[] args, string? stdin = null, Dictionary<string, string>? env = null)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        int exit = await CliRun.RunAsync(args, output, error, new StringReader(stdin ?? ""), name => env is not null && env.TryGetValue(name, out var v) ? v : null);
        return (exit, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task Words_become_the_op_and_values_fill_the_positional_arguments()
    {
        using var fake = new FakeRigbay(_ => FakeRigbay.Ok(new JsonObject { ["row"] = "r" }));
        var (exit, _, _) = await Run(new[] { "--pipe-suffix", fake.Suffix, "page", "set", "agent-test", "group.basic/row.limit", "55", "--expect", "40" });
        Assert.Equal(0, exit);
        var r = fake.Last;
        Assert.Equal(2, r["v"]!.GetValue<int>());
        Assert.Equal("page.set", r["op"]!.GetValue<string>());
        var args = r["args"]!.AsObject();
        Assert.Equal("agent-test", args["module"]!.GetValue<string>());
        Assert.Equal("group.basic/row.limit", args["row"]!.GetValue<string>());
        Assert.Equal("55", args["value"]!.GetValue<string>());   // a text: the row's own editor reads it as the row's type
        Assert.Equal("40", args["expect"]!.GetValue<string>());
        Assert.Null(r["wait"]);
    }

    [Fact]
    public async Task Rest_lists_types_and_wait_are_sent_as_the_catalog_says()
    {
        using var fake = new FakeRigbay(_ => FakeRigbay.Ok(new JsonObject()));
        await Run(new[] { "--pipe-suffix", fake.Suffix, "metrics", "get", "cpu.*", "gpu.usage", "--fresh", "2" });
        Assert.Equal(new[] { "cpu.*", "gpu.usage" }, fake.Last["args"]!["ids"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal(2.0, fake.Last["args"]!["fresh"]!.GetValue<double>());
        await Run(new[] { "--pipe-suffix", fake.Suffix, "logs", "get", "--tail", "5", "--level", "warn" });
        Assert.Equal(5, fake.Last["args"]!["tail"]!.GetValue<long>());
        await Run(new[] { "--pipe-suffix", fake.Suffix, "--wait", "12", "verbs", "run", "watch", "pause", "30" });
        Assert.Equal(12, fake.Last["wait"]!.GetValue<int>());
        Assert.Equal("pause", fake.Last["args"]!["verb"]!.GetValue<string>());
        Assert.Equal(new[] { "30" }, fake.Last["args"]!["args"]!.AsArray().Select(x => x!.GetValue<string>()));
        await Run(new[] { "--pipe-suffix", fake.Suffix, "settings", "set", "tray_tip", "{\"mode\":\"automatic\"}" });
        Assert.Equal("automatic", fake.Last["args"]!["value"]!["mode"]!.GetValue<string>());
        await Run(new[] { "--pipe-suffix", fake.Suffix, "page", "set", "m", "r", "null" });
        Assert.True(fake.Last["args"]!.AsObject().ContainsKey("value"));
        Assert.Null(fake.Last["args"]!["value"]);
    }

    [Fact]
    public async Task Args_file_and_stdin_give_the_whole_args_object()
    {
        using var fake = new FakeRigbay(_ => FakeRigbay.Ok(null));
        var file = Path.Combine(Path.GetTempPath(), "rigbay-cli-test-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(file, "{\"module\":\"agent-test\",\"actions\":[{\"do\":\"press\",\"row\":\"group.basic/row.clear\"}]}");
        try
        {
            var (exit, output, _) = await Run(new[] { "--pipe-suffix", fake.Suffix, "page", "apply", "--args-file", file });
            Assert.Equal(0, exit);
            Assert.Equal("ok", output.Trim());
            Assert.Equal("press", fake.Last["args"]!["actions"]![0]!["do"]!.GetValue<string>());
        }
        finally { File.Delete(file); }
        await Run(new[] { "--pipe-suffix", fake.Suffix, "page", "set", "--args", "-" }, stdin: "{\"module\":\"m\",\"row\":\"r\",\"value\":true}");
        Assert.True(fake.Last["args"]!["value"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Json_prints_the_reply_exactly_and_exit_codes_follow_the_error_code()
    {
        var replies = new Queue<string>(new[]
        {
            FakeRigbay.Ok(new JsonObject { ["protocol"] = 2 }),
            FakeRigbay.Error(AgentErrors.Pending, "The owner has not answered yet.", new JsonObject { ["request"] = "r-0123456789abcdef" }),
            FakeRigbay.Error(AgentErrors.Denied, "The owner said no."),
            FakeRigbay.Error(AgentErrors.BadArgs, "'row' is needed."),
        });
        using var fake = new FakeRigbay(_ => { lock (replies) return replies.Dequeue(); });
        var hello = await Run(new[] { "--pipe-suffix", fake.Suffix, "--json", "hello" });
        Assert.Equal(0, hello.Exit);
        Assert.Equal(FakeRigbay.Ok(new JsonObject { ["protocol"] = 2 }), hello.Out.Trim());
        var pending = await Run(new[] { "--pipe-suffix", fake.Suffix, "page", "press", "m", "r", "--wait", "0" });
        Assert.Equal(4, pending.Exit);
        Assert.Contains("rigbay wait r-0123456789abcdef", pending.Err);
        Assert.Equal(1, (await Run(new[] { "--pipe-suffix", fake.Suffix, "page", "press", "m", "r" })).Exit);
        var bad = await Run(new[] { "--pipe-suffix", fake.Suffix, "page", "press", "m" });
        Assert.Equal(2, bad.Exit);
        Assert.Contains("error bad_args: 'row' is needed.", bad.Err);
    }

    [Fact]
    public async Task Nobody_listening_is_not_running_exit_3_also_in_json()
    {
        var suffix = "clitestnone" + Guid.NewGuid().ToString("N")[..8];
        var (exit, output, _) = await Run(new[] { "--json", "--pipe-suffix", suffix, "status" });
        Assert.Equal(3, exit);
        var reply = JsonNode.Parse(output)!;
        Assert.False(reply["ok"]!.GetValue<bool>());
        Assert.Equal(AgentErrors.NotRunning, reply["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_suffix_comes_from_the_environment_too_and_is_checked()
    {
        using var fake = new FakeRigbay(_ => FakeRigbay.Ok(new JsonObject()));
        var env = new Dictionary<string, string> { [AgentWire.SuffixVariable] = fake.Suffix };
        Assert.Equal(0, (await Run(new[] { "status" }, env: env)).Exit);
        Assert.Equal("status", fake.Last["op"]!.GetValue<string>());
        Assert.Equal(2, (await Run(new[] { "--pipe-suffix", "bad.suffix", "status" })).Exit);
    }

    [Fact]
    public async Task Help_and_usage_errors_are_answered_without_Rigbay()
    {
        var all = await Run(new[] { "help" });
        Assert.Equal(0, all.Exit);
        foreach (var op in AgentCatalog.Ops) Assert.Contains(op.Cli, all.Out);
        var one = await Run(new[] { "page", "set", "--help" });
        Assert.Equal(0, one.Exit);
        Assert.Contains("rigbay page set <module> <row> <value>", one.Out);
        Assert.Contains("you approve it in the Rigbay window, every time", one.Out);
        Assert.Equal(0, (await Run(Array.Empty<string>())).Exit);
        Assert.Equal(2, (await Run(new[] { "frobnicate" })).Exit);
        Assert.Equal(2, (await Run(new[] { "--pipe-suffix", "clitestx", "logs", "get", "--tail", "many" })).Exit);
        Assert.Equal(2, (await Run(new[] { "--pipe-suffix", "clitestx", "page", "get", "a", "b" })).Exit);
        Assert.Equal(2, (await Run(new[] { "--pipe-suffix", "clitestx", "status", "--nope", "1" })).Exit);
        var json = await Run(new[] { "--json", "frobnicate" });
        Assert.Equal(AgentErrors.BadArgs, JsonNode.Parse(json.Out)!["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task Human_output_prints_a_verbs_own_output_and_tables_for_lists()
    {
        using var fake = new FakeRigbay(r => r["op"]!.GetValue<string>() switch
        {
            "verbs.run" => FakeRigbay.Ok(new JsonObject { ["exit_code"] = 0, ["output"] = "mode=normal\n" }),
            _ => FakeRigbay.Ok(new JsonObject { ["modules"] = new JsonArray(new JsonObject { ["id"] = "agent-test", ["lifecycle"] = "running", ["version"] = "1.0.0", ["name"] = "Agent test module" }) }),
        });
        Assert.Equal("mode=normal", (await Run(new[] { "--pipe-suffix", fake.Suffix, "verbs", "run", "agent-test", "get" })).Out.Trim());
        var table = (await Run(new[] { "--pipe-suffix", fake.Suffix, "modules", "list" })).Out;
        Assert.Contains("ID", table);
        Assert.Contains("agent-test  running  1.0.0", table);
    }
}
