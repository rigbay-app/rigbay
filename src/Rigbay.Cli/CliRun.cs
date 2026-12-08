using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rigbay.Core.Agent;

namespace Rigbay.Cli;

/// <summary>A command line turned into one request, or a local answer (help, a usage error).</summary>
internal sealed record Parsed(OpInfo? Op, JsonObject Args, bool Json, bool Help, int? Wait, string? Suffix, string? Error, IReadOnlyList<string> HelpWords);

/// <summary>
/// <c>rigbay [--json] [--wait s] [--pipe-suffix x] [--args-file f | --args -] &lt;words&gt; [values] [--name value]</c> (AG-DESIGN section 9). The words
/// pick an op of <see cref="AgentCatalog"/>; bare values fill its positional arguments in order; <c>--name value</c> fills any argument;
/// <c>--args-file</c> or <c>--args -</c> (stdin) gives the whole <c>args</c> object as JSON and wins over the rest.
/// </summary>
internal static class CliRun
{
    public static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    public static readonly JsonSerializerOptions Compact = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, TextReader input, Func<string, string?> env, CancellationToken cancellationToken = default)
    {
        var p = Parse(args, input, env);
        if (p.Error is not null)
        {
            if (p.Json) output.WriteLine(LocalError(AgentErrors.BadArgs, p.Error));
            else error.WriteLine($"error {AgentErrors.BadArgs}: {p.Error}\nrigbay help lists the commands.");
            return AgentErrors.ExitUsage;
        }
        if (p.Op is null || p.Help)
        {
            output.Write(p.Op is null ? Help.All() : Help.Of(p.Op));
            return AgentErrors.ExitOk;
        }
        var pipe = PipeClient.NameFor(p.Suffix);
        if (p.Op.Name == "app.start") return await Launcher.StartAsync(pipe, p.Suffix, p.Args["app_args"]?.GetValue<string>(), p.Json, output, error, cancellationToken);

        var request = new JsonObject { ["v"] = AgentWire.Version, ["id"] = "rigbay-cli", ["op"] = p.Op.Name, ["args"] = p.Args };
        if (p.Wait is { } w) request["wait"] = w;
        var seconds = (p.Wait ?? AgentWire.DefaultWaitSeconds) + 30;
        var reply = await PipeClient.ExchangeAsync(pipe, request.ToJsonString(), TimeSpan.FromSeconds(seconds), cancellationToken)
            ?? LocalError(AgentErrors.NotRunning, $"Rigbay is not running (nobody answers on the pipe {pipe}). rigbay app start starts it.");
        return Output.Write(p.Op, reply, p.Json, output, error);
    }

    /// <summary>An error reply built here, in the same shape as Rigbay's (for <c>not_running</c> and usage errors).</summary>
    public static string LocalError(string code, string message) =>
        new JsonObject { ["v"] = AgentWire.Version, ["ok"] = false, ["error"] = new JsonObject { ["code"] = code, ["message"] = message }, ["data"] = null }.ToJsonString(Compact);

    public static Parsed Parse(string[] args, TextReader input, Func<string, string?> env)
    {
        var words = new List<string>();
        var named = new List<(string Name, string Value)>();
        bool json = false, help = false, argsStdin = false;
        int? wait = null;
        string? suffix = env(AgentWire.SuffixVariable), argsFile = null, problem = null;
        Parsed Fail(string message) => new(null, new JsonObject(), json, false, null, null, message, Array.Empty<string>());

        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a == "--") { words.AddRange(args.Skip(i + 1)); break; }
            if (a is "-h" or "/?") { help = true; continue; }
            if (!a.StartsWith("--", StringComparison.Ordinal) || a.Length == 2) { words.Add(a); continue; }
            var name = a[2..];
            string? inline = null;
            if (name.IndexOf('=') is var eq and > 0) { inline = name[(eq + 1)..]; name = name[..eq]; }
            string Next()
            {
                if (inline is not null) return inline;
                if (i + 1 < args.Length) return args[++i];
                problem ??= $"--{name} needs a value.";
                return "";
            }
            switch (name)
            {
                case "json": json = true; break;
                case "help": help = true; break;
                case "wait":
                {
                    var text = Next();
                    if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var s) || s < 0 || s > AgentWire.MaxWaitSeconds)
                        problem ??= $"--wait takes seconds from 0 to {AgentWire.MaxWaitSeconds}.";
                    else wait = (int)Math.Ceiling(s);
                    break;
                }
                case "pipe-suffix": suffix = Next(); break;
                case "args-file": argsFile = Next(); break;
                case "args":
                    if (Next() == "-") argsStdin = true;
                    else problem ??= "--args takes - (the args object as JSON on stdin); use --args-file for a file.";
                    break;
                default: named.Add((name.Replace('-', '_'), Next())); break;
            }
        }
        if (problem is not null) return Fail(problem);
        if (suffix is { Length: 0 }) suffix = null;
        if (suffix is not null && !AgentWire.IsValidSuffix(suffix)) return Fail("--pipe-suffix (or RIGBAY_PIPE_SUFFIX): 1 to 32 letters, digits, _ or -.");
        if (words.Count > 0 && words[0] == "help") { help = true; words.RemoveAt(0); }
        if (words.Count == 0) return new Parsed(null, new JsonObject(), json, true, wait, suffix, null, words);

        var op = AgentCatalog.FindByWords(words, out int used);
        if (op is null) return help ? new Parsed(null, new JsonObject(), json, true, wait, suffix, null, words) : Fail($"'{string.Join(' ', words.Take(2))}' is not a command.");
        if (help) return new Parsed(op, new JsonObject(), json, true, wait, suffix, null, words);

        JsonObject result;
        if (argsFile is not null || argsStdin)
        {
            string text;
            try { text = argsStdin ? input.ReadToEnd() : File.ReadAllText(argsFile!); }
            catch (Exception ex) { return Fail("could not read the args: " + ex.Message); }
            try { result = JsonNode.Parse(text) as JsonObject ?? throw new JsonException("not an object"); }
            catch (JsonException ex) { return Fail("the args must be one JSON object: " + ex.Message); }
            return new Parsed(op, result, json, false, wait, suffix, null, words);
        }

        result = new JsonObject();
        var values = words.Skip(used).ToList();
        int next = 0;
        foreach (var arg in op.Args.Where(x => x.Positional))
        {
            if (next >= values.Count) break;
            if (arg.Rest) { result[arg.Name] = new JsonArray(values.Skip(next).Select(v => (JsonNode)v).ToArray()); next = values.Count; break; }
            if (!TryConvert(arg, values[next++], out var node, out var why)) return Fail(why);
            result[arg.Name] = node;
        }
        if (next < values.Count) return Fail($"too many values for '{op.Cli}': {string.Join(' ', values.Skip(next))}. rigbay {op.Cli} --help shows its arguments.");
        foreach (var (name, value) in named)
        {
            var arg = op.Args.FirstOrDefault(x => x.Name == name);
            if (arg is null) return Fail($"'{op.Cli}' has no option --{name.Replace('_', '-')}. rigbay {op.Cli} --help shows its arguments.");
            if (arg.Type == "string[]")
            {
                var list = result[arg.Name] as JsonArray ?? new JsonArray();
                list.Add((JsonNode)value);
                result[arg.Name] = list;
                continue;
            }
            if (!TryConvert(arg, value, out var node, out var why)) return Fail(why);
            result[arg.Name] = node;
        }
        return new Parsed(op, result, json, false, wait, suffix, null, words);
    }

    /// <summary>A word as the JSON the argument's type asks for. A <c>value</c> stays a text unless it is <c>null</c> or JSON in braces or brackets.</summary>
    public static bool TryConvert(OpArg arg, string raw, out JsonNode? node, out string error)
    {
        node = null;
        error = "";
        switch (arg.Type)
        {
            case "integer":
                if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)) { node = l; return true; }
                error = $"{arg.Name} must be a whole number, not '{raw}'.";
                return false;
            case "number":
                if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) { node = d; return true; }
                error = $"{arg.Name} must be a number, not '{raw}'.";
                return false;
            case "boolean":
                if (raw.ToLowerInvariant() is "true" or "on" or "yes") { node = true; return true; }
                if (raw.ToLowerInvariant() is "false" or "off" or "no") { node = false; return true; }
                error = $"{arg.Name} must be true or false, not '{raw}'.";
                return false;
            case "value":
                if (raw == "null") return true;
                if (raw.StartsWith('{') || raw.StartsWith('['))
                {
                    try { node = JsonNode.Parse(raw); return true; }
                    catch (JsonException ex) { error = $"{arg.Name}: not valid JSON ({ex.Message})."; return false; }
                }
                node = raw;
                return true;
            case "object":
            case "object[]":
                try { node = JsonNode.Parse(raw); return true; }
                catch (JsonException ex) { error = $"{arg.Name} must be JSON ({ex.Message})."; return false; }
            case "string[]":
                node = new JsonArray((JsonNode)raw);
                return true;
            default:
                if (arg.Values is { } allowed && !allowed.Contains(raw)) { error = $"{arg.Name} must be one of: {string.Join(", ", allowed)}."; return false; }
                node = raw;
                return true;
        }
    }
}
