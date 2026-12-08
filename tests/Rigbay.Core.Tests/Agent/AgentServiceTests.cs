using System.Text.Json.Nodes;
using Rigbay.Abstractions;
using Rigbay.Core.Agent;
using Xunit;

namespace Rigbay.Core.Tests.Agent
{
    using static AgentKit;

    /// <summary>Row ids of the agent test module's page (AG-DESIGN section 4).</summary>
    internal static class Ids
    {
        public const string Mode = "primary";
        public const string Echo = "group.basic/row.echo";
        public const string Limit = "group.basic/row.limit";
        public const string Label = "group.basic/row.label";
        public const string Key = "group.basic/row.key";
        public const string Status = "group.basic/row.status";
        public const string TwinA = "group.basic/row.dup";
        public const string TwinB = "group.basic/row.dup[2]";
        public const string Locked = "group.basic/row.locked";
        public const string Boost = "group.basic/row.boost";
        public const string Clear = "group.basic/row.clear";
        public const string Info = "group.basic/row.info";
        public const string Secret = "group.basic/row.secret";
        public const string Profile = "group.profiles/row.profile";
        public const string ProfileOn = "group.profiles/row.profile/@header";
        public const string Fan = "group.profiles/row.profile/row.fan";
        public const string Fragile = "group.profiles/row.fragile";
    }

    public sealed class AgentServiceTests
    {
        private const string SecretText = "S3CRET-agent-test-PASSWORD";   // AgentTestModule.Secret

        private static readonly string[] AppOps =
        {
            "modules.catalog", "modules.check", "modules.install", "modules.update", "modules.remove", "modules.rollback", "modules.undo",
            "modules.enable", "modules.disable", "settings.get", "settings.set", "app.show", "app.restart", "app.quit",
        };

        private static JsonObject Set(string row, JsonNode? value) => new() { ["module"] = ModuleId, ["row"] = row, ["value"] = value };

        // ---------------------------------------------------------------- protocol

        [Fact]
        public void Catalog_and_handlers_cover_each_other()
        {
            using var kit = new AgentKit(start: false);
            var core = kit.Service.RegisteredOps.ToHashSet();
            var catalog = AgentCatalog.Ops.Where(o => !o.CliOnly).Select(o => o.Name).ToHashSet();
            Assert.Empty(core.Intersect(AppOps));                       // the app registers these, the Core does not
            Assert.Equal(catalog.OrderBy(x => x), core.Union(AppOps).OrderBy(x => x));
            Assert.Contains(AgentCatalog.Ops, o => o.CliOnly && o.Name == "app.start");
        }

        [Fact]
        public async Task Bad_requests_get_their_codes_and_the_id_back()
        {
            using var kit = new AgentKit(start: false);
            Assert.Equal(AgentErrors.BadRequest, Code(await kit.Raw("not json")));
            Assert.Equal(AgentErrors.BadRequest, Code(await kit.Raw("[\"show\"]")));
            Assert.Equal(AgentErrors.BadRequest, Code(await kit.Raw("{\"v\":1,\"op\":\"hello\"}")));
            Assert.Equal(AgentErrors.BadRequest, Code(await kit.Raw("{\"v\":2,\"op\":\"hello\",\"args\":[]}")));
            Assert.Equal(AgentErrors.BadRequest, Code(await kit.Raw("{\"v\":2,\"op\":\"hello\",\"wait\":-1}")));
            Assert.Equal(AgentErrors.BadRequest, Code(await kit.Raw("{\"v\":2,\"op\":\"hello\",\"x\":\"" + new string('a', AgentWire.MaxRequestBytes) + "\"}")));
            var unknown = await kit.Call("nope", id: "abc");
            Assert.Equal(AgentErrors.UnknownOp, Code(unknown));
            Assert.Equal("abc", unknown["id"]!.GetValue<string>());
            Assert.Equal(AgentErrors.BadArgs, Code(await kit.Call("status", new JsonObject { ["x"] = 1 })));
            Assert.Equal(AgentErrors.BadArgs, Code(await kit.Call("page.get")));
            Assert.Equal(AgentErrors.BadArgs, Code(await kit.Call("logs.get", new JsonObject { ["level"] = "loud" })));
            Assert.Equal(AgentErrors.BadArgs, Code(await kit.Call("logs.get", new JsonObject { ["tail"] = "ten" })));
            Assert.Equal(AgentErrors.NotFound, Code(await kit.Call("page.get", new JsonObject { ["module"] = "zzz" })));
            Assert.Equal(AgentErrors.UnknownOp, Code(await kit.Call("app.start")));     // rigbay.exe only
            Assert.Equal(AgentErrors.Unavailable, Code(await kit.Call("settings.get")));  // the app registers it; not in a bare host
            Assert.Equal(AgentErrors.ModuleNotRunning, Code(await kit.Call("page.set", Set(Ids.Echo, true))));
        }

        [Fact]
        public async Task The_kill_switch_leaves_hello_only_and_audits_refused_writes()
        {
            using var kit = new AgentKit();
            bool allowed = false;
            kit.Service.AgentsAllowed = () => allowed;
            var hello = await kit.Call("hello");
            Assert.True(Ok(hello));
            Assert.False(hello["data"]!["agents_allowed"]!.GetValue<bool>());
            Assert.Equal(AgentErrors.Disabled, Code(await kit.Call("status")));
            Assert.Equal(AgentErrors.Disabled, Code(await kit.Call("page.get", new JsonObject { ["module"] = ModuleId })));
            Assert.Equal(AgentErrors.Disabled, Code(await kit.Call("page.set", Set(Ids.Echo, true))));
            Assert.Equal(0, kit.Prompt.Count);
            Assert.Contains(kit.AuditLines(), l => l.StartsWith("agent page.set module=agent-test", StringComparison.Ordinal) && l.EndsWith("-> disabled", StringComparison.Ordinal));
            allowed = true;
            Assert.True(Ok(await kit.Call("status")));
        }

        // ---------------------------------------------------------------- reads

        [Fact]
        public async Task Hello_and_status_answer()
        {
            using var kit = new AgentKit();
            var hello = await kit.Call("hello");
            Assert.Equal(2, hello["data"]!["protocol"]!.GetValue<int>());
            Assert.Equal(Environment.ProcessId, hello["data"]!["pid"]!.GetValue<int>());
            var status = await kit.Call("status");
            Assert.Equal(1, status["data"]!["modules"]!["running"]!.GetValue<int>());
            Assert.Null(status["data"]!["pending_request"]);
            kit.Service.StatusExtras = () => new JsonObject { ["restart_needed"] = true };
            Assert.True((await kit.Call("status"))["data"]!["restart_needed"]!.GetValue<bool>());
        }

        [Fact]
        public async Task Row_ids_follow_the_rule_and_stay_the_same_over_reads_and_a_refresh()
        {
            using var kit = new AgentKit();
            static List<string> IdsOf(JsonObject page)
            {
                var ids = new List<string>();
                if (page["data"]!["primary"] is JsonObject p) ids.Add(p["id"]!.GetValue<string>());
                foreach (var g in page["data"]!["groups"]!.AsArray())
                    Walk(g!["rows"]!.AsArray());
                return ids;
                void Walk(JsonArray rows)
                {
                    foreach (var r in rows)
                    {
                        ids.Add(r!["id"]!.GetValue<string>());
                        if (r["header_row"] is JsonObject h) ids.Add(h["id"]!.GetValue<string>());
                        if (r["children"] is JsonArray c) Walk(c);
                    }
                }
            }
            var args = new JsonObject { ["module"] = ModuleId };
            var first = IdsOf(await kit.Call("page.get", args));
            var second = IdsOf(await kit.Call("page.get", (JsonObject)args.DeepClone()));
            Assert.Equal(first, second);
            foreach (var expected in new[] { Ids.Mode, Ids.TwinA, Ids.TwinB, Ids.ProfileOn, Ids.Fan, Ids.Secret, Ids.Info })
                Assert.Contains(expected, first);
            Assert.Equal(first.Count, first.Distinct().Count());

            var before = kit.Module.Page;
            kit.Module.RequestPageRefresh();
            for (int i = 0; i < 100 && ReferenceEquals(before, kit.Module.Page); i++) await Task.Delay(20);
            Assert.NotSame(before, kit.Module.Page);
            Assert.Equal(first, IdsOf(await kit.Call("page.get", (JsonObject)args.DeepClone())));
        }

        [Fact]
        public void Row_id_segments_escape_the_separators()
        {
            Assert.Equal("a%2Fb%5B1%5D%25", PageIndex.Escape("a/b[1]%"));
        }

        [Fact]
        public async Task A_custom_row_shows_no_content_and_no_reply_ever_holds_a_secret()
        {
            using var kit = new AgentKit();
            var page = await kit.Call("page.get", new JsonObject { ["module"] = ModuleId });
            var custom = page["data"]!["groups"]!.AsArray().SelectMany(g => g!["rows"]!.AsArray()).Single(r => r!["id"]!.GetValue<string>() == Ids.Secret)!.AsObject();
            Assert.Equal("custom", custom["kind"]!.GetValue<string>());
            Assert.True(custom["window_only"]!.GetValue<bool>());
            Assert.Equal(new[] { "header", "id", "kind", "window_only" }, custom.Select(p => p.Key).OrderBy(k => k));

            await kit.Call("hello");
            await kit.Call("status");
            await kit.Call("describe");
            await kit.Call("modules.list");
            await kit.Call("verbs.list");
            await kit.Call("verbs.run", new JsonObject { ["module"] = ModuleId, ["verb"] = "get" });
            await kit.Call("metrics.list");
            await kit.Call("logs.get", new JsonObject { ["tail"] = 500 });
            await kit.Call("plans.list");
            var credentials = Directory.GetFiles(kit.Env.Root, "credentials.json", SearchOption.AllDirectories);
            Assert.Contains(SecretText, File.ReadAllText(Assert.Single(credentials)));   // the secret exists, in the module's file
            Assert.DoesNotContain(kit.Replies, r => r.Contains(SecretText, StringComparison.Ordinal));
        }

        [Fact]
        public async Task Describe_lists_ops_errors_verbs_and_rows_quickly()
        {
            using var kit = new AgentKit();
            var d = (await kit.Call("describe"))["data"]!;
            Assert.Equal(AgentCatalog.Ops.Count, d["ops"]!.AsArray().Count);
            Assert.Equal(AgentErrors.All.Count, d["errors"]!.AsArray().Count);
            var module = d["modules"]!.AsArray().Single()!;
            Assert.Contains(module["verbs"]!.AsArray(), v => v!["verb"]!.GetValue<string>() == "get" && v["access"]!.GetValue<string>() == "read_only");
            Assert.True(module["rows"]!.AsArray().Count >= 15);
            Assert.True(d["took_ms"]!.GetValue<long>() < 2000);
            Assert.Equal(AgentErrors.NotFound, Code(await kit.Call("describe", new JsonObject { ["module"] = "zzz" })));
            Assert.Single((await kit.Call("describe", new JsonObject { ["module"] = ModuleId }))["data"]!["modules"]!.AsArray());
        }

        [Fact]
        public async Task A_read_only_verb_runs_without_a_question()
        {
            using var kit = new AgentKit();
            var r = await kit.Call("verbs.run", new JsonObject { ["module"] = ModuleId, ["verb"] = "get" });
            Assert.True(Ok(r));
            Assert.Contains("mode=normal", r["data"]!["output"]!.GetValue<string>());
            Assert.Equal(0, kit.Prompt.Count);
            Assert.Equal(AgentErrors.NotFound, Code(await kit.Call("verbs.run", new JsonObject { ["module"] = ModuleId, ["verb"] = "nope" })));
        }

        [Fact]
        public async Task Logs_filter_by_source_and_level()
        {
            using var kit = new AgentKit();
            kit.Host.Log.Write(LogLevel.Warn, "agent-log-test", "a warning");
            kit.Host.Log.Write(LogLevel.Info, "agent-log-test", "an info");
            var r = await kit.Call("logs.get", new JsonObject { ["source"] = "agent-log-test", ["level"] = "warn" });
            var entries = r["data"]!["entries"]!.AsArray();
            Assert.Single(entries);
            Assert.Equal("a warning", entries[0]!["message"]!.GetValue<string>());
        }

        // ---------------------------------------------------------------- writes

        [Fact]
        public async Task An_approved_set_runs_through_the_window_editor_and_the_scope_answers_the_rows_own_question()
        {
            using var kit = new AgentKit();
            var r = await kit.Call("page.set", Set(Ids.Limit, 55));
            Assert.True(Ok(r), r.ToJsonString());
            Assert.Equal(55, kit.Row<NumberRow>(Ids.Limit).Value.Value);
            Assert.Equal(1, kit.Prompt.Count);
            var change = kit.Prompt.Asked[0].Changes.Single();
            Assert.Equal("40", change.From);
            Assert.Equal("55", change.To);
            Assert.Equal(EffectKind.Hardware, change.EffectKind);
            Assert.Empty(kit.Inner.Requests);                             // the row's own question was answered by the approved request
            Assert.False(RowEditors.For(kit.Module, kit.Row<NumberRow>(Ids.Limit)).IsDirty);
            Assert.Contains(kit.AuditLines(), l => l.Contains("agent page.set module=agent-test " + Ids.Limit + " values=55 caller=agent-test-client.exe pid=4242", StringComparison.Ordinal) && l.EndsWith("-> done", StringComparison.Ordinal));
            Assert.Contains(kit.Host.Log.Recent(), e => e.Source == AgentKit.ModuleId && e.Message.StartsWith("agent: the approved request answered", StringComparison.Ordinal));
        }

        [Fact]
        public async Task A_no_is_remembered_for_60_seconds_for_the_identical_request_only()
        {
            using var kit = new AgentKit();
            kit.Prompt.Answer = FakeAgentPrompt.Mode.No;
            Assert.Equal(AgentErrors.Denied, Code(await kit.Call("page.set", Set(Ids.Echo, true))));
            Assert.Equal(AgentErrors.Denied, Code(await kit.Call("page.set", Set(Ids.Echo, true))));
            Assert.Equal(1, kit.Prompt.Count);                             // the second one was not asked
            Assert.Contains(kit.AuditLines(), l => l.EndsWith("-> denied (remembered)", StringComparison.Ordinal));
            kit.Prompt.Answer = FakeAgentPrompt.Mode.Yes;
            Assert.True(Ok(await kit.Call("page.set", Set(Ids.Echo, false))));   // a different request is asked
            kit.Time.Advance(TimeSpan.FromSeconds(61));
            Assert.True(Ok(await kit.Call("page.set", Set(Ids.Echo, true))));
            Assert.Equal(3, kit.Prompt.Count);
            Assert.True(kit.Row<ToggleRow>(Ids.Echo).Value.Value);
        }

        [Fact]
        public async Task Pending_then_wait_same_id_on_resend_busy_for_others()
        {
            using var kit = new AgentKit();
            kit.Prompt.Answer = FakeAgentPrompt.Mode.Hold;
            var first = await kit.Call("page.set", Set(Ids.Limit, 60), wait: 0);
            Assert.Equal(AgentErrors.Pending, Code(first));
            var id = first["data"]!["request"]!.GetValue<string>();
            Assert.Equal("waiting_for_owner", first["data"]!["state"]!.GetValue<string>());
            for (int i = 0; i < 50 && kit.Prompt.Count == 0; i++) await Task.Delay(10);

            var again = await kit.Call("page.set", Set(Ids.Limit, 60), wait: 0);
            Assert.Equal(id, again["data"]!["request"]!.GetValue<string>());
            Assert.Equal(AgentErrors.Busy, Code(await kit.Call("page.set", Set(Ids.Echo, true), wait: 0)));
            Assert.Equal(id, (await kit.Call("status"))["data"]!["pending_request"]!["request"]!.GetValue<string>());
            Assert.Equal(1, kit.Prompt.Count);

            kit.Prompt.Release(true);
            var done = await kit.Call("wait", new JsonObject { ["request"] = id }, wait: 10);
            Assert.True(Ok(done), done.ToJsonString());
            Assert.Equal(60, kit.Row<NumberRow>(Ids.Limit).Value.Value);
            Assert.True(Ok(await kit.Call("wait", new JsonObject { ["request"] = id }, wait: 0)));   // kept for later waits
            kit.Time.Advance(TimeSpan.FromMinutes(11));
            Assert.Equal(AgentErrors.NotFound, Code(await kit.Call("wait", new JsonObject { ["request"] = id }, wait: 0)));
        }

        [Fact]
        public async Task Cancel_withdraws_a_question_that_is_still_open()
        {
            using var kit = new AgentKit();
            kit.Prompt.Answer = FakeAgentPrompt.Mode.Hold;
            var first = await kit.Call("page.set", Set(Ids.Echo, true), wait: 0);
            var id = first["data"]!["request"]!.GetValue<string>();
            for (int i = 0; i < 50 && kit.Prompt.Count == 0; i++) await Task.Delay(10);
            Assert.True(Ok(await kit.Call("cancel", new JsonObject { ["request"] = id })));
            var after = await kit.Call("wait", new JsonObject { ["request"] = id }, wait: 5);
            Assert.Equal(AgentErrors.Denied, Code(after));
            Assert.False(kit.Row<ToggleRow>(Ids.Echo).Value.Value);
            kit.Prompt.Answer = FakeAgentPrompt.Mode.Yes;
            Assert.True(Ok(await kit.Call("page.set", Set(Ids.Echo, true))));   // a withdrawal is not a remembered no
            Assert.Equal(AgentErrors.NotFound, Code(await kit.Call("cancel", new JsonObject { ["request"] = "r-0000000000000000" })));
        }

        [Fact]
        public async Task Expect_and_a_value_moved_while_asking_are_conflicts_and_write_nothing()
        {
            using var kit = new AgentKit();
            var args = Set(Ids.Limit, 50);
            args["expect"] = 41;
            var r = await kit.Call("page.set", args);
            Assert.Equal(AgentErrors.Conflict, Code(r));
            Assert.Equal(40, r["data"]!["current"]!.GetValue<double>());
            Assert.Equal(0, kit.Prompt.Count);

            kit.Prompt.Answer = FakeAgentPrompt.Mode.Hold;
            var pending = await kit.Call("page.set", Set(Ids.Limit, 50), wait: 0);
            for (int i = 0; i < 50 && kit.Prompt.Count == 0; i++) await Task.Delay(10);
            kit.Row<NumberRow>(Ids.Limit).Value.Value = 70;                // the owner changed it in the window meanwhile
            kit.Prompt.Release(true);
            var moved = await kit.Call("wait", new JsonObject { ["request"] = pending["data"]!["request"]!.GetValue<string>() }, wait: 10);
            Assert.Equal(AgentErrors.Conflict, Code(moved));
            Assert.Equal(70, kit.Row<NumberRow>(Ids.Limit).Value.Value);
            Assert.Empty(kit.Inner.Requests);
        }

        [Fact]
        public async Task An_unapplied_window_edit_is_a_conflict()
        {
            using var kit = new AgentKit();
            var editor = RowEditors.For(kit.Module, kit.Row<NumberRow>(Ids.Limit));
            editor.SetDraft(77);
            Assert.Equal(AgentErrors.Conflict, Code(await kit.Call("page.set", Set(Ids.Limit, 50))));
            Assert.Equal(77, editor.Draft);
            editor.Discard();
            Assert.True(Ok(await kit.Call("page.set", Set(Ids.Limit, 50))));
        }

        [Fact]
        public async Task Values_are_checked_like_the_window_checks_them()
        {
            using var kit = new AgentKit();
            Assert.Equal(AgentErrors.BadArgs, Code(await kit.Call("page.set", Set(Ids.Limit, 13))));      // the module's own Validate
            Assert.Equal(AgentErrors.BadArgs, Code(await kit.Call("page.set", Set(Ids.Limit, 500))));     // range
            Assert.Equal(AgentErrors.BadArgs, Code(await kit.Call("page.set", Set(Ids.Mode, "turbo"))));  // option
            Assert.Equal(AgentErrors.BadArgs, Code(await kit.Call("page.set", Set(Ids.Label, "eleven chars"))));
            Assert.Equal(AgentErrors.BadArgs, Code(await kit.Call("page.set", Set(Ids.Status, "x"))));    // a value row is read-only
            Assert.Equal(AgentErrors.BadArgs, Code(await kit.Call("page.set", Set(Ids.Secret, "x"))));    // window only
            Assert.Equal(AgentErrors.NotFound, Code(await kit.Call("page.set", Set("group.basic/nope", "x"))));
            var locked = await kit.Call("page.set", Set(Ids.Locked, true));
            Assert.Equal(AgentErrors.Failed, Code(locked));
            Assert.Contains("Locked while the test says so", locked["error"]!["message"]!.GetValue<string>());
            Assert.Equal(0, kit.Prompt.Count);
            Assert.True(Ok(await kit.Call("page.set", Set(Ids.Mode, "fast"))));
            Assert.True(Ok(await kit.Call("page.set", Set(Ids.TwinB, false))));
            Assert.True(Ok(await kit.Call("page.set", Set(Ids.Key, "Ctrl+Alt+F9"))));
            Assert.True(Ok(await kit.Call("page.set", Set(Ids.ProfileOn, true))));
            Assert.Equal("fast", kit.Row<ChoiceRow>(Ids.Mode).Value.Value);
            Assert.False(kit.Row<ToggleRow>(Ids.TwinB).Value.Value);
            Assert.False(kit.Row<ToggleRow>(Ids.TwinA).Value.Value);
        }

        [Fact]
        public async Task A_change_set_stops_at_the_first_failure()
        {
            using var kit = new AgentKit();
            var actions = new JsonArray
            {
                new JsonObject { ["do"] = "set", ["row"] = Ids.Echo, ["value"] = true },
                new JsonObject { ["do"] = "verb", ["verb"] = "set", ["args"] = new JsonArray("99") },
                new JsonObject { ["do"] = "set", ["row"] = Ids.Label, ["value"] = "after" },
            };
            var r = await kit.Call("page.apply", new JsonObject { ["module"] = ModuleId, ["actions"] = actions });
            Assert.Equal(AgentErrors.Failed, Code(r));
            Assert.Equal(1, kit.Prompt.Count);
            Assert.Equal(3, kit.Prompt.Asked[0].Changes.Count);
            var steps = r["data"]!["steps"]!.AsArray();
            Assert.True(steps[0]!["ok"]!.GetValue<bool>());
            Assert.False(steps[1]!["ok"]!.GetValue<bool>());
            Assert.False(steps[2]!["ran"]!.GetValue<bool>());
            Assert.True(kit.Row<ToggleRow>(Ids.Echo).Value.Value);
            Assert.Equal("", kit.Row<TextRow>(Ids.Label).Value.Value);
            Assert.Contains(kit.AuditLines(), l => l.EndsWith("-> failed (2/3 ran)", StringComparison.Ordinal));

            var tooMany = new JsonArray(Enumerable.Range(0, PageWrites.MaxActions + 1).Select(_ => (JsonNode)new JsonObject { ["do"] = "press", ["row"] = Ids.Clear }).ToArray());
            Assert.Equal(AgentErrors.BadArgs, Code(await kit.Call("page.apply", new JsonObject { ["module"] = ModuleId, ["actions"] = tooMany })));
        }

        [Fact]
        public async Task Press_then_revert_a_hardware_button_and_a_value_row()
        {
            using var kit = new AgentKit();
            Assert.Equal(AgentErrors.Failed, Code(await kit.Call("page.revert", new JsonObject { ["module"] = ModuleId, ["row"] = Ids.Boost })));
            Assert.True(Ok(await kit.Call("page.press", new JsonObject { ["module"] = ModuleId, ["row"] = Ids.Boost })));
            var revert = await kit.Call("page.revert", new JsonObject { ["module"] = ModuleId, ["row"] = Ids.Boost });
            Assert.True(Ok(revert), revert.ToJsonString());
            Assert.Equal(AgentErrors.Failed, Code(await kit.Call("page.revert", new JsonObject { ["module"] = ModuleId, ["row"] = Ids.Boost })));
            Assert.Contains("boost=False", (await kit.Call("verbs.run", new JsonObject { ["module"] = ModuleId, ["verb"] = "get" }))["data"]!["output"]!.GetValue<string>());

            Assert.True(Ok(await kit.Call("page.set", Set(Ids.Limit, 60))));
            var back = await kit.Call("page.revert", new JsonObject { ["module"] = ModuleId, ["row"] = Ids.Limit });
            Assert.True(Ok(back), back.ToJsonString());
            Assert.Equal(40, kit.Row<NumberRow>(Ids.Limit).Value.Value);
            Assert.Equal("60", kit.Prompt.Asked.Last().Changes[0].From);
            Assert.Equal("40", kit.Prompt.Asked.Last().Changes[0].To);
            Assert.Empty(kit.Inner.Requests);                             // every question inside was the one approved, exactly

            var clear = await kit.Call("page.press", new JsonObject { ["module"] = ModuleId, ["row"] = Ids.Clear });
            Assert.True(Ok(clear));
            Assert.Contains("The page asks: Clear History?", kit.Prompt.Asked.Last().Changes[0].Notes);
        }

        [Fact]
        public async Task A_verb_gets_at_most_three_answers_and_nothing_after_the_action_returned()
        {
            using var kit = new AgentKit();
            var five = await kit.Call("verbs.run", new JsonObject { ["module"] = ModuleId, ["verb"] = "ask", ["args"] = new JsonArray("5") });
            Assert.True(Ok(five), five.ToJsonString());
            Assert.Contains("yes=3/5", five["data"]!["output"]!.GetValue<string>());
            Assert.Equal(2, kit.Inner.Requests.Count);

            // change C: a task the verb started during the action asks after the action returned: the owner's normal dialog gets it
            Assert.True(Ok(await kit.Call("verbs.run", new JsonObject { ["module"] = ModuleId, ["verb"] = "leak" })));
            string leaked = "";
            for (int i = 0; i < 100; i++)
            {
                leaked = (await kit.Call("verbs.run", new JsonObject { ["module"] = ModuleId, ["verb"] = "leaked" }))["data"]!["output"]!.GetValue<string>();
                if (leaked.StartsWith("leaked=yes", StringComparison.Ordinal) || leaked.StartsWith("leaked=error", StringComparison.Ordinal)) break;
                await Task.Delay(20);
            }
            Assert.Equal("leaked=yes=False", leaked);
            Assert.Equal(3, kit.Inner.Requests.Count);
        }

        [Fact]
        public async Task A_value_that_throws_faults_the_module_and_the_reply_says_so()
        {
            using var kit = new AgentKit();
            Assert.True(Ok(await kit.Call("verbs.run", new JsonObject { ["module"] = ModuleId, ["verb"] = "break" })));
            var page = await kit.Call("page.get", new JsonObject { ["module"] = ModuleId });
            Assert.True(Ok(page));
            Assert.Equal(ModuleLifecycle.Faulted, kit.Module.Lifecycle);
            Assert.Equal(AgentErrors.ModuleNotRunning, Code(await kit.Call("page.set", Set(Ids.Echo, true))));
            Assert.True(Ok(await kit.Call("page.get", new JsonObject { ["module"] = ModuleId })));   // the last page still reads
        }

        [Fact]
        public void Audit_values_are_cut_to_one_line()
        {
            var cut = AgentService.OneLine("a\nb" + new string('x', 300), AgentService.AuditValueMax);
            Assert.DoesNotContain('\n', cut);
            Assert.StartsWith("a b", cut);
            Assert.EndsWith("…(303 chars)", cut);
        }
    }
}
