using System.Text.Json;
using System.Text.Json.Nodes;

namespace Rigbay.Core.Agent;

/// <summary>What an op handler gets: the request, the caller, typed access to the arguments, and the write path.</summary>
public sealed class AgentContext
{
    internal AgentContext(AgentService service, AgentRequest request, AgentCaller caller, OpInfo op, CancellationToken cancellationToken)
    {
        Service = service;
        Request = request;
        Caller = caller;
        Op = op;
        CancellationToken = cancellationToken;
    }

    public AgentService Service { get; }
    public RigbayHost Host => Service.Host;
    public AgentRequest Request { get; }
    public AgentCaller Caller { get; }
    public OpInfo Op { get; }
    public CancellationToken CancellationToken { get; }
    public JsonObject Args => Request.Args;

    /// <summary>Asks the owner, runs the approved actions, returns the reply (or <c>pending</c>). Every write op ends here.</summary>
    public Task<AgentReply> ProposeAsync(AgentProposal proposal) => Service.ProposeAsync(this, proposal);

    public bool Has(string name) => Args.ContainsKey(name);

    /// <summary>A text argument; <c>bad_args</c> when it is required and missing or empty.</summary>
    public string Text(string name)
    {
        var s = OptionalText(name);
        if (string.IsNullOrWhiteSpace(s)) throw new AgentException(AgentErrors.BadArgs, $"'{name}' is needed.");
        return s;
    }

    public string? OptionalText(string name) => Args[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public int? Integer(string name, int min, int max)
    {
        if (Args[name] is not JsonValue v || !v.TryGetValue<double>(out var d)) return null;
        if (d < min || d > max || d != Math.Floor(d)) throw new AgentException(AgentErrors.BadArgs, $"'{name}' must be a whole number from {min} to {max}.");
        return (int)d;
    }

    public double? Number(string name, double min, double max)
    {
        if (Args[name] is not JsonValue v || !v.TryGetValue<double>(out var d)) return null;
        if (double.IsNaN(d) || d < min || d > max) throw new AgentException(AgentErrors.BadArgs, $"'{name}' must be a number from {min} to {max}.");
        return d;
    }

    /// <summary>A <c>string[]</c> argument (a single text counts as a list of one); empty when missing.</summary>
    public IReadOnlyList<string> TextList(string name) => Args[name] switch
    {
        JsonArray a => a.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : x?.ToJsonString() ?? "").ToArray(),
        JsonValue v when v.TryGetValue<string>(out var one) => new[] { one },
        _ => Array.Empty<string>(),
    };

    /// <summary>Any JSON value (null when missing or JSON null).</summary>
    public JsonNode? Value(string name) => Args[name];

    /// <summary>The module by id; <c>not_found</c> when there is none.</summary>
    public ModuleEntry Module(string name = "module")
    {
        var id = Text(name);
        return Host.Find(id) ?? throw new AgentException(AgentErrors.NotFound, $"There is no module '{id}'. modules.list shows the installed ones.");
    }

    /// <summary>The module by id, running; <c>module_not_running</c> otherwise.</summary>
    public ModuleEntry RunningModule(string name = "module")
    {
        var entry = Module(name);
        if (entry.Lifecycle != ModuleLifecycle.Running)
            throw new AgentException(AgentErrors.ModuleNotRunning, $"The module '{entry.Id}' is {entry.Lifecycle.ToString().ToLowerInvariant()}" + (entry.Lifecycle == ModuleLifecycle.Off ? "; modules.enable turns it on." : "."));
        return entry;
    }

    /// <summary>A JSON value as a person reads it: a text without quotes, anything else as JSON.</summary>
    public static string Show(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : node?.ToJsonString() ?? "null";
}
