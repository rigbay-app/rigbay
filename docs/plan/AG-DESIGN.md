# AG1 design: the agent interface (protocol v2 on the instance pipe, `rigbay.exe --json`)

Status: approved by the coordinator on 2026-12-08 with changes A to E (folded in below, marked "(A)" to "(E)"). Owner decisions 1a (every change approved in the window, each time, nothing remembered),
2a (local only) and "no secrets out" are taken as fixed. AG2 (MCP server, packaging, SKILL.md) builds on sections 2 to 4.

## 1. Pieces

| Piece | Where | What |
|---|---|---|
| Wire file | `src/Rigbay.Core/Agent/AgentWire.cs` | Protocol version, pipe name rule, error codes and their exit codes, limits. No dependencies; **linked** (not referenced) into `Rigbay.Cli`, so there is one source of truth and `rigbay.exe` needs no `Rigbay.Core.dll`. |
| Op catalog | `src/Rigbay.Core/Agent/AgentCatalog.cs` | Every op: name, CLI words, read/write/free, arguments (name, type, required, enum, help), output shape, one-line summary. Pure data, also linked into the CLI (offline `--help`). `describe` returns it plus live module data. |
| Agent service | `src/Rigbay.Core/Agent/*` | Parses a request, checks the kill switch, dispatches, asks the owner, keeps pending requests and results, writes the audit line, answers matching module questions inside an approved request. Core ops: modules (read), page, verbs, metrics, logs, plans. No WinUI. |
| Pipe server | `src/Rigbay.Core/Agent/AgentPipeServer.cs` (P/Invoke in `PipeNative.cs`) | Creates the pipe itself (section 7), reads lines, sends arrays to the old handler and objects to the service, identifies the caller, enforces the limits. In Core so tests run a real pipe. |
| App side | `src/Rigbay.App/Agent/*`, `InstanceServer.cs`, `Ui/Approval.cs`, `Ui/SettingsPage.cs` | Ops that live in the app (modules install/update/remove/enable/disable, settings, app show/restart/quit), the dialog variant, the kill switch row, `--pipe-suffix`, UI-thread dispatch. |
| CLI | `src/Rigbay.Cli` -> `rigbay.exe` | Console, `asInvoker`, net10.0, no WinUI, no Core reference. Words -> one request -> print. |

## 2. Protocol v2

One UTF-8 JSON object per line each way, on the existing pipe. The server looks at the first non-blank character of the first line:
`[` is the old protocol (`["show"]`, `["quit"]`, `["cmd", words...]`, unchanged, one request per connection), `{` is v2.

Request: `{"v":2,"id":"<client id, optional, echoed>","op":"<op>","args":{...},"wait":<seconds, optional>}`

Reply: `{"v":2,"id":"<echo>","ok":true,"data":<any>}` or
`{"v":2,"id":"<echo>","ok":false,"error":{"code":"<code>","message":"<English>"},"data":<any or null>}`

A v2 connection may carry several requests, strictly one after the other (the reply comes before the next line is read). Field names are
`snake_case`. Times are ISO 8601 with offset. Texts meant for people (headers, labels, effect texts) are in Rigbay's current language and say so
in `hello.language`; ids, codes and `message` are English and stable.

| Code | Exit | Meaning |
|---|---|---|
| `not_running` | 3 | Client side only: nobody listens on the pipe. |
| `bad_request` | 2 | Not JSON, not an object, `v` is not 2, line over 64 KiB, `args` not an object. |
| `unknown_op` | 2 | No such op. |
| `bad_args` | 2 | Missing or wrong argument (type, enum, range, a value the row's own checks refuse, the kill switch as a target). |
| `not_found` | 2 | No such module, row, verb, metric, request id, plan. |
| `module_not_running` | 1 | The module exists but is off, failed or unsupported. |
| `denied` | 1 | The owner said no, closed the dialog, or said no to the identical request in the last 60 s. |
| `pending` | 4 | The owner has not answered within `wait`; `data.request` is the id for `wait`. The dialog stays open. |
| `busy` | 1 | Another agent request is waiting for the owner or running; or 4 v2 connections are open. |
| `conflict` | 1 | `expect` differs from the current value; the value moved between the dialog and the run; the window holds an unapplied edit of the row. |
| `disabled` | 1 | "Allow agents" is off (every op but `hello`). |
| `failed` | 1 | The change ran and failed (module refused, row disabled with its reason, verb exit 1, install error). `data` says which steps ran. |
| `unavailable` | 1 | Not possible now: no window to ask in, the UI thread did not answer in 5 s, no registry list yet, plan store untrusted. |
| `internal` | 1 | A bug in Rigbay; logged with the exception. |

Limits: request line at most 64 KiB (longer: `bad_request`, connection closed); at most 4 v2 connections at once (the 5th gets `busy` and is
closed); the first line must arrive within 10 s of connecting, and a connection idle for 60 s after a reply is closed; a reply is at most 1 MiB
(paged ops page, others answer `failed` "reply too large"); `wait` default 90 s, at most 600.

## 3. Ops

Reads and `free` ops need no approval. Every `write` op is one request = one dialog. CLI form: `rigbay <words> [args] [--json] [--wait s]`.

| Op | CLI | Kind | Args | Data |
|---|---|---|---|---|
| `hello` | `hello` | free | | `protocol`, `app_version`, `host_api`, `abstractions`, `language`, `agents_allowed`, `pid`. Answers even when agents are off. |
| `status` | `status` | read | | versions, language, module counts by state, `restart_required`, pending module operation, `pending_request` (id, op, module, asked_at, caller) or null, window shown or in tray. |
| `describe` | `describe [module]` | read | `module?` | `ops[]` (the catalog), `errors[]` (code, exit, meaning), `modules[]`: id, name, state, `verbs[]` (verb, access, usage, description, effect text and kind, has_preview, undo_verb), `rows[]` (id, kind, header, writable). (E) If rows for every module take more than about 2 s on the demo set, rows become opt-in with `describe <module>`; the result is recorded in AGENT.md. |
| `modules.list` | `modules list` | read | | per module: id, name, version, lifecycle, bay state, reason, enabled_by_user, pending (update/restart, version), declarations (admin, network, registry, services, probe paths), host API range, has_page. |
| `modules.catalog` | `modules catalog` | read | | registry state (fresh, cached at, offline, unreachable, invalid), `available[]` (id, name, version, state, installed_version, size, sha256, repository, declares summary, pending op), `installed[]` (id, version, update, previous_version, pending op), current operation and progress, last failure per module. |
| `modules.check` | `modules check` | read | | One registry request, exactly as the Modules page "Check" (network read; sets the last-check time). Then the catalog. |
| `modules.install` / `.update` | `modules install <id>` | write | `id` | (A) Only from the configured registry, by module id: no zip path, file or URL is accepted through this layer. Dialog: name, version, repository, SHA-256, size, declarations (for update: the new ones). Runs `ModuleManager.InstallAsync/UpdateAsync`; the result says a restart is needed. |
| `modules.remove` / `.rollback` / `.undo` | `modules remove <id>` | write | `id` | Same calls as the Modules page buttons. |
| `modules.enable` / `.disable` | `modules enable <id>` | write | `id` | `ModulePage.ToggleAsync`. The dialog lists the declarations when the owner never saw them; approving counts as having seen them (same as the turn-on dialog). |
| `page.get` | `page get <module>` | read | `module` | The page tree (section 4). An off module gives its last page with `running:false`. |
| `page.set` | `page set <module> <row> <value>` | write | `module,row,value,expect?` | Sets one value row through its Core editor (section 5). |
| `page.press` | `page press <module> <row>` | write | `module,row` | Runs one button. |
| `page.revert` | `page revert <module> <row>` | write | `module,row` | Revert of a value row (editor's previous value) or of a button. |
| `page.apply` | `page apply <module> --args-file f` | write | `module,actions[]` | A change set (section 6). |
| `verbs.list` | `verbs list [module]` | read | `module?` | Every running module's verbs with `CommandInfo` metadata. |
| `verbs.run` | `verbs run <module> <verb> [args...]` | read if the verb is `ReadOnly`, else write | `module,verb,args[]` | exit_code, output. A write shows the command line, the `Preview` text, the effect text and kind, the undo verb. |
| `metrics.list` | `metrics list [prefix]` | read | `prefix?` | id, label, description, unit, owner, available, format_hint. |
| `metrics.get` | `metrics get <id\|prefix*>...` | read | `ids[]`, `fresh?` (0-10 s) | id, value, unit, text (as the window formats it), time, age_ms, available, source. `fresh` subscribes to each id with the bus's normal `Subscribe` (the window's demand rule, so a demand-polled module polls) until each has a new sample or the time is up, then unsubscribes. |
| `metrics.history` | `metrics history <id>... [--minutes n]` | read | `ids[]` (at most 16), `minutes` 1-10 | The host's 10-minute history: slot width, `[time, value]` points. |
| `logs.get` | `logs get [--source s] [--level l] [--tail n] [--since t]` | read | `source?` (host, agent, module id), `level?`, `tail` 1-500 (100), `since?` | Entries from the in-memory 500 (time, level, source, message cut to 2000 chars, exception cut to 4000), `next_since`. Older lines are only in the log file, which this layer does not read. |
| `settings.get` | `settings get` | read | | Everything the Settings page shows: language (+ available), theme, start_with_windows, check_daily, release_memory_in_tray, release_memory_delay_seconds, tray_tip (mode, show_title, items), log_level, hotkeys[] (key, module, name, gesture, default, conflict), allow_agents (read only), versions. |
| `settings.set` | `settings set <key> <value>` | write | `key,value` | The same code as the Settings control of that key. `allow_agents` answers `bad_args`. Keys: `language`, `theme`, `start_with_windows`, `check_daily`, `release_memory_in_tray`, `release_memory_delay_seconds`, `log_level`, `tray_tip` (JSON object, cleaned by `TrayTipSettings.Clean`), `hotkey:<module>.<action>` (gesture text or null). |
| `plans.list` | `plans list` | read | | store trusted + reason, approvals (owner, plan, state, approved_at, lines), open runs (id, owner, plan, started_at, interrupted, undo_failed, steps). |
| `plans.revoke` | `plans revoke <owner>/<plan>` | write | `owner,plan` | `PlanEngine.RevokeAny`. |
| `app.show` | `app show` | free | | Brings the window forward. |
| `app.restart` / `app.quit` | `app restart` | write | | Approved: the reply is sent, then the app restarts (as "Restart now") or quits (as tray Quit) 0.5 s later. |
| `wait` | `wait <request>` | free | `request` | Blocks up to `wait` s for that request; then its final reply (same shape as the original op), or `pending` again. Results are kept 10 min after they end. |
| `cancel` | `cancel <request>` | free | `request` | Withdraws a request that still waits for the owner: the dialog closes, the request ends as `denied` ("withdrawn by the agent"). Withdrawing is not remembered as a "no". |

`rigbay.exe` only: `rigbay app start [--app-args "..."]` (section 9). `plans undo`/`forget` are not offered (the window cannot do them either).

## 4. The page and its row ids

`page.get` reads the page model instance the window shows (`ModuleEntry.Page`, else `LastPage`), on the UI thread (`RigbayHost.UiDispatcher`,
5 s, else `unavailable`); every module getter runs inside the module's fault boundary (`entry.InvokeFor`), so a getter that throws faults the module as
it would in the window. Shape: `module` (id, name, state, running), `state_line`, `primary` (a row or null), `groups[]` (id, header, rows[]), `links[]`.

A row: `id`, `kind` (`toggle`, `choice`, `number`, `text`, `shortcut`, `button`, `value`, `reading`, `expander`, `info`, `custom`), `header`,
`description`, `help`, `line`, `enabled`, `writable` (a kind that can be set or pressed, enabled, module running), and per kind: `value`; `options[]` (id,
label); `min`, `max`, `step`, `unit`; `max_length`, `placeholder`; `apply` (`immediate` or `apply_revert`) and `draft_pending` (the window holds an
unapplied edit); `button`, `revert_label`, `confirm` (the question of a `ConfirmKey`); `metric`, `text`, `available` for a reading; `severity`, `open`
for info; `children[]` and `header_row` for an expander; `effect` (`text`, `kind` `hardware|system_setting`, `revertible`, `safe_revert`, `revert_text`)
or null; `can_revert`. A `CustomRow` is `{"id":...,"kind":"custom","header":...,"window_only":true}` and nothing else, ever.

**Id rule.** An id is a path of segments joined by `/`. The primary row is `primary`. A group's segment is its `HeaderKey`; a row's segment is its
`HeaderKey`; an expander's children are below the expander's segment; an expander's `HeaderRow` is `<expander>/@header`. A `CustomRow` with an empty
header key uses `custom:<ControlId>`; any other empty key uses `row`. Among siblings (same parent) that share a segment, the first keeps it and the
n-th (n >= 2) gets `[n]`. Characters `/ [ ] %` inside a segment are written `%2F %5B %5D %25`. Literal keys (`=Gaming`) are kept as written.
Example: `group.profiles/=Gaming/row.pl1`. The ids depend only on keys and order, never on object identity, so they survive a page refresh
that rebuilds the same rows; a test reads an unchanged page twice and after a refresh and compares. A write resolves the id against the current
page at the moment it runs.

## 5. Writes on a page (same Core editors as the window)

`set`: value row only (toggle, choice, number, text, shortcut). Before the dialog: the row must exist, be enabled (else `failed` with the row's
description as reason), the module running; the value is converted (JSON bool, option id, number, string, gesture text or null) and checked with the
editor's own check (range, option, length, the module's `Validate` in its boundary; `bad_args` with the editor's message); `expect` must equal the
current value (`conflict`); the window must not hold an unapplied edit of the row (`conflict`). At run time the editor is `RowEditors.For(entry, row)` (the
window's instance) and the call is `SubmitAsync(value, detail)` started on the UI thread, with `detail = "<header>: <old> → <new>"` built with the
editor's formatter, exactly what `RowRenderer.Wire` passes. Immediate and apply-or-revert rows both apply at once (the agent has no draft).
`press`: `RowEditors.InvokeButtonAsync(entry, row, StopToken, "<header>: <button>")`. A `ConfirmKey` question is shown in the agent dialog instead
of its own dialog. `revert`: `editor.RevertAsync` for a value row (`failed` "nothing to revert" when `CanRevert` is false);
`RowEditors.RevertButtonAsync` for a button that was pressed through this layer in this run of the app.

Outcomes map: `Applied` -> ok with `value` read back (and `adjusted:true` when the module changed it), `Invalid` -> `bad_args`, `Declined` ->
`denied` (a module question that was asked normally and answered no), `Faulted` -> `failed` (the module is faulted, as in the window),
`NothingToDo` -> ok with `changed:false`. A failed button result -> `failed` with its message.

## 6. Approval flow

1. Parse and check the whole request first (section 5 checks for every action). Nothing is asked for a request that would be refused.
2. Fingerprint = SHA-256 of op, module and the canonical args. A "no" to the same fingerprint in the last 60 s: `denied` at once ("you said no to
   this 20 s ago"). The same fingerprint already waiting: the same `pending` id (idempotent re-send), not `busy`.
3. One agent request at a time from asking until its run ends: another gets `busy`.
4. The dialog (App, `ApprovalPrompt.ConfirmAgentAsync`, the same one-dialog-at-a-time gate as every approval; the window comes forward).
   Title: "An agent asks to change Rigbay". First line: "Asked by **<process name>**" and below it the full path and the pid. Then one block per action:
   - row set: "**<module> · <header>**", then old and new value in full, each in its own selectable, wrapping box (scroll for long text), then the
     row's effect text with its kind word ("Changes your hardware" / "Changes a Windows setting").
   - press: "**<module> · <header>**: Press "<button>"", the `ConfirmKey` question when there is one, the effect text.
   - revert: "**<module> · <header>**: <current> → <previous>", the revert effect text.
   - verb: the command line `rigbay <module> <verb> <args>` in bold, the `Preview` text, the effect text and kind, "Undo: <undo verb>" or "The module did not
     say what this changes" for a verb without metadata.
   - module ops: name, version, repository, SHA-256, size, declarations; settings: "<setting>: <old> → <new>"; app: "Restart Rigbay" / "Quit Rigbay".
   (D) When the window cannot come forward (it is in the tray, minimised, or Windows refused the focus change because another app, for example a
   full-screen game, is in front), one notification is raised through the existing tray-balloon path: "An agent asks to change Rigbay. Open Rigbay to
   answer." None when the window is already in front. Focus is taken exactly as the existing approval dialog takes it (`ShowFromTray`), not more.
   Caption: "Runs once, in this order, now. Nothing is remembered." Buttons: "Approve N change(s)" (accent) and "Deny"; focus starts on Deny (DL-1).
   The whole content is in a `ScrollViewer` (max 480 px). Closing the dialog = no. Keys `agent.*` (en, vi).
5. The request waits up to `wait`. Not answered: `pending` with `data.request`; the dialog stays open until the owner answers, the agent sends
   `cancel`, agents are switched off (closed = no), or 30 min pass (closed, `denied` "expired"). A late yes runs then; the result is kept 10 min.
6. Approved: the actions run in order, each on the UI thread start as the window does, each inside an **agent scope** (below). The first one that does
   not end ok stops the set; `data.steps[]` lists each action with `ran`, `ok`, `code`, `message`, `value`. Before each `set` runs, the current value
   must still be the old value the owner saw, else `conflict` for that step (nothing written).
7. One audit line in the log (source `agent`) per write request when it ends: `agent <op> module=<id> <row ids or verb line> values=<new values, each cut
   to 200 chars> caller=<name> pid=<pid> path=<path> -> <outcome>[ (<steps ran>/<steps>)]`. `busy`, remembered `denied` and `disabled` writes get their line too.

**Agent scope (answering the module's own question).** `AgentScope` is an `AsyncLocal` like H1's `CallScope`, set inside the async call that runs
one action and closed when the action ends. The service wraps the app's `IApprovalPrompt` with a decorator, so `RigbayHost.RequestApprovalTextAsync`
is unchanged (H1's plan-step check still runs first). The decorator answers yes without a dialog only when a scope is open on this flow and:
same module id, fewer than 3 answers in this action, and
- row action: the question's kind equals the row's `HardwareEffect.Kind` and its effect text equals the row's own effect text (`DescriptionKey`, or
  `RevertDescriptionKey` for a revert; the prompt sees the resolved text, not the key, so "same key" is checked as "same text of that key");
- verb action: H1's rule exactly: the question's kind equals the verb's declared `Effect.Kind`, or any kind when the verb declared none.

(C) The scope is closed by a flag when its action ends (`Close()` in a `finally`), not only by the `AsyncLocal` leaving the flow: a task the module starts during the action keeps the `AsyncLocal`, and a question it asks after the action returned goes to the normal dialog (tested).

Each answer is logged (`agent: the approved request answered '<effect>' | <detail> with yes`). Anything else goes to the normal dialog. Nothing is
stored; there is no session.

## 7. Pipe security

- **Remote clients.** .NET does not reject them: `NamedPipeServerStream.Windows.cs` (dotnet/runtime main, read 2026-12-08) builds `pipeModes` only
  from the transmission mode and never sets `PIPE_REJECT_REMOTE_CLIENTS`. So today a client on another machine that logs on as the owner (SMB,
  `\\pc\pipe\Rigbay.App.<SID>`) passes the ACL. The new server creates the pipe itself with `CreateNamedPipe(..., PIPE_TYPE_BYTE | PIPE_READMODE_BYTE |
  PIPE_REJECT_REMOTE_CLIENTS, ...)` and wraps the handle in `NamedPipeServerStream(direction, isAsync, isConnected:false, handle)`. The ACL also gets a
  deny ACE for `NETWORK` (S-1-5-2) as a second lock. Test: a control pipe without the flag reached through `\\localhost\pipe\...` (the SMB loopback,
  a remote client to the pipe) proves the path works; the real pipe must refuse it. When the control is not reachable (Server service off), the test says
  "inconclusive" instead of passing. This changes the old protocol too (same pipe): that is intended.
- **ACL.** Unchanged: one allow ACE, the owner's user SID, full control (plus the network deny). Checked in a test with `GetAccessControl`.
- **Integrity.** The pipe is created by an elevated process; `rigbay.exe` runs at medium integrity. The live check proves a medium client connects.
- **Caller.** `GetNamedPipeClientProcessId`, then `QueryFullProcessImageName` with `PROCESS_QUERY_LIMITED_INFORMATION`; shown in the dialog and the
  audit line. Not a security boundary (any process of the user can call), it tells the owner who asks.

(B) **The old path is closed to non-elevated callers.** `["cmd", ...]` and `["quit"]` are accepted only when the caller's token is High integrity or
above, decided by impersonating the client (`ImpersonateNamedPipeClient`, the thread token's `TokenIntegrityLevel`, `RevertToSelf`), never by the pid. A
medium caller gets exit 2 "use rigbay.exe: changes from other programs need the owner's approval" and a log line. `["show"]` stays open to the user's
processes. The legitimate callers are all elevated (Rigbay.App.exe verb forwarding and `--uninstall-cleanup`, which run under `requireAdministrator`; the
install and uninstall scripts, which call those; the second start, which sends `show`; the self-test); each is checked and listed in the report.

**What the old `cmd` path allowed before (B)** (found while designing; any process of the user, medium integrity included):
`quit` (Rigbay quits, modules shut down); `show`; every `ReadOnly` verb, including the ones that change module state: `watch pause|resume` (mutes the
owner's alerts up to 24 h), `demo-plan-target profile`; `recorder start|stop` (declared `Writes`, but the handlers write a CSV / end the owner's
recording without asking); `plans revoke` and `plans forget` (edit the admin-only plan files: a scene stops working; a run can no longer be undone);
**`plans undo <run>`, which runs the undo steps of an open plan run under H1's plan scope, so the target modules' own questions are answered yes
without a dialog** (only the recorded undo of steps the owner approved, still a hardware/system write); `demo-plan-owner start|end|revoke` (test
module). Verbs that write and call the approval API (xtu apply, predatorsense fan, steam-bypass on/off, sunshine on/off, tunnel on/off) show the
dialog. The kill switch does not cover the old path (it is `Rigbay.App.exe`'s own forwarding, now elevated callers only).

## 8. Kill switch and test pipe

- `AppSettings.AllowAgents` (default true, `app.json`), Settings > General row "Allow agents (rigbay.exe and MCP)" with the description "Lets other
  programs read Rigbay and ask you to approve changes". Off: every v2 op except `hello` answers `disabled`, an open agent dialog closes (no), pending
  requests end `denied`. It is not settable through this layer. A file edit by a non-admin process can turn it on again; that grants nothing,
  because every change still needs the dialog (DESIGN.md's rule is about automatic writes).
- `--pipe-suffix <name>` (`[A-Za-z0-9_-]{1,32}`) on `Rigbay.App.exe`: listen on `Rigbay.App.<SID>.<name>`. With `--allow-multi` and no suffix there is
  still no server (as today). The suffix survives "Restart now". `rigbay.exe --pipe-suffix <name>` or `RIGBAY_PIPE_SUFFIX`. Every test, the self-test and
  my live check use a suffix; nothing of mine connects to the default name.

## 9. `rigbay.exe`

`rigbay [--json] [--wait s] [--pipe-suffix x] [--args-file f | --args -] <words> [values] [--name value]`. Words map to an op through the catalog
(`page set` -> `page.set`); positional values fill the op's positional args in order, `--<arg> v` fills any arg, `--args-file f` (or `--args -` for stdin)
gives the whole `args` object as JSON and wins over the rest (values that are hard to quote). `--json` prints exactly the reply on stdout (one
document, also for errors and `not_running`, which the client builds). Without it: short human text (a table for lists, `ok`, or `error <code>:
message`). Exit codes as in section 2 (0 ok). `rigbay help` / `--help` / `<words> --help` is generated from the catalog (works offline);
`rigbay describe --json` is the full machine description from the running app.

`rigbay app start`: when `hello` answers, nothing to do. Without a suffix: run the task `Rigbay` ("Start with Windows") when it exists (`schtasks.exe
/Run /TN Rigbay`, the app then starts elevated without a prompt), else start `Rigbay.App.exe` from rigbay.exe's own folder with ShellExecute (UAC as usual);
then wait up to 30 s for `hello`. With a suffix the task is never used: `Rigbay.App.exe --allow-multi --pipe-suffix <x> <--app-args>`.

## 10. Tests (Core and CLI) and the live check

Core (`tests/Rigbay.Core.Tests/Agent/`): fake prompt (yes, no, never answers, closed), busy, 60 s denial memory with a fake clock, late approval then
`wait`, result kept 10 min, `cancel`, scope answers only matching questions and at most 3 (and never after the action ends), change set stops at the
first failure and reports steps, `expect` conflict, value moved before the run, window draft conflict, disabled row, `CustomRow` has no content, a
throwing getter/setter faults the module, limits (64 KiB, 5th connection, idle), the old array protocol unchanged, every registered op has a catalog
entry and the reverse, row ids stable over two reads and a refresh, kill switch, secrets (a test module with a password in a `CustomRow` field and a
credential file in its folder: no reply of any op contains either), the remote-client test (section 7), audit line content and the 200-char cut.
CLI (`tests/Rigbay.Cli.Tests`): word parsing, `--args-file`/stdin, exit code per error code, `--json` output against a fake pipe server on a suffix.
(B) old path: injected integrity probe (medium refused for `cmd` and `quit` with the log line and no arguments in it, `show` accepted, high
passes) and the real probe with the test process's own medium token (`cmd` refused for real). (C) the agent test module's `leak` verb asks
from a task 400 ms after its action returned: the question goes to the normal prompt, not the scope.
Self-test: v2 checks run only when the instance has its own `--pipe-suffix` (skipped under `--allow-multi` without one). Live: my own elevated
instance (`--allow-multi --data <scratch> --pipe-suffix ag1`) with the demo modules, driven by `rigbay.exe --pipe-suffix ag1 --json`; the dialog answered
through elevated UIA of my instance only (approve, deny, let one go `pending` then `wait`); a picture of the dialog rendered from my window, then `art put`.

**Result (2026-12-08).** Core 933 tests (31 agent), CLI 8, self-test 218 pass with a suffix (12 agent checks; the one failure, the
demo-fan folder text box width, fails the same way without the agent pipe and is not from AG1). (E) `describe` with every module's rows took 8
to 12 ms in the app on the demo set (11 modules, 21 KB), so rows stay in `describe`. Live (instance `--allow-multi --pipe-suffix ag1live`,
modules-test set): every read op; approve, deny, the remembered no, `pending` then `wait`, all pressed through elevated UIA of my window;
Allow agents off and on in the Settings page; `settings set release_memory_delay_seconds 120`; `app quit`; `app start --app-args`; from a
normal (medium) PowerShell `["cmd","demo-fan","status"]` and `["quit"]` got exit 2 and a log line each, `["show"]` exit 0; elevated
`Rigbay.App.exe --pipe-suffix ag1live demo-fan status` forwarded with exit 0. Not run: the notification with the window behind, `app restart`,
module install/update/remove through this layer, a real module write.

## 11. Files

New: `src/Rigbay.Core/Agent/**`, `src/Rigbay.App/Agent/**`, `src/Rigbay.Cli/**`, `tests/Rigbay.Core.Tests/Agent/**`, `tests/Rigbay.Cli.Tests/**`,
`docs/AGENT.md`, this file. Changed: `InstanceServer.cs` (uses the Core pipe server; `SendAsync` keeps its shape), `Program.cs`, `Options.cs`
(`--pipe-suffix`), `MainWindow.xaml.cs` (start the server with or without `--allow-multi`, attach the service), `Ui/Approval.cs` (agent variant),
`Ui/SettingsPage.cs` (kill switch row), `SelfTest*.cs`, `src/Rigbay.App/lang/*.lang`, `src/Rigbay.Core/lang/*.lang`, `Rigbay.sln`, `docs/APP.md`,
`CHANGELOG.md`. **Outside the listed paths, asked here:** `src/Rigbay.App/AppInfra.cs` (one property `AllowAgents` on `AppSettings`, and the app ops call
`ModulePage.ToggleAsync`/`InstallServices`, read only). No module, no HostApi, no `RigbayHost.cs`/`CallScope.cs` change (the decorator avoids it),
no packaging or installer.
