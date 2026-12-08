using System.Text.Json;
using System.Text.Json.Nodes;
using Rigbay.Abstractions;
using Rigbay.App.Services;
using Rigbay.Core;
using Rigbay.Core.Agent;
using Rigbay.Core.Install;

namespace Rigbay.App.Agent;

/// <summary>
/// The ops only the app can answer (AG-DESIGN section 3): the module manager (by registry id only, change A), the settings the Settings page shows,
/// and the window. Each write runs the same code as the window's control for it, after the owner approved it in the agent dialog.
/// </summary>
static class AppOps
{
    public static void Register(AgentService s)
    {
        s.Register("modules.catalog", c => Task.FromResult(AgentReply.Success(Catalog())));
        s.Register("modules.check", async c =>
        {
            await InstallServices.CheckNowAsync();
            return AgentReply.Success(Catalog());
        });
        s.Register("modules.install", c => ModuleOp(c, OperationKind.Install));
        s.Register("modules.update", c => ModuleOp(c, OperationKind.Update));
        s.Register("modules.remove", c => ModuleOp(c, OperationKind.Remove));
        s.Register("modules.rollback", c => ModuleOp(c, OperationKind.Rollback));
        s.Register("modules.undo", c => ModuleOp(c, OperationKind.Undo));
        s.Register("modules.enable", c => Toggle(c, true));
        s.Register("modules.disable", c => Toggle(c, false));
        s.Register("settings.get", async c => AgentReply.Success(await c.Service.OnUiAsync(SettingsJson)));
        s.Register("settings.set", SettingsSet);
        s.Register("app.show", c =>
        {
            Ui.Post(null, () => Host.Window.ShowFromTray(), "agent: show");
            return Task.FromResult(AgentReply.Success(new JsonObject { ["shown"] = true }));
        });
        s.Register("app.restart", c => AppExit(c, restart: true));
        s.Register("app.quit", c => AppExit(c, restart: false));
    }

    static string Iso(DateTimeOffset? t) => t?.ToString("o") ?? "";

    // ---------------------------------------------------------------- modules

    static JsonObject Declares(RegistryDeclares d) => new()
    {
        ["admin"] = d.Admin,
        ["network"] = new JsonArray(d.Network.Select(x => (JsonNode)x).ToArray()),
        ["registry"] = new JsonArray(d.Registry.Select(x => (JsonNode)x).ToArray()),
        ["services"] = new JsonArray(d.Services.Select(x => (JsonNode)x).ToArray()),
        ["outside_files"] = new JsonArray(d.OutsideFiles.Select(x => (JsonNode)x).ToArray()),
        ["summary"] = ModulesPage.DeclaresSummary(d),
    };

    static JsonObject? Pending(PendingOp? p) => p is null ? null : new JsonObject { ["op"] = p.Op, ["version"] = p.Version, ["from_version"] = p.FromVersion };

    internal static JsonObject Catalog()
    {
        var m = InstallServices.Manager;
        var snap = m.Snapshot;
        var failures = new JsonObject();
        var available = new JsonArray();
        foreach (var row in m.AvailableRows())
        {
            available.Add(new JsonObject
            {
                ["id"] = row.Module.Id,
                ["name"] = row.Module.Name,
                ["description"] = row.Module.Description,
                ["repository"] = row.Module.Repo,
                ["state"] = row.State.ToString().ToLowerInvariant(),
                ["version"] = row.Version?.Version,
                ["installed_version"] = row.InstalledVersion,
                ["size"] = row.Version?.Size,
                ["sha256"] = row.Version?.Sha256,
                ["released"] = row.Version?.Released.ToString("yyyy-MM-dd"),
                ["declares"] = row.Version is { } v ? Declares(v.Declares) : null,
                ["pending"] = Pending(row.Pending),
            });
            if (m.FailureOf(row.Module.Id) is { } f) failures[f.Id] = $"{f.Kind.ToString().ToLowerInvariant()}: {f.Code} {f.Detail}";
        }
        var installed = new JsonArray();
        foreach (var e in Host.Core.Modules)
        {
            var row = m.InstalledRowOf(new InstalledModule(e.Id, e.Manifest?.Version, e.Lifecycle));
            installed.Add(new JsonObject
            {
                ["id"] = e.Id,
                ["version"] = e.Manifest?.Version,
                ["update"] = row.Update?.Version,
                ["previous_version"] = row.PreviousVersion,
                ["pending"] = Pending(row.Pending),
            });
            if (m.FailureOf(e.Id) is { } f && !failures.ContainsKey(f.Id)) failures[f.Id] = $"{f.Kind.ToString().ToLowerInvariant()}: {f.Code} {f.Detail}";
        }
        return new JsonObject
        {
            ["registry"] = new JsonObject
            {
                ["status"] = snap.Status.ToString().ToLowerInvariant(),
                ["fetched_at"] = snap.FetchedAt?.ToString("o"),
                ["problem"] = snap.Problem?.ToString(),
                ["checking"] = m.IsChecking,
                ["url"] = InstallServices.RegistryUrl.ToString(),
            },
            ["available"] = available,
            ["installed"] = installed,
            ["operation"] = m.Operation is { } op ? new JsonObject { ["id"] = op.Id, ["kind"] = op.Kind.ToString().ToLowerInvariant(), ["phase"] = op.Phase.ToString().ToLowerInvariant(), ["done"] = op.Done, ["total"] = op.Total } : null,
            ["restart_required"] = m.RestartRequired,
            ["failures"] = failures,
        };
    }

    /// <summary>Install, update, remove, rollback, undo: one module by its registry id, the same manager call as the Modules page button.</summary>
    static Task<AgentReply> ModuleOp(AgentContext c, OperationKind kind)
    {
        var id = c.Text("id");
        var m = InstallServices.Manager;
        if (m.Operation is { } running) throw new AgentException(AgentErrors.Busy, $"The module manager is busy ({running.Kind.ToString().ToLowerInvariant()} of {running.Id}); try again when it has finished.");
        var entry = Host.Core.Find(id);
        var notes = new List<string>();
        string title, verb = kind.ToString().ToLowerInvariant();
        switch (kind)
        {
            case OperationKind.Install:
            {
                if (m.Snapshot.Document is null) throw new AgentException(AgentErrors.Unavailable, "There is no module list yet; run modules.check first.");
                var row = m.AvailableRows().FirstOrDefault(r => r.Module.Id == id) ?? throw new AgentException(AgentErrors.NotFound, $"The registry has no module '{id}'. Only modules from the configured registry can be installed, by id.");
                if (row.State != AvailableState.Installable || row.Version is null) throw new AgentException(AgentErrors.Failed, $"'{id}' cannot be installed now: it is {row.State.ToString().ToLowerInvariant()}.");
                title = Host.F("agent.module-install", row.Module.Name, row.Version.Version);
                AddRelease(notes, row.Module, row.Version);
                break;
            }
            case OperationKind.Update:
            {
                if (entry is null) throw new AgentException(AgentErrors.NotFound, $"There is no installed module '{id}'.");
                var update = m.UpdateFor(new InstalledModule(entry.Id, entry.Manifest?.Version, entry.Lifecycle))
                    ?? throw new AgentException(AgentErrors.Failed, $"The registry has no newer version of '{id}' for this Rigbay (run modules.check for a fresh list).");
                var module = m.Snapshot.Document!.Find(id)!;
                title = Host.F("agent.module-update", entry.DisplayName, entry.Manifest?.Version ?? "?", update.Version);
                AddRelease(notes, module, update);
                if (entry.Manifest is { } manifest && !RegistryDeclares.Of(manifest).Covers(update.Declares)) notes.Insert(0, Host.T("modules.update-more-body"));
                break;
            }
            case OperationKind.Remove:
                if (entry is null) throw new AgentException(AgentErrors.NotFound, $"There is no installed module '{id}'.");
                title = Host.F("modules.remove-title", entry.DisplayName);
                notes.Add(Host.T("modules.remove-body"));
                break;
            case OperationKind.Rollback:
            {
                if (entry is null) throw new AgentException(AgentErrors.NotFound, $"There is no installed module '{id}'.");
                var previous = m.InstalledRowOf(new InstalledModule(entry.Id, entry.Manifest?.Version, entry.Lifecycle)).PreviousVersion
                    ?? throw new AgentException(AgentErrors.Failed, $"'{id}' has no previous version to go back to.");
                title = Host.F("agent.module-rollback", entry.DisplayName, previous);
                break;
            }
            default:
                if (!m.PendingOps.Any(p => p.Id == id)) throw new AgentException(AgentErrors.Failed, $"Nothing is queued for '{id}'.");
                title = Host.F("agent.module-undo", entry?.DisplayName ?? m.RegistryNameOf(id) ?? id);
                break;
        }
        if (kind is OperationKind.Install or OperationKind.Update or OperationKind.Remove or OperationKind.Rollback) notes.Add(Host.T("agent.module-restart-note"));
        return c.ProposeAsync(new AgentProposal
        {
            ModuleId = id,
            Changes = new[] { new AgentChange(title) { Command = $"rigbay modules {verb} {id}", Notes = notes } },
            AuditTargets = id,
            Actions = new[]
            {
                new AgentAction
                {
                    Label = verb + " " + id,
                    Target = id,
                    Run = async _ =>
                    {
                        bool ok = kind switch
                        {
                            OperationKind.Install => await m.InstallAsync(id),
                            OperationKind.Update => await m.UpdateAsync(id),
                            OperationKind.Remove => await m.RemoveAsync(id),
                            OperationKind.Rollback => await m.RollbackAsync(id),
                            _ => await m.UndoAsync(id),
                        };
                        var data = new JsonObject { ["id"] = id, ["restart_required"] = m.RestartRequired };
                        if (ok) return StepResult.Done(data, m.RestartRequired ? "Queued; Rigbay applies it at the next start (app.restart)." : null);
                        var failure = m.FailureOf(id);
                        return StepResult.Fail(AgentErrors.Failed, failure is null ? $"The {verb} of '{id}' did not succeed." : $"The {verb} of '{id}' failed: {failure.Code} {failure.Detail}", data);
                    },
                },
            },
        });
    }

    static void AddRelease(List<string> notes, RegistryModule module, RegistryVersion version)
    {
        notes.Add(Host.F("agent.module-repo", module.Repo));
        notes.Add(Host.F("agent.module-release", version.Version, ModulesPage.FormatSize(version.Size), version.Released.ToString("yyyy-MM-dd")));
        notes.Add("SHA-256 " + version.Sha256);
        notes.Add(Host.F("agent.module-declares", ModulesPage.DeclaresSummary(version.Declares)));
    }

    /// <summary>modules.enable / .disable: <c>ModulePage.ToggleAsync</c>; approving the agent dialog counts as having seen the declarations, as the turn-on dialog does.</summary>
    static Task<AgentReply> Toggle(AgentContext c, bool on)
    {
        var entry = c.Module("id");
        if (on && entry.Lifecycle == ModuleLifecycle.Running) return Task.FromResult(AgentReply.Success(new JsonObject { ["id"] = entry.Id, ["running"] = true, ["changed"] = false }));
        if (!on && !Host.Core.IsEnabledByUser(entry.Id) && entry.Lifecycle != ModuleLifecycle.Running)
            return Task.FromResult(AgentReply.Success(new JsonObject { ["id"] = entry.Id, ["running"] = false, ["changed"] = false }));
        var notes = new List<string>();
        bool showDeclarations = on && !AppState.IsAcknowledged(entry) && ModulePage.HasDeclarations(entry);
        if (showDeclarations) notes.Add(Host.F("agent.module-declares", ModulesPage.DeclaresSummary(RegistryDeclares.Of(entry.Manifest!))));
        if (!on) notes.Add(Host.T("agent.module-off-note"));
        return c.ProposeAsync(new AgentProposal
        {
            ModuleId = entry.Id,
            Changes = new[] { new AgentChange(Host.F(on ? "agent.module-on" : "agent.module-off", entry.DisplayName)) { Notes = notes } },
            AuditTargets = entry.Id,
            Actions = new[]
            {
                new AgentAction
                {
                    Label = (on ? "enable " : "disable ") + entry.Id,
                    Target = entry.Id,
                    Run = async _ =>
                    {
                        if (showDeclarations) AppState.Acknowledge(entry);
                        bool running = await ModulePage.ToggleAsync(entry, on);
                        var data = new JsonObject { ["id"] = entry.Id, ["running"] = running, ["lifecycle"] = entry.Lifecycle.ToString().ToLowerInvariant() };
                        return running == on ? StepResult.Done(data) : StepResult.Fail(AgentErrors.Failed, on ? $"'{entry.Id}' did not start: {entry.Lifecycle.ToString().ToLowerInvariant()}" + (entry.Bay.Reason is { } r ? " (" + entry.ResolveReason(r) + ")" : "") : $"'{entry.Id}' is still running.", data);
                    },
                },
            },
        });
    }

    // ---------------------------------------------------------------- settings

    static readonly int[] DelayChoices = { 30, 60, 120, 300, 600 };
    static readonly string[] Themes = { "system", "light", "dark" };
    static readonly string[] Levels = { "debug", "info", "warn", "error" };

    static async Task<JsonObject> SettingsJson()
    {
        var s = AppState.Settings;
        bool startTask = await Task.Run(StartupTask.Exists);
        var hotkeys = new JsonArray();
        foreach (var h in Host.Core.Hotkeys.Entries)
        {
            var mod = Host.Core.Find(h.ModuleId);
            hotkeys.Add(new JsonObject
            {
                ["key"] = "hotkey:" + h.Key,
                ["module"] = h.ModuleId,
                ["name"] = mod?.Localisation.T(h.NameKey) ?? h.NameKey,
                ["gesture"] = h.Gesture.Value?.ToString(),
                ["default"] = h.Default?.ToString(),
                ["conflict"] = h.HasConflict.Value ? SettingsPage.OthersOf(h) : null,
                ["refused"] = Host.Hotkeys?.IsRefused(h) == true,
            });
        }
        return new JsonObject
        {
            ["language"] = Host.Core.Languages.CurrentCode,
            ["languages"] = new JsonArray(Host.Core.Languages.Languages.Select(l => (JsonNode)new JsonObject { ["code"] = l.Code, ["name"] = l.Name }).ToArray()),
            ["theme"] = s.Theme,
            ["start_with_windows"] = startTask,
            ["check_daily"] = s.CheckDaily,
            ["last_module_check"] = s.LastModuleCheck?.ToString("o"),
            ["release_memory_in_tray"] = s.ReleaseMemoryInTray,
            ["release_memory_delay_seconds"] = s.ReleaseMemoryDelaySeconds,
            ["log_level"] = Host.Core.Log.Minimum.ToString().ToLowerInvariant(),
            ["tray_tip"] = JsonSerializer.SerializeToNode(s.TrayTip, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower }),
            ["hotkeys"] = hotkeys,
            ["allow_agents"] = s.AllowAgents,
            ["app_version"] = AppPaths.Version.ToString(),
            ["host_api"] = HostApi.Current.ToString(),
        };
    }

    static async Task<AgentReply> SettingsSet(AgentContext c)
    {
        var key = c.Text("key");
        var value = c.Value("value");
        string? text = value is JsonValue v && v.TryGetValue<string>(out var str) ? str : null;
        bool? flag = value is JsonValue b && b.TryGetValue<bool>(out var bb) ? bb : text is "on" or "true" ? true : text is "off" or "false" ? false : null;
        string header;
        string from, to;
        Func<Task<StepResult>> run;
        AgentException Bad(string message) => new(AgentErrors.BadArgs, message);

        switch (key)
        {
            case "allow_agents":
                throw Bad("allow_agents is the owner's switch in the Settings page; it cannot be changed through this layer.");
            case "language":
            {
                var lang = Host.Core.Languages.Languages.FirstOrDefault(l => l.Code == text) ?? throw Bad($"language must be one of: {string.Join(", ", Host.Core.Languages.Languages.Select(l => l.Code))}.");
                header = Host.T("settings.language");
                from = Host.Core.Languages.Languages.FirstOrDefault(l => l.Code == Host.Core.Languages.CurrentCode)?.Name ?? Host.Core.Languages.CurrentCode;
                to = lang.Name;
                run = () => { Host.Core.SetLanguage(lang.Code); return Task.FromResult(StepResult.Done(new JsonObject { ["language"] = lang.Code })); };
                break;
            }
            case "theme":
            {
                if (text is null || !Themes.Contains(text)) throw Bad("theme must be system, light or dark.");
                header = Host.T("settings.theme");
                from = Host.T("theme." + AppState.Settings.Theme);
                to = Host.T("theme." + text);
                run = () => { AppState.Settings.Theme = text; AppState.Save(); Host.Window.ApplyTheme(text); return Task.FromResult(StepResult.Done(new JsonObject { ["theme"] = text })); };
                break;
            }
            case "start_with_windows":
            {
                bool on = flag ?? throw Bad("start_with_windows must be true or false.");
                header = Host.T("settings.start");
                bool exists = await Task.Run(StartupTask.Exists);
                from = Host.T(exists ? "agent.on" : "agent.off");
                to = Host.T(on ? "agent.on" : "agent.off");
                run = async () =>
                {
                    var (ok, msg) = await Task.Run(() => on ? StartupTask.Create() : StartupTask.Delete());
                    return ok ? StepResult.Done(new JsonObject { ["start_with_windows"] = on }) : StepResult.Fail(AgentErrors.Failed, "The Start with Windows task could not be changed: " + msg);
                };
                break;
            }
            case "check_daily":
            {
                bool on = flag ?? throw Bad("check_daily must be true or false.");
                header = Host.T("settings.module-check");
                from = Host.T(AppState.Settings.CheckDaily ? "agent.on" : "agent.off");
                to = Host.T(on ? "agent.on" : "agent.off");
                run = () =>
                {
                    AppState.Settings.CheckDaily = on;
                    AppState.Save();
                    if (on && InstallServices.DailyCheckDue(DateTimeOffset.UtcNow)) _ = InstallServices.CheckNowAsync();
                    return Task.FromResult(StepResult.Done(new JsonObject { ["check_daily"] = on }));
                };
                break;
            }
            case "release_memory_in_tray":
            {
                bool on = flag ?? throw Bad("release_memory_in_tray must be true or false.");
                header = Host.T("settings.release-memory");
                from = Host.T(AppState.Settings.ReleaseMemoryInTray ? "agent.on" : "agent.off");
                to = Host.T(on ? "agent.on" : "agent.off");
                run = () => { AppState.Settings.ReleaseMemoryInTray = on; AppState.Save(); Host.Window.ApplyTrimSettings(); return Task.FromResult(StepResult.Done(new JsonObject { ["release_memory_in_tray"] = on })); };
                break;
            }
            case "release_memory_delay_seconds":
            {
                double d = value is JsonValue n && n.TryGetValue<double>(out var dn) ? dn
                    : double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var dt) ? dt : double.NaN;
                int seconds = !double.IsNaN(d) && d == Math.Floor(d) && DelayChoices.Contains((int)d) ? (int)d
                    : throw Bad($"release_memory_delay_seconds must be one of: {string.Join(", ", DelayChoices)}.");
                header = Host.T("settings.release-memory-after");
                from = AppState.Settings.ReleaseMemoryDelaySeconds + " s";
                to = seconds + " s";
                run = () => { AppState.Settings.ReleaseMemoryDelaySeconds = seconds; AppState.Save(); Host.Window.ApplyTrimSettings(); return Task.FromResult(StepResult.Done(new JsonObject { ["release_memory_delay_seconds"] = seconds })); };
                break;
            }
            case "log_level":
            {
                if (text is null || !Levels.Contains(text)) throw Bad("log_level must be debug, info, warn or error.");
                var level = Enum.Parse<LogLevel>(text, ignoreCase: true);
                header = Host.T("settings.log-level");
                from = Host.T("level." + Host.Core.Log.Minimum.ToString().ToLowerInvariant());
                to = Host.T("level." + text);
                run = () => { Host.Core.Log.Minimum = level; AppState.Settings.LogLevel = text; AppState.Save(); return Task.FromResult(StepResult.Done(new JsonObject { ["log_level"] = text })); };
                break;
            }
            case "tray_tip":
            {
                if (value is not JsonObject o) throw Bad("tray_tip must be an object like settings.get shows (mode, show_title, items).");
                TrayTipSettings? parsed;
                try { parsed = o.Deserialize<TrayTipSettings>(new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower }); }
                catch (JsonException ex) { throw Bad("tray_tip: " + ex.Message); }
                var clean = TrayTipSettings.Clean(parsed);
                header = Host.T("settings.tray-tip");
                from = Describe(AppState.Settings.TrayTip);
                to = Describe(clean);
                run = () => { AppState.Settings.TrayTip = clean; AppState.Save(); Host.Tray?.UpdateTip(); return Task.FromResult(StepResult.Done(new JsonObject { ["tray_tip"] = JsonSerializer.SerializeToNode(clean, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower }) })); };
                break;
            }
            default:
            {
                if (!key.StartsWith("hotkey:", StringComparison.Ordinal)) throw Bad($"There is no setting '{key}'. settings.get lists them.");
                var entry = Host.Core.Hotkeys.Entries.FirstOrDefault(h => "hotkey:" + h.Key == key) ?? throw new AgentException(AgentErrors.NotFound, $"There is no hotkey '{key[7..]}'. settings.get lists them.");
                HotkeyGesture? gesture = null;
                if (value is not null && text is not ("" or "none"))
                {
                    if (text is null || !HotkeyGesture.TryParse(text, out gesture)) throw Bad($"'{AgentContext.Show(value)}' is not a shortcut like Ctrl+Alt+F5 (null or \"none\" removes it).");
                }
                var mod = Host.Core.Find(entry.ModuleId);
                header = (mod?.Localisation.T(entry.NameKey) ?? entry.NameKey) + (mod is null ? "" : " · " + mod.DisplayName);
                from = entry.Gesture.Value?.ToString() ?? Host.T("row.shortcut-none");
                to = gesture?.ToString() ?? Host.T("row.shortcut-none");
                run = () =>
                {
                    // the same binding the Settings card and the module's shortcut row set, inside the module's boundary
                    void Set() => entry.Gesture.Value = gesture;
                    if (mod != null) mod.Invoke("hotkey change", Set); else Set();
                    return Task.FromResult(StepResult.Done(new JsonObject { ["key"] = key, ["gesture"] = entry.Gesture.Value?.ToString(), ["conflict"] = entry.HasConflict.Value }));
                };
                break;
            }
        }
        return await c.ProposeAsync(new AgentProposal
        {
            ModuleId = "settings",
            Changes = new[] { new AgentChange(Host.F("agent.setting", header)) { From = from, To = to } },
            AuditTargets = key,
            AuditValues = new[] { to },
            Actions = new[]
            {
                new AgentAction
                {
                    Label = "set " + key,
                    Target = key,
                    Run = async _ =>
                    {
                        var result = await run();
                        if (Equals(Host.Window.CurrentTarget, "settings")) Host.Window.RefreshPageKeepingView();   // the Settings page shows the new value
                        return result;
                    },
                },
            },
        });
    }

    static string Describe(TrayTipSettings t) => t.IsCustom ? Host.F("agent.tray-tip-custom", t.Items.Count) : Host.T("settings.tray-tip-auto");

    // ---------------------------------------------------------------- app

    static Task<AgentReply> AppExit(AgentContext c, bool restart) => c.ProposeAsync(new AgentProposal
    {
        ModuleId = "app",
        Changes = new[] { new AgentChange(Host.T(restart ? "agent.app-restart" : "agent.app-quit")) { Notes = new[] { Host.T(restart ? "agent.app-restart-note" : "agent.app-quit-note") } } },
        AuditTargets = restart ? "restart" : "quit",
        Actions = new[]
        {
            new AgentAction
            {
                Label = restart ? "restart" : "quit",
                OnUi = false,
                Run = ct =>
                {
                    // the reply goes out first; then the app restarts (as "Restart now") or quits (as the tray's Quit)
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(500);
                        Ui.Post(null, async () => { if (restart) await Host.Window.RestartAsync(); else await Host.Window.QuitAsync(); }, "agent: " + (restart ? "restart" : "quit"));
                    });
                    return Task.FromResult(StepResult.Done(new JsonObject { [restart ? "restarting" : "quitting"] = true }));
                },
            },
        },
    });
}
