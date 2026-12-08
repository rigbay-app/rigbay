using System.Text.Json.Nodes;
using Rigbay.Abstractions;
using Rigbay.Core.Agent;

namespace Rigbay.Core.Tests.Agent;

/// <summary>The owner's dialog in the window, played by the test: yes, no, or hold the question open until the test answers.</summary>
public sealed class FakeAgentPrompt : IAgentPrompt
{
    public enum Mode { Yes, No, Hold }

    private TaskCompletionSource<bool>? _held;

    public Mode Answer { get; set; } = Mode.Yes;
    public List<AgentApproval> Asked { get; } = new();
    public int Count { get { lock (Asked) return Asked.Count; } }

    public Task<bool> AskAsync(AgentApproval approval, CancellationToken cancellationToken)
    {
        lock (Asked) Asked.Add(approval);
        switch (Answer)
        {
            case Mode.Yes: return Task.FromResult(true);
            case Mode.No: return Task.FromResult(false);
            default:
                var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                cancellationToken.Register(() => held.TrySetCanceled());
                _held = held;
                return held.Task;
        }
    }

    public void Release(bool answer) => _held?.TrySetResult(answer);
}

/// <summary>
/// A host with the agent test module running, the agent service on it, and the window's normal approval prompt played by <see cref="Inner"/>
/// (it says no unless a test changes it, so a question the agent scope did not answer is visible as a refused one).
/// </summary>
public sealed class AgentKit : IDisposable
{
    public const string ModuleId = "agent-test";

    public AgentKit(bool start = true)
    {
        Env = new TestEnv();
        Env.AddModule(ModuleId);
        Host = Env.NewHost();
        Host.Discover();
        if (start) foreach (var m in Host.Modules) m.Enable();
        Service = new AgentService(Host, Prompt, new AgentServiceOptions { Time = Time });
        Host.ApprovalPrompt = Service.WrapPrompt(Inner);
    }

    public TestEnv Env { get; }
    public RigbayHost Host { get; }
    public AgentService Service { get; }
    public FakeAgentPrompt Prompt { get; } = new();
    public FakeApproval Inner { get; } = new() { Answer = false };
    public ManualTime Time { get; } = new();
    public AgentCaller Caller { get; } = new(4242, "agent-test-client.exe", @"C:\tools\agent-test-client.exe", false);
    public List<string> Replies { get; } = new();

    public ModuleEntry Module => Host.Find(ModuleId)!;

    public T Row<T>(string id) where T : Row => (T)PageIndex.Of(Module.Page!).Find(id)!.Row;

    public async Task<JsonObject> Call(string op, JsonObject? args = null, int? wait = null, string? id = null)
    {
        var request = new JsonObject { ["v"] = 2, ["op"] = op };
        if (id is not null) request["id"] = id;
        if (args is not null) request["args"] = args;
        if (wait is not null) request["wait"] = wait;
        return await Raw(request.ToJsonString());
    }

    public async Task<JsonObject> Raw(string line)
    {
        var reply = await Service.HandleLineAsync(line, Caller, CancellationToken.None);
        lock (Replies) Replies.Add(reply);
        return JsonNode.Parse(reply)!.AsObject();
    }

    public static string? Code(JsonObject reply) => reply["error"]?["code"]?.GetValue<string>();
    public static bool Ok(JsonObject reply) => reply["ok"]!.GetValue<bool>();

    public string[] AuditLines() => Host.Log.Recent().Where(e => e.Source == "agent").Select(e => e.Message).ToArray();

    public void Dispose()
    {
        Service.Dispose();
        Host.Dispose();
        Env.Dispose();
    }
}
