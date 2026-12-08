using System.Diagnostics;
using System.Text.Json.Nodes;
using Rigbay.Abstractions;

namespace Rigbay.Core.Agent;

/// <summary>The ops the Core can answer by itself: versions, modules, pages, verbs, metrics, logs, plans, wait and cancel. The app adds the rest.</summary>
internal static class CoreOps
{
    public static void Register(AgentService s)
    {
        s.Register("hello", c => Ok(Hello(c)));
        s.Register("status", c => Ok(Status(c)));
        s.Register("describe", DescribeAsync);
        s.Register("modules.list", c => Ok(new JsonObject { ["modules"] = new JsonArray(c.Host.Modules.Select(m => (JsonNode)ModuleJson(c.Host, m)).ToArray()) }));
        s.Register("page.get", PageGetAsync);
        s.Register("page.set", c => PageWriteAsync(c, new JsonObject { ["do"] = "set", ["row"] = c.Text("row"), ["value"] = c.Value("value")?.DeepClone() }
            .With(o => { if (c.Has("expect")) o["expect"] = c.Value("expect")?.DeepClone(); })));
        s.Register("page.press", c => PageWriteAsync(c, new JsonObject { ["do"] = "press", ["row"] = c.Text("row") }));
        s.Register("page.revert", c => PageWriteAsync(c, new JsonObject { ["do"] = "revert", ["row"] = c.Text("row") }));
        s.Register("page.apply", c => PageWriteAsync(c, null));
        s.Register("verbs.list", c => Ok(VerbsList(c)));
        s.Register("verbs.run", VerbsRunAsync);
        s.Register("metrics.list", c => Ok(MetricsList(c)));
        s.Register("metrics.get", MetricsGetAsync);
        s.Register("metrics.history", c => Ok(MetricsHistory(c)));
        s.Register("logs.get", c => Ok(Logs(c)));
        s.Register("plans.list", c => Ok(PlansList(c)));
        s.Register("plans.revoke", PlansRevokeAsync);
        s.Register("wait", c => c.Service.WaitAsync(c.Text("request"), c.Request.WaitSeconds, c.CancellationToken));
        s.Register("cancel", c => c.Service.CancelAsync(c.Text("request")));
    }

    private static Task<AgentReply> Ok(JsonNode data) => Task.FromResult(AgentReply.Success(data));

    private static T With<T>(this T node, Action<T> edit) { edit(node); return node; }

    // ---------------------------------------------------------------- hello, status, describe

    private static JsonObject Hello(AgentContext c) => new()
    {
        ["protocol"] = AgentWire.Version,
        ["app_version"] = c.Host.Options.HostVersion.ToString(3),
        ["host_api"] = HostApi.Current.ToString(),
        ["abstractions"] = typeof(IModule).Assembly.GetName().Version?.ToString(3),
        ["language"] = c.Host.Languages.CurrentCode,
        ["agents_allowed"] = c.Service.AgentsAllowed?.Invoke() ?? true,
        ["pid"] = Environment.ProcessId,
    };

    private static JsonObject Status(AgentContext c)
    {
        var modules = c.Host.Modules;
        var o = new JsonObject
        {
            ["app_version"] = c.Host.Options.HostVersion.ToString(3),
            ["host_api"] = HostApi.Current.ToString(),
            ["language"] = c.Host.Languages.CurrentCode,
            ["modules"] = new JsonObject
            {
                ["total"] = modules.Count,
                ["running"] = modules.Count(m => m.Lifecycle == ModuleLifecycle.Running),
                ["off"] = modules.Count(m => m.Lifecycle == ModuleLifecycle.Off),
                ["failed"] = modules.Count(m => m.Lifecycle is ModuleLifecycle.Faulted or ModuleLifecycle.Invalid),
                ["unsupported"] = modules.Count(m => m.Lifecycle is ModuleLifecycle.Unsupported or ModuleLifecycle.Incompatible),
            },
            ["pending_request"] = c.Service.PendingJson(),
        };
        if (c.Service.StatusExtras?.Invoke() is { } extras)
            foreach (var (key, value) in extras.ToArray()) { extras.Remove(key); o[key] = value; }
        return o;
    }

    private static async Task<AgentReply> DescribeAsync(AgentContext c)
    {
        var only = c.OptionalText("module");
        if (only is not null && c.Host.Find(only) is null) throw new AgentException(AgentErrors.NotFound, $"There is no module '{only}'.");
        var o = new JsonObject
        {
            ["protocol"] = AgentWire.Version,
            ["ops"] = new JsonArray(AgentCatalog.Ops.Select(op => (JsonNode)OpJson(op)).ToArray()),
            ["errors"] = new JsonArray(AgentErrors.All.Select(e => (JsonNode)new JsonObject { ["code"] = e.Code, ["exit"] = e.Exit, ["meaning"] = e.Meaning }).ToArray()),
            ["row_ids"] = "Path of header keys: primary | <group>/<row> | <group>/<expander>/<child> | <expander>/@header; the n-th sibling with the same key gets [n]; / [ ] % in a key are %2F %5B %5D %25.",
        };
        var watch = Stopwatch.StartNew();
        var modules = c.Host.Modules.Where(m => only is null || m.Id == only).ToList();
        var list = await c.Service.OnUiAsync(() =>
        {
            var arr = new JsonArray();
            foreach (var m in modules)
            {
                var mo = new JsonObject
                {
                    ["id"] = m.Id,
                    ["name"] = m.DisplayName,
                    ["state"] = m.Bay.State.ToString().ToLowerInvariant(),
                    ["running"] = m.Lifecycle == ModuleLifecycle.Running,
                    ["verbs"] = new JsonArray(VerbsOf(c.Host, m).ToArray()),
                    ["rows"] = PageView.RowList(m),
                };
                arr.Add(mo);
            }
            return arr;
        }).ConfigureAwait(false);
        o["modules"] = list;
        o["took_ms"] = watch.ElapsedMilliseconds;
        return AgentReply.Success(o);
    }

    private static JsonObject OpJson(OpInfo op)
    {
        var o = new JsonObject
        {
            ["op"] = op.Name,
            ["cli"] = "rigbay " + op.Cli,
            ["kind"] = op.Kind switch { OpKind.Free => "free", OpKind.Read => "read", OpKind.Write => "write", _ => "read_or_write" },
            ["approval"] = op.Kind switch { OpKind.Write => "always", OpKind.ReadOrWrite => "unless the verb is declared read-only", _ => "never" },
            ["summary"] = op.Summary,
            ["returns"] = op.Returns,
            ["args"] = new JsonArray(op.Args.Select(a =>
            {
                var ao = new JsonObject { ["name"] = a.Name, ["type"] = a.Type, ["required"] = a.Required, ["help"] = a.Help };
                if (a.Positional) ao["positional"] = true;
                if (a.Rest) ao["rest"] = true;
                if (a.Values is { } values) ao["values"] = new JsonArray(values.Select(v => (JsonNode)v).ToArray());
                return (JsonNode)ao;
            }).ToArray()),
        };
        if (op.CliOnly) o["cli_only"] = true;
        return o;
    }

    // ---------------------------------------------------------------- modules

    internal static JsonObject ModuleJson(RigbayHost host, ModuleEntry m)
    {
        var o = new JsonObject
        {
            ["id"] = m.Id,
            ["name"] = m.DisplayName,
            ["description"] = m.DisplayDescription,
            ["version"] = m.Manifest?.Version,
            ["lifecycle"] = m.Lifecycle.ToString().ToLowerInvariant(),
            ["state"] = m.Bay.State.ToString().ToLowerInvariant(),
            ["reason"] = m.Bay.Reason is { } r ? m.ResolveReason(r).ReplaceLineEndings(" ") : null,
            ["enabled_by_user"] = host.IsEnabledByUser(m.Id),
            ["pending"] = m.Pending == PendingChange.None ? null : new JsonObject { ["change"] = m.Pending == PendingChange.RestartRequired ? "restart_required" : "update_available", ["version"] = m.PendingVersion },
            ["has_page"] = (m.Page ?? m.LastPage) is not null,
        };
        if (m.Manifest is { } manifest)
        {
            o["host_api"] = manifest.HostApi.ToString();
            o["group"] = manifest.Group.ToString().ToLowerInvariant();
            o["author"] = manifest.Author;
            o["declares"] = Declares(manifest);
        }
        return o;
    }

    internal static JsonObject Declares(ModuleManifest manifest) => new()
    {
        ["admin"] = manifest.Requires.Admin,
        ["network"] = new JsonArray(manifest.Requires.Network.Select(x => (JsonNode)x).ToArray()),
        ["registry"] = new JsonArray(manifest.Requires.Registry.Select(x => (JsonNode)x).ToArray()),
        ["services"] = new JsonArray(manifest.Requires.Services.Select(x => (JsonNode)x).ToArray()),
        ["reads_outside"] = new JsonArray(manifest.DeclaredProbePaths.Select(x => (JsonNode)x).ToArray()),
    };

    // ---------------------------------------------------------------- page

    private static async Task<AgentReply> PageGetAsync(AgentContext c)
    {
        var entry = c.Module();
        var page = await c.Service.OnUiAsync(() => PageView.Page(entry, c.Service)).ConfigureAwait(false);
        return AgentReply.Success(page);
    }

    private static async Task<AgentReply> PageWriteAsync(AgentContext c, JsonObject? single)
    {
        var entry = c.RunningModule();
        var specs = new List<JsonObject>();
        if (single is not null) specs.Add(single);
        else
        {
            var actions = c.Value("actions") as JsonArray ?? throw new AgentException(AgentErrors.BadArgs, "'actions' must be a list of action objects.");
            if (actions.Count == 0 || actions.Count > PageWrites.MaxActions)
                throw new AgentException(AgentErrors.BadArgs, $"A change set has 1 to {PageWrites.MaxActions} actions, not {actions.Count}.");
            specs.AddRange(actions.Select(a => (JsonObject)a!));
        }
        var prepared = new List<PreparedAction>();
        for (int i = 0; i < specs.Count; i++)
        {
            var spec = specs[i];
            try
            {
                if (spec["do"] is JsonValue d && d.TryGetValue<string>(out var what) && what == "verb")
                    prepared.Add(await PrepareVerbSpecAsync(c, entry, spec).ConfigureAwait(false));
                else
                    prepared.Add(await c.Service.OnUiAsync(() => PageWrites.Prepare(c.Service, entry, spec)).ConfigureAwait(false));
            }
            catch (AgentException ex) when (single is null)
            {
                throw new AgentException(ex.Code, $"Action {i + 1}: {ex.Message}", ex.Payload);
            }
        }
        return await c.ProposeAsync(new AgentProposal
        {
            ModuleId = entry.Id,
            Changes = prepared.Select(p => p.Change).ToArray(),
            Actions = prepared.Select(p => p.Action).ToArray(),
            AuditTargets = string.Join(" ; ", prepared.Select(p => p.AuditTarget)),
            AuditValues = prepared.Where(p => p.AuditValue is not null).Select(p => p.AuditValue!).ToArray(),
            AlwaysListSteps = single is null,
        }).ConfigureAwait(false);
    }

    private static async Task<PreparedAction> PrepareVerbSpecAsync(AgentContext c, ModuleEntry entry, JsonObject spec)
    {
        var verb = spec["verb"] is JsonValue v && v.TryGetValue<string>(out var name) && name.Length > 0 ? name : throw new AgentException(AgentErrors.BadArgs, "A verb action needs \"verb\".");
        var args = spec["args"] switch
        {
            null => Array.Empty<string>(),
            JsonArray a when a.All(x => x is JsonValue xv && xv.TryGetValue<string>(out _)) => a.Select(x => x!.GetValue<string>()).ToArray(),
            _ => throw new AgentException(AgentErrors.BadArgs, "\"args\" of a verb action must be a list of texts."),
        };
        var command = c.Host.Commands.Find(entry.Id, verb) ?? throw new AgentException(AgentErrors.NotFound, $"'{entry.Id}' has no verb '{verb}'.");
        return await PageWrites.PrepareVerbAsync(c.Host, entry, command, args).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- verbs

    private static IEnumerable<JsonNode> VerbsOf(RigbayHost host, ModuleEntry m)
    {
        if (m.Lifecycle != ModuleLifecycle.Running) yield break;
        foreach (var v in host.Commands.VerbsOf(m.Id))
        {
            var info = v.Info;
            yield return new JsonObject
            {
                ["module"] = m.Id,
                ["verb"] = v.Verb,
                ["description"] = PageView.T(m, v.DescriptionKey),
                ["usage"] = info?.UsageKey is { Length: > 0 } uk ? PageView.T(m, uk) : null,
                ["access"] = (info?.Access ?? VerbAccess.Unknown) switch { VerbAccess.ReadOnly => "read_only", VerbAccess.Writes => "writes", _ => "unknown" },
                ["effect"] = info?.Effect is { } fx ? PageView.T(m, fx.DescriptionKey) : null,
                ["effect_kind"] = info?.Effect is { } fk ? PageView.KindWord(fk.Kind) : null,
                ["has_preview"] = info?.Preview is not null,
                ["undo_verb"] = info?.UndoVerb,
                ["approval"] = (info?.Access ?? VerbAccess.Unknown) == VerbAccess.ReadOnly ? "never" : "always",
            };
        }
    }

    private static JsonObject VerbsList(AgentContext c)
    {
        var only = c.OptionalText("module");
        if (only is not null && c.Host.Find(only) is null) throw new AgentException(AgentErrors.NotFound, $"There is no module '{only}'.");
        var verbs = c.Host.Modules.Where(m => only is null || m.Id == only).SelectMany(m => VerbsOf(c.Host, m)).ToArray();
        return new JsonObject { ["verbs"] = new JsonArray(verbs) };
    }

    private static async Task<AgentReply> VerbsRunAsync(AgentContext c)
    {
        var entry = c.RunningModule();
        var verb = c.Text("verb");
        var args = c.TextList("args");
        var command = c.Host.Commands.Find(entry.Id, verb)
            ?? throw new AgentException(AgentErrors.NotFound, $"'{entry.Id}' has no verb '{verb}'. Its verbs: {string.Join(", ", c.Host.Commands.VerbsOf(entry.Id).Select(v => v.Verb))}.");
        if (command.Access == VerbAccess.ReadOnly)
        {
            // declared read-only by its module: runs at once, exactly as `rigbay <module> <verb>` does
            var outcome = await c.Host.ExecuteCommandAsync(new[] { entry.Id, verb }.Concat(args).ToArray(), c.CancellationToken).ConfigureAwait(false);
            var step = PageWrites.VerbStep(outcome);
            return step.Ok ? AgentReply.Success(step.Data) : AgentReply.Error(step.Code!, step.Message!, step.Data);
        }
        var prepared = await PageWrites.PrepareVerbAsync(c.Host, entry, command, args).ConfigureAwait(false);
        return await c.ProposeAsync(new AgentProposal
        {
            ModuleId = entry.Id,
            Changes = new[] { prepared.Change },
            Actions = new[] { prepared.Action },
            AuditTargets = prepared.AuditTarget,
        }).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- metrics

    private static JsonObject MetricsList(AgentContext c)
    {
        var prefix = c.OptionalText("prefix") ?? "";
        var list = c.Host.Metrics.GetAllMetricInfo().Where(i => i.Id.Value.StartsWith(prefix, StringComparison.Ordinal)).Select(i => (JsonNode)new JsonObject
        {
            ["id"] = i.Id.Value,
            ["label"] = i.Label,
            ["description"] = i.Description.Length > 0 ? i.Description : null,
            ["unit"] = PageView.Unit(i.Unit),
            ["owner"] = i.OwnerModuleId,
            ["available"] = i.IsAvailable,
            ["format_hint"] = i.FormatHint,
        }).ToArray();
        return new JsonObject { ["metrics"] = new JsonArray(list) };
    }

    /// <summary>Expands ids and <c>prefix*</c> patterns against the metrics the bus knows. An exact id that is unknown is kept (it reads as not available).</summary>
    private static List<MetricId> ExpandIds(AgentContext c, IReadOnlyList<string> patterns)
    {
        if (patterns.Count == 0) throw new AgentException(AgentErrors.BadArgs, "Give at least one metric id or prefix*.");
        var known = c.Host.Metrics.GetAllMetricInfo().Select(i => i.Id).ToList();
        var ids = new List<MetricId>();
        foreach (var p in patterns)
        {
            if (p.EndsWith('*'))
            {
                var prefix = p[..^1];
                ids.AddRange(known.Where(k => k.Value.StartsWith(prefix, StringComparison.Ordinal) && !ids.Contains(k)));
            }
            else if (MetricId.IsValid(p)) { var id = new MetricId(p); if (!ids.Contains(id)) ids.Add(id); }
            else throw new AgentException(AgentErrors.BadArgs, $"'{p}' is not a metric id.");
        }
        return ids;
    }

    private static async Task<AgentReply> MetricsGetAsync(AgentContext c)
    {
        var ids = ExpandIds(c, c.TextList("ids"));
        if (ids.Count > 256) throw new AgentException(AgentErrors.BadArgs, "At most 256 metrics per request.");
        var fresh = c.Number("fresh", 0, 10) ?? 0;
        if (fresh > 0 && ids.Count > 0)
        {
            // the window's own demand: a normal subscription, so a module that polls only while somebody looks takes a reading now
            var since = DateTimeOffset.UtcNow;
            var waiting = new HashSet<MetricId>(ids);
            var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var subs = new List<IDisposable>();
            try
            {
                foreach (var id in ids)
                    subs.Add(c.Host.Metrics.Subscribe(sample =>
                    {
                        lock (waiting) { waiting.Remove(sample.Id); if (waiting.Count == 0) all.TrySetResult(); }
                    }, id));
                try { await all.Task.WaitAsync(TimeSpan.FromSeconds(fresh), c.CancellationToken).ConfigureAwait(false); }
                catch (TimeoutException) { }
            }
            finally { foreach (var s in subs) s.Dispose(); }
        }
        var now = DateTimeOffset.UtcNow;
        var values = ids.Select(id =>
        {
            var sample = c.Host.Metrics.Latest(id);
            bool available = ReadingFormat.IsAvailable(sample);
            var info = c.Host.Metrics.GetMetricInfo(id);
            return (JsonNode)new JsonObject
            {
                ["id"] = id.Value,
                ["label"] = info?.Label ?? c.Host.ResolveMetricLabel(id),
                ["value"] = available ? sample!.Value : null,
                ["unit"] = PageView.Unit(sample?.Unit ?? info?.Unit ?? MetricUnit.None),
                ["text"] = ReadingFormat.Format(c.Host.Languages, sample, Decimals(info?.FormatHint)),
                ["time"] = sample?.Timestamp.ToString("o"),
                ["age_ms"] = sample is null ? null : (long)Math.Max(0, (now - sample.Timestamp).TotalMilliseconds),
                ["available"] = available,
                ["source"] = sample?.SourceModule,
            };
        }).ToArray();
        return AgentReply.Success(new JsonObject { ["values"] = new JsonArray(values) });
    }

    private static int Decimals(string? hint) => hint is { Length: > 0 } h && h.Contains('.') ? h.Length - h.IndexOf('.') - 1 : 0;

    private static JsonObject MetricsHistory(AgentContext c)
    {
        var ids = ExpandIds(c, c.TextList("ids"));
        if (ids.Count > 16) throw new AgentException(AgentErrors.BadArgs, "At most 16 metrics per history request.");
        var minutes = c.Integer("minutes", 1, 10) ?? 10;
        var history = c.Host.Metrics.History;
        var series = ids.Select(id => (JsonNode)new JsonObject
        {
            ["id"] = id.Value,
            ["unit"] = PageView.Unit(c.Host.Metrics.UnitOf(id)),
            ["points"] = new JsonArray(history.Get(id, TimeSpan.FromMinutes(minutes)).Select(p => (JsonNode)new JsonArray(p.Time.ToString("o"), p.Value)).ToArray()),
        }).ToArray();
        return new JsonObject { ["slot_seconds"] = history.SlotWidth.TotalSeconds, ["series"] = new JsonArray(series) };
    }

    // ---------------------------------------------------------------- logs

    private static JsonObject Logs(AgentContext c)
    {
        var source = c.OptionalText("source");
        var level = c.OptionalText("level") switch { "debug" => LogLevel.Debug, "warn" => LogLevel.Warn, "error" => LogLevel.Error, _ => LogLevel.Info };
        if (c.OptionalText("level") is null) level = LogLevel.Debug;
        var tail = c.Integer("tail", 1, 500) ?? 100;
        DateTimeOffset? since = null;
        if (c.OptionalText("since") is { } s)
            since = DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var t)
                ? t : throw new AgentException(AgentErrors.BadArgs, "'since' must be an ISO 8601 time such as 2026-12-08T10:15:00+07:00.");
        var entries = c.Host.Log.Recent()
            .Where(e => source is null || e.Source == source)
            .Where(e => e.Level >= level)
            .Where(e => since is null || e.Time > since.Value)
            .ToList();
        var page = entries.Skip(Math.Max(0, entries.Count - tail)).ToList();
        return new JsonObject
        {
            ["entries"] = new JsonArray(page.Select(e => (JsonNode)new JsonObject
            {
                ["time"] = e.Time.ToString("o"),
                ["level"] = e.Level.ToString().ToLowerInvariant(),
                ["source"] = e.Source,
                ["message"] = Cut(e.Message, 2000),
                ["exception"] = e.Exception is null ? null : Cut(e.Exception, 4000),
            }).ToArray()),
            ["more_before"] = entries.Count > page.Count,
            ["next_since"] = page.Count > 0 ? page[^1].Time.ToString("o") : since?.ToString("o"),
        };
    }

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max] + $"…({text.Length} chars)";

    // ---------------------------------------------------------------- plans

    private static JsonObject PlansList(AgentContext c)
    {
        var plans = c.Host.Plans;
        bool trusted = plans.Trusted;
        return new JsonObject
        {
            ["trusted"] = trusted,
            ["untrusted_reason"] = trusted ? null : plans.UntrustedReason,
            ["approvals"] = new JsonArray(plans.AllApprovals().Select(a => (JsonNode)new JsonObject
            {
                ["plan"] = a.Owner + "/" + a.PlanId,
                ["owner"] = a.Owner,
                ["id"] = a.PlanId,
                ["state"] = a.Revoked ? "revoked" : "approved",
                ["approved_at"] = a.ApprovedAt.ToString("o"),
                ["lines"] = new JsonArray(a.Lines.Select(l => (JsonNode)l).ToArray()),
            }).ToArray()),
            ["runs"] = new JsonArray(plans.OpenRuns().Select(r => (JsonNode)new JsonObject
            {
                ["run"] = r.RunId,
                ["plan"] = r.Owner + "/" + r.PlanId,
                ["name"] = r.PlanName,
                ["started_at"] = r.StartedAt.ToString("o"),
                ["undo_failed"] = r.UndoFailed,
                ["steps"] = new JsonArray(r.Steps.Where(st => st.Done).Select(st => (JsonNode)string.Join(" ", new[] { st.Step.Module, st.Step.Verb }.Concat(st.Step.Args))).ToArray()),
            }).ToArray()),
        };
    }

    private static Task<AgentReply> PlansRevokeAsync(AgentContext c)
    {
        var text = c.Text("plan");
        var parts = text.Split('/', 2);
        if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0) throw new AgentException(AgentErrors.BadArgs, "'plan' is <owner module>/<plan id>, as plans.list shows it.");
        var record = c.Host.Plans.AllApprovals().FirstOrDefault(a => a.Owner == parts[0] && a.PlanId == parts[1] && !a.Revoked)
            ?? throw new AgentException(AgentErrors.NotFound, $"There is no approved plan '{text}'.");
        var owner = c.Host.Find(record.Owner);
        var change = new AgentChange(c.Host.Languages.F("core.agent.revoke", text))
        {
            Notes = new[] { c.Host.Languages.F("core.agent.revoke-note", owner?.DisplayName ?? record.Owner) }.Concat(record.Lines).ToArray(),
        };
        return c.ProposeAsync(new AgentProposal
        {
            ModuleId = record.Owner,
            Changes = new[] { change },
            AuditTargets = text,
            Actions = new[]
            {
                new AgentAction
                {
                    Label = "revoke " + text,
                    Target = text,
                    OnUi = false,
                    Run = _ => Task.FromResult(c.Host.Plans.RevokeAny(parts[0], parts[1])
                        ? StepResult.Done(new JsonObject { ["plan"] = text, ["revoked"] = true })
                        : StepResult.Fail(AgentErrors.NotFound, $"'{text}' was not approved any more.")),
                },
            },
        });
    }
}
