using System.Text.Json;
using System.Text.Json.Nodes;
using Rigbay.Core.Agent;

namespace Rigbay.Cli.Mcp;

/// <summary>
/// The MCP tools of <c>rigbay mcp</c> (AG2): one tool per op of <see cref="AgentCatalog"/>, the same list <c>describe</c> returns in <c>ops</c>.
/// The list is static: module verbs and page rows are arguments, found with the <c>describe</c> and <c>page_get</c> tools, so it never changes
/// while the server runs and there is no <c>list_changed</c>.
/// </summary>
internal static class McpTools
{
    /// <summary>How long a change waits for the owner before the tool answers "pending", unless the call gives <c>wait</c>. Below the 60 s
    /// request timeout many MCP clients use, so the client does not give up first.</summary>
    public const int DefaultWaitSeconds = 50;

    /// <summary>The name of the MCP-only argument that sets the wait of one call.</summary>
    public const string WaitArgument = "wait";

    /// <summary>Ops whose effect is decided by the module (a button, a verb, a change set): no destructive hint either way, so the
    /// MCP default ("may be destructive") applies.</summary>
    static readonly HashSet<string> ModuleDecides = new(StringComparer.Ordinal) { "page.press", "page.apply", "verbs.run" };

    static readonly HashSet<string> Destructive = new(StringComparer.Ordinal) { "modules.remove", "plans.revoke", "app.quit" };

    static readonly HashSet<string> Idempotent = new(StringComparer.Ordinal)
    {
        "page.set", "settings.set", "modules.enable", "modules.disable", "modules.remove", "plans.revoke", "app.show", "app.start", "cancel",
    };

    /// <summary>Free ops that still do something (bring the window forward, start Rigbay, close a question): not read-only.</summary>
    static readonly HashSet<string> FreeButActs = new(StringComparer.Ordinal) { "app.show", "app.start", "cancel" };

    /// <summary>Ops that reach outside this PC: the registry list and the module downloads.</summary>
    static readonly HashSet<string> OpenWorld = new(StringComparer.Ordinal) { "modules.check", "modules.install", "modules.update" };

    /// <summary>The tool name of an op: dots become underscores (<c>page.set</c> is <c>page_set</c>), so every client accepts it.</summary>
    public static string ToolName(OpInfo op) => op.Name.Replace('.', '_');

    /// <summary>The op behind a tool name, or null.</summary>
    public static OpInfo? Find(string? toolName) => toolName is null ? null : AgentCatalog.Ops.FirstOrDefault(o => ToolName(o) == toolName);

    /// <summary>True for an op that can wait for the owner: a change, a verb that may be one, and <c>wait</c> itself.</summary>
    public static bool TakesWait(OpInfo op) => op.Kind is OpKind.Write or OpKind.ReadOrWrite || op.Name == "wait";

    /// <summary>True when the op never changes anything (the MCP <c>readOnlyHint</c>).</summary>
    public static bool IsReadOnly(OpInfo op) => op.Kind == OpKind.Read || (op.Kind == OpKind.Free && !FreeButActs.Contains(op.Name));

    /// <summary>Every tool, in the catalog's order (deterministic, as the specification asks).</summary>
    public static JsonArray List() => new(AgentCatalog.Ops.Select(op => (JsonNode)Tool(op)).ToArray());

    public static JsonObject Tool(OpInfo op) => new()
    {
        ["name"] = ToolName(op),
        ["title"] = "Rigbay: " + op.Cli,
        ["description"] = Description(op),
        ["inputSchema"] = InputSchema(op),
        ["annotations"] = Annotations(op),
    };

    static string Description(OpInfo op)
    {
        var text = op.Summary.TrimEnd();
        if (!text.EndsWith('.')) text += ".";
        if (op.Returns.Length > 0) text += " Returns: " + op.Returns + ".";
        var wait = $"If the owner has not answered within `wait` seconds (default {DefaultWaitSeconds}) the result says pending and gives a request id: " +
                   "call the `wait` tool with it (or `cancel` to withdraw it). A no is the error denied; the identical request is then refused for 60 s.";
        text += op.Kind switch
        {
            OpKind.Write => " This is a change: it waits for the owner to press Approve in the Rigbay window, every time (nothing is remembered). " + wait,
            OpKind.ReadOrWrite => " A verb its module declares read-only (verbs_list: access read_only) runs at once. Any other verb is a change: it waits for the owner to press Approve in the Rigbay window. " + wait,
            OpKind.Read => " Reads only; never asks the owner.",
            _ => " Never asks the owner.",
        };
        text += op.Name switch
        {
            "describe" => " Call it first: module ids, verbs and page row ids for the other tools come from here.",
            "app.start" => " Use it when another tool answered not_running. Windows may ask the owner for administrator permission.",
            "wait" => $" Use it after a result with status pending. It blocks up to `wait` seconds (default {DefaultWaitSeconds}); call it again while the answer is still pending.",
            "cancel" => " Use it when the change is no longer wanted while the owner has not answered.",
            _ => "",
        };
        return text;
    }

    /// <summary>The JSON Schema of the tool's arguments: the op's arguments, plus <c>wait</c> for an op that can wait for the owner.</summary>
    public static JsonObject InputSchema(OpInfo op)
    {
        var properties = new JsonObject();
        foreach (var a in op.Args) properties[a.Name] = ArgSchema(a);
        if (TakesWait(op))
            properties[WaitArgument] = new JsonObject
            {
                ["type"] = "integer",
                ["minimum"] = 0,
                ["maximum"] = AgentWire.MaxWaitSeconds,
                ["description"] = $"Seconds to wait for the owner's answer before the result says pending (default {DefaultWaitSeconds}). Keep it below your client's tool timeout.",
            };
        var schema = new JsonObject { ["type"] = "object", ["properties"] = properties };
        var required = op.Args.Where(a => a.Required).Select(a => (JsonNode)a.Name).ToArray();
        if (required.Length > 0) schema["required"] = new JsonArray(required);
        schema["additionalProperties"] = false;
        return schema;
    }

    static JsonObject ArgSchema(OpArg a)
    {
        JsonObject s = a.Type switch
        {
            "integer" => new JsonObject { ["type"] = "integer" },
            "number" => new JsonObject { ["type"] = "number" },
            "boolean" => new JsonObject { ["type"] = "boolean" },
            "value" => new JsonObject { ["type"] = new JsonArray("string", "number", "boolean", "object", "array", "null") },
            "object" => new JsonObject { ["type"] = "object" },
            "object[]" => new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "object" } },
            "string[]" => new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
            _ => new JsonObject { ["type"] = "string" },
        };
        if (a.Values is { } values) s["enum"] = new JsonArray(values.Select(v => (JsonNode)v).ToArray());
        s["description"] = a.Help;
        return s;
    }

    static JsonObject Annotations(OpInfo op)
    {
        var o = new JsonObject { ["title"] = "Rigbay: " + op.Cli, ["readOnlyHint"] = IsReadOnly(op) };
        if (!IsReadOnly(op))
        {
            if (!ModuleDecides.Contains(op.Name)) o["destructiveHint"] = Destructive.Contains(op.Name);
            o["idempotentHint"] = Idempotent.Contains(op.Name);
        }
        o["openWorldHint"] = OpenWorld.Contains(op.Name);
        return o;
    }

    // ------------------------------------------------------------------------------------------------------------------ results

    static readonly JsonSerializerOptions Compact = CliRun.Compact;

    /// <summary>
    /// A <c>tools/call</c> result from Rigbay's reply line: <c>data</c> as JSON text plus <c>structuredContent</c>; <c>pending</c> as a normal
    /// result that names the <c>wait</c> tool; any other error as <c>isError: true</c> with the code and message.
    /// </summary>
    public static JsonObject Result(string reply, bool structured)
    {
        JsonObject? o;
        try { o = JsonNode.Parse(reply) as JsonObject; }
        catch (JsonException) { o = null; }
        if (o is null) return Failure(AgentErrors.Internal, "Rigbay's reply was not JSON.", null, structured);

        bool ok = o["ok"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        var data = o["data"]?.DeepClone();
        if (ok) return Success(data, structured);

        var code = o["error"]?["code"] is JsonValue c && c.TryGetValue<string>(out var cs) ? cs : AgentErrors.Internal;
        var message = o["error"]?["message"] is JsonValue m && m.TryGetValue<string>(out var ms) ? ms : "";
        if (code == AgentErrors.Pending && data?["request"] is JsonValue r && r.TryGetValue<string>(out var request)) return Pending(request, message, data, structured);
        return Failure(code, message, data, structured);
    }

    static JsonObject Success(JsonNode? data, bool structured)
    {
        var result = new JsonObject { ["content"] = Text(data is null ? "{}" : data.ToJsonString(Compact)) };
        if (structured) result["structuredContent"] = data is JsonObject ? data : new JsonObject { ["data"] = data };
        result["isError"] = false;
        return result;
    }

    static JsonObject Pending(string request, string message, JsonNode data, bool structured)
    {
        var s = new JsonObject
        {
            ["status"] = "pending",
            ["request"] = request,
            ["message"] = message,
            ["next"] = new JsonObject { ["tool"] = "wait", ["arguments"] = new JsonObject { ["request"] = request } },
        };
        if (data is JsonObject d)
            foreach (var key in new[] { "op", "asked_at", "state" })
                if (d[key] is { } value) s[key] = value.DeepClone();
        var text = $"PENDING: the owner has not answered yet in the Rigbay window ({message}) Call the `wait` tool with {{\"request\":\"{request}\"}} " +
                   "to get the outcome, or `cancel` with the same request id to withdraw it. Do not send the change again.";
        var result = new JsonObject { ["content"] = Text(text + "\n" + s.ToJsonString(Compact)) };
        if (structured) result["structuredContent"] = s;
        result["isError"] = false;
        return result;
    }

    /// <summary>An error result the model can act on.</summary>
    public static JsonObject Failure(string code, string message, JsonNode? data, bool structured)
    {
        var s = new JsonObject { ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };
        if (Hint(code) is { } hint) s["hint"] = hint;
        if (data is not null) s["data"] = data;
        var result = new JsonObject { ["content"] = Text($"error {code}: {message}\n{s.ToJsonString(Compact)}") };
        if (structured) result["structuredContent"] = s;
        result["isError"] = true;
        return result;
    }

    static string? Hint(string code) => code switch
    {
        AgentErrors.NotRunning => "Rigbay is not running. Call the app_start tool to start it, then try again.",
        AgentErrors.Denied => "The owner said no. Do not send the identical request again; ask the user what they want instead.",
        AgentErrors.Busy => "Another request is waiting for the owner or running. The status tool shows it; try again when it has ended.",
        AgentErrors.Disabled => "The owner switched off \"Allow agents\" in Rigbay's Settings. Only the owner can switch it on, in the window.",
        AgentErrors.Conflict => "The value changed. Read it again (page_get) and decide again.",
        AgentErrors.NotFound or AgentErrors.BadArgs => "Check the ids and values with describe or page_get.",
        AgentErrors.ModuleNotRunning => "The module is off or failed. modules_list shows its state; modules_enable turns it on (the owner approves).",
        _ => null,
    };

    static JsonArray Text(string text) => new(new JsonObject { ["type"] = "text", ["text"] = text });
}
