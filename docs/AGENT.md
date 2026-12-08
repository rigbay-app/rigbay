# Agents: `rigbay.exe`, MCP and protocol v2

Programs (a terminal, a script, an AI agent) can read everything the Rigbay window shows and ask for any change the window can make. They
talk to the running app over its own named pipe, with `rigbay.exe`, with its MCP server (`rigbay mcp`, for AI agents), or by writing JSON
lines to the pipe themselves. The design and the reasons behind it are in `docs/plan/AG-DESIGN.md`; this page is the reference.

## The three rules

1. **Reads are free. Every change waits for the owner.** Each change that comes through this layer opens a dialog in the Rigbay window and
   runs only after the owner presses **Approve**, every time. Nothing is remembered as approved: there is no trusted session and no
   "do not ask again". The next request asks again.
2. **Local only.** The only door is the named pipe of the owner's user on this machine. There is no TCP or HTTP listener. Remote pipe
   clients (another machine, or `\\localhost\pipe\...` over SMB) are refused: the pipe is created with `PIPE_REJECT_REMOTE_CLIENTS` and its
   ACL denies `NETWORK`.
3. **Secrets do not leave.** No password, token, key or content of a credential file is in any reply or log line. A module's own form
   (`CustomRow`, for example the Sunshine connection form) is window-only: `page get` shows that it exists and nothing else.

## Getting `rigbay.exe`

`rigbay.exe` is in the release zip and is installed next to `Rigbay.App.exe` (`C:\Program Files\Rigbay\rigbay.exe` by default). It is one
file (console, `asInvoker`, .NET 10 framework-dependent like the app, no WinUI and no Rigbay DLLs), so it runs from a normal shell without
a UAC prompt. To call it as plain `rigbay`, install with `install.ps1 -AddToPath`: it adds the program folder to **your user PATH** (not
the machine PATH; off by default) and notes that it did, and `uninstall.ps1` removes the entry only when the installer added it. Open a
new terminal after that.

From source, `tools\build.ps1` publishes it into `tools\out\app` with the release settings, or alone:

```
dotnet publish src\Rigbay.Cli\Rigbay.Cli.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o tools\out\app
```

Keep it next to `Rigbay.App.exe` so that `rigbay app start` finds the app.

## Quick start

```
rigbay status                                   Rigbay at a glance
rigbay describe --json                          every op, the error codes, every running module's verbs and row ids
rigbay page get demo-fan                        a module's page with row ids and values
rigbay page set demo-fan group.performance/row.light.header blue
                                                asks the owner; waits up to 90 s for the answer
rigbay page set demo-fan group.performance/row.light.header red --wait 5
                                                exit 4 "pending" after 5 s; the dialog stays open
rigbay wait r-6b4c6552dfb0c5ac --wait 120       the outcome of that request
rigbay cancel r-6b4c6552dfb0c5ac                withdraw it: the dialog closes
rigbay verbs run demo-plan-target get           a read-only verb runs at once
rigbay metrics get cpu.temp cpu.fan --fresh 2   asks the modules for new readings first
rigbay logs get --source agent --tail 20        the audit lines
```

`--json` prints exactly Rigbay's reply, one JSON document on stdout, also for errors. Without it the output is short text for people
(a table for lists, `error <code>: <message>` on stderr). `rigbay help` and `rigbay <command> --help` are generated from the op catalog and
work without a running Rigbay. Arguments that are hard to quote go in a file: `--args-file args.json` (or `--args -` for stdin) gives the
whole `args` object and wins over the words.

Exit codes: **0** ok, **1** failed or denied (also `busy`, `conflict`, `disabled`, `unavailable`, `module_not_running`), **2** usage, unknown
op, bad arguments or not found, **3** Rigbay is not running, **4** pending (`rigbay wait <request>`).

## MCP: `rigbay mcp`

`rigbay mcp` is an MCP server on stdio for AI agents (Claude Code and other MCP clients). The client starts it as a child process; each tool
call becomes one protocol v2 request on the pipe, so the three rules above hold unchanged: reads answer at once, every change waits for the
owner's **Approve** in the Rigbay window, there is no network listener, and no secret is in any result. It needs no rights of its own.

Add it to Claude Code (use the folder Rigbay is installed in):

```
claude mcp add rigbay -- "C:\Program Files\Rigbay\rigbay.exe" mcp
```

Other MCP clients take the same command in their JSON configuration:

```json
{
  "mcpServers": {
    "rigbay": {
      "command": "C:\\Program Files\\Rigbay\\rigbay.exe",
      "args": ["mcp"]
    }
  }
}
```

Options: `rigbay --pipe-suffix <name> mcp` talks to a test instance (below); `mcp --wait <s>` sets how long a change waits for the owner
before the tool answers pending (0 to 600, default 50).

- **Tools.** One tool per op of the table below, named after the op with `_` for the dot: `status`, `describe`, `page_get`, `page_set`,
  `verbs_run`, `modules_install`, `wait`, `cancel`, `app_start` and the rest, in the catalog's order. The list is static (no
  `listChanged`): module ids, verbs and row ids are arguments, found with `describe` and `page_get`. Each tool's `inputSchema` is the op's
  arguments as JSON Schema (types, `enum`, `required`, `additionalProperties: false`), and the descriptions are written for an agent:
  a change says that it waits for the owner to approve in the Rigbay window.
- **`wait` argument.** Changes, `verbs_run` and `wait` take an extra `wait` (seconds, 0 to 600) for that one call; the default is 50 s, below
  the 60 s request timeout many clients use, so the client does not give up first.
- **Results.** Success: the reply's `data` as JSON text, and the same as `structuredContent` (wrapped as `{"data": ...}` when it is not an
  object). An error is a tool result with `isError: true`, text `error <code>: <message>` and `structuredContent`
  `{"error": {"code", "message"}, "hint", "data"}`; the codes are those of the table below. `not_running` carries the hint to call
  `app_start`; `denied` says not to repeat the identical request; `disabled` says that "Allow agents" is off.
- **Pending** is not an error: the result says `PENDING`, and `structuredContent` is
  `{"status": "pending", "request": "<id>", "next": {"tool": "wait", "arguments": {"request": "<id>"}}, ...}`. The dialog stays open;
  calling `wait` with that id returns the outcome (call it again while it is still pending), `cancel` withdraws it.
- **Annotations.** `readOnlyHint` on every read; `destructiveHint` on `modules_remove`, `plans_revoke` and `app_quit`, and not set on
  `page_press`, `page_apply` and `verbs_run` (the module decides what they do, so the MCP default "may be destructive" applies);
  `idempotentHint` on `page_set`, `settings_set`, `modules_enable`, `modules_disable`, `modules_remove`, `plans_revoke`, `app_show`,
  `app_start` and `cancel`; `openWorldHint` only on `modules_check`, `modules_install` and `modules_update` (the registry and GitHub).
- **Protocol.** JSON-RPC 2.0, one message per line (UTF-8, at most 4 MiB). Only protocol messages are written to stdout; diagnostics go to
  stderr. Versions: `2026-07-28` (stateless: `server/discover`, the version and client capabilities in every request's `_meta`) and the
  `initialize` handshake of `2025-11-25`, `2025-06-18`, `2025-03-26` and `2024-11-05`. Calls run concurrently; `notifications/cancelled`
  only stops waiting for a call and sends no result. It does not withdraw anything: a change still waiting for the owner stays open in the
  window and runs if the owner approves it. `status` shows its request id (sending the identical request again also returns it), and
  `cancel` with that id withdraws it. When stdin closes the server finishes the calls in flight and exits 0.

**The skill.** `rigbay skill` prints a `SKILL.md` for agents that read skills (Claude Code and others): the commands in groups with one
example each, `--json`, the exit and error codes, the approval rules, and "start with `rigbay status --json` and `rigbay describe --json`".
It is generated from the op catalog; what differs per machine (modules, verbs, rows, readings) is left to `describe`. The committed copy
is [`docs/agent-skill/SKILL.md`](agent-skill/SKILL.md); after a change to the catalog regenerate it with
`rigbay skill --out docs/agent-skill/SKILL.md` (a test fails while the two differ).

## The pipe and protocol v2

Pipe: `\\.\pipe\Rigbay.App.<user SID>` (the running app), or `Rigbay.App.<user SID>.<suffix>` for a test instance (below). One UTF-8 JSON
object per line each way. A connection may carry several requests, strictly one after the other.

```
-> {"v":2,"id":"42","op":"page.set","args":{"module":"demo-fan","row":"group.performance/row.light.header","value":"blue"},"wait":90}
<- {"v":2,"id":"42","ok":true,"data":{"row":"group.performance/row.light.header","value":"blue","text":"Blue","changed":true,"adjusted":false}}
<- {"v":2,"id":"43","ok":false,"error":{"code":"denied","message":"The owner said no."},"data":null}
```

`v` must be 2. `id` is yours and is echoed. `wait` (seconds, 0 to 600, default 90) is how long a change waits for the owner before the reply
is `pending`. Field names are `snake_case`, times ISO 8601 with offset. Texts for people (headers, labels, effect texts) are in Rigbay's
current language (`hello.language`); ids, codes and `message` are English and stable.

| Code | Exit | Meaning |
|---|---|---|
| `not_running` | 3 | Client side only: nobody listens on the pipe. |
| `bad_request` | 2 | Not JSON, not an object, `v` is not 2, a line over 64 KiB, `args` not an object. |
| `unknown_op` | 2 | No such op. |
| `bad_args` | 2 | A missing or wrong argument, a value the row's own checks refuse, `allow_agents` as a target. |
| `not_found` | 2 | No such module, row, verb, metric, request id or plan. |
| `module_not_running` | 1 | The module exists but is off, failed or unsupported. |
| `denied` | 1 | The owner said no, the request was withdrawn, nobody answered in 30 minutes, or the owner said no to the identical request less than 60 s ago. |
| `pending` | 4 | No answer within `wait`; `data.request` is the id for `wait` and `cancel`. The dialog stays open. |
| `busy` | 1 | Another agent request is waiting for the owner or running, a module operation is running (the `modules` changes), or 4 connections are open. |
| `conflict` | 1 | `expect` differs from the current value, the value moved between the dialog and the run, or the window holds an unapplied edit of the row. |
| `disabled` | 1 | "Allow agents" is off (every op but `hello`). |
| `failed` | 1 | The change ran and failed; `data` says which steps ran. |
| `unavailable` | 1 | Not possible now (the window did not answer in 5 s, Rigbay is quitting, no registry list yet). |
| `internal` | 1 | A bug in Rigbay; logged with the exception. |

Limits: a request line is at most 64 KiB; at most 4 connections at once (the 5th gets `busy`); the first line must come within 10 s of
connecting and a connection idle for 60 s is closed; a reply is at most 1 MiB (`logs get` and `metrics` page instead).

## Ops

"asks" means the op is a change and opens the dialog. `verbs run` asks unless the module declared the verb read-only.

| Op | CLI | | What |
|---|---|---|---|
| `hello` | `hello` | | Protocol and app versions, language, `agents_allowed`, pid. Answers even when agents are off. |
| `status` | `status` | | Versions, language, modules by state, restart needed, the running module operation, the request waiting for the owner, the pipe name. |
| `describe` | `describe [module]` | | Every op with its arguments, the error codes, and per running module its verbs and page rows. |
| `modules.list` | `modules list` | | Installed modules: state, version, reason, what they declare they use. |
| `modules.catalog` | `modules catalog` | | The registry as the Modules page shows it: available, installed, updates, the running operation. |
| `modules.check` | `modules check` | | One registry request (as the Modules page's Check), then the catalog. |
| `modules.install`, `.update`, `.remove`, `.rollback`, `.undo` | `modules install <id>` ... | asks | Only from the configured registry, by module id. No zip path, file or URL is accepted. The dialog names the repository, the release, the SHA-256 and what the module declares; the change is applied at the next start, as in the window. |
| `modules.enable`, `.disable` | `modules enable <id>` | asks | Turns a module on or off (and keeps it so). Turning on also accepts the module's declarations, which the dialog lists. |
| `page.get` | `page get <module>` | | The page as the window shows it: every row with id, kind, texts, value, options, limits, effect. |
| `page.set` | `page set <module> <row> <value> [--expect v]` | asks | One value row through the same editor the window uses. |
| `page.press` | `page press <module> <row>` | asks | One button row. |
| `page.revert` | `page revert <module> <row>` | asks | A row's last applied change (a value's previous value, or a button's revert action). |
| `page.apply` | `page apply <module> --args-file f` | asks | Up to 16 actions (`set`, `press`, `revert`, `verb`) after one approval, in order; stops at the first failure. |
| `verbs.list` | `verbs list [module]` | | Verbs with what they declare: access, usage, effect, preview, undo. |
| `verbs.run` | `verbs run <module> <verb> [args...]` | asks* | A read-only verb runs at once; any other verb asks first. |
| `metrics.list` | `metrics list [prefix]` | | Every metric on the bus. |
| `metrics.get` | `metrics get <ids>... [--fresh s]` | | Latest values (at most 256 ids; `cpu.*` prefixes allowed). `--fresh` asks the modules for a new sample first, as an open page does. |
| `metrics.history` | `metrics history <ids>... [--minutes n]` | | The last 1 to 10 minutes the host keeps (one point per 2 s), at most 16 ids. |
| `logs.get` | `logs get [--source] [--level] [--tail] [--since]` | | The last 500 log entries the app keeps in memory; `next_since` pages. |
| `settings.get` | `settings get` | | Everything the Settings page shows. |
| `settings.set` | `settings set <key> <value>` | asks | `language`, `theme`, `start_with_windows`, `check_daily`, `release_memory_in_tray`, `release_memory_delay_seconds`, `log_level`, `tray_tip`, `hotkey:<module>.<action>`. `allow_agents` cannot be set here. |
| `plans.list` | `plans list` | | Approved plans (H1) and their open runs. |
| `plans.revoke` | `plans revoke <plan>` | asks | Withdraws the owner's approval of a plan. |
| `app.show` | `app show` | | Brings the window forward. |
| `app.restart`, `app.quit` | `app restart`, `app quit` | asks | As "Restart now" and Quit in the tray. |
| | `app start [--app-args "..."]` | | `rigbay.exe` only: starts Rigbay when `hello` does not answer (the "Start with Windows" task when it exists, else `Rigbay.App.exe` from `rigbay.exe`'s folder, which asks for administrator as usual) and waits up to 30 s for `hello`. |
| `wait` | `wait <request>` | | The final reply of a request that answered `pending` (results are kept 10 minutes). |
| `cancel` | `cancel <request>` | | Withdraws a request that still waits for the owner; the dialog closes. |

`rigbay describe --json` is the machine-readable form of this table and of every argument.

## Row ids

An id is a path joined by `/`: the group's header key, then the row's header key, for example `group.performance/row.light.header`. The
primary row is `primary`. An expander's children are below the expander's segment; an expander's header switch is `<expander>/@header`.
Siblings with the same segment: the first keeps it, the n-th gets `[n]`. `/ [ ] %` inside a segment are written `%2F %5B %5D %25`. Literal
names keep their `=` (`group.curves/=Gaming`). Ids depend only on keys and order, so they stay the same over reads and page refreshes. Take
them from `page get` or `describe`; a write resolves the id against the page as it is when the write runs.

## How a change is approved

- **The dialog** says who asks (program name, process id, full path), every change in the order it runs (the module and row, the exact
  values `from -> to` or the command line, the module's own effect text, notes such as "the module asks again during the change"), and
  "Runs once, in this order, now. Nothing is remembered: the next request asks again." Keyboard focus starts on **Deny**, so Enter alone
  never approves. It waits for the same one-at-a-time slot as the module approval dialog.
- **When the window cannot come forward** (Windows keeps another program in front), Rigbay shows one notification: "An agent asks to change
  Rigbay. Open Rigbay to answer." None when the window is already in front.
- **One request at a time.** While a request waits for the owner or runs, another change answers `busy`. Reads go on.
- **Pending.** A request that is not answered within `wait` replies `pending` with its id; the dialog stays open. Sending the identical
  request again returns the same id. `wait <id>` returns the final reply; `cancel <id>` withdraws it. Nobody answering for 30 minutes closes
  the question as `denied`.
- **A no is remembered for 60 s,** keyed on the op, the module and the arguments (not the caller): the identical request is refused at once
  without a second dialog. After 60 s it asks again.
- **Questions of the module during an approved change.** A row or verb that asks its own approval while the approved action runs gets its
  answer from the owner's Approve, but only when the question is the one the owner saw (same module, same effect text and kind), at most 3 times
  per request, and only while the action runs: a question asked by a task the module started and that comes after the action has returned
  goes to the normal dialog. Anything else goes to the normal dialog.
- **Rows with Apply/Revert** are applied at once (an agent has no draft); the window's own unapplied edit of the row is a `conflict`.
- **Button revert** is offered only after the button was pressed through this layer.

## The "Allow agents" switch

Settings > General > **Allow agents (rigbay.exe and MCP)**, on by default. Off: every op except `hello` answers `disabled` (reads too), an
open agent dialog closes as a no, and waiting requests end. Only the owner can switch it, in the window; `settings set allow_agents` is
refused. `hello` still answers, with `"agents_allowed":false`, so a program can tell "off" from "not running".

## The audit log

Every change request writes one line with source `agent` to the log (Log page, `rigbay logs get --source agent`):

```
agent page.set module=demo-fan group.performance/row.light.header values=Off caller=rigbay.exe pid=18992 path=C:\...\rigbay.exe -> done
```

Outcomes: `done`, `failed (2/3 ran)`, `denied`, `denied (remembered)`, `withdrawn`, `expired`, `busy`, `disabled`, `quitting`. Values are cut at
200 characters; secrets are never in them.

## The old protocol on the same pipe

Before AG1 the pipe carried JSON arrays: `["show"]` (the second start brings the window forward), `["quit"]` and `["cmd", <module>, <verb>,
args...]` (`Rigbay.App.exe <module> <verb>` forwards to the running app). The server tells them apart by the first character (`[` or `{`).

`["cmd", ...]` and `["quit"]` are now accepted **only from a caller whose token is High integrity or above** (an elevated process), checked by
impersonating the caller, never by its process id. A normal program gets exit 2 "use rigbay.exe: changes from other programs need the
owner's approval" and the log gets a line `old pipe request 'cmd <module> <verb>' refused: the caller runs at medium integrity (...)` (the
arguments stay out of the log). `["show"]` stays open to every process of the user. The callers that use the old path are all elevated:
`Rigbay.App.exe <module> <verb>` and `--uninstall-cleanup` (the exe asks for administrator), the install and uninstall scripts (they run
those), and the self-test. Before this change any process of the user could quit Rigbay and run every read-only verb, including ones that
change module state (`watch pause`, `plans revoke`, `plans undo <run>`); see AG-DESIGN section 7.

## Test instances

Never point a test at the owner's running Rigbay. Give the test instance its own pipe:

```
Rigbay.App.exe --allow-multi --data <scratch> --modules <scratch modules> --pipe-suffix t1
rigbay --pipe-suffix t1 status              (or set RIGBAY_PIPE_SUFFIX=t1)
rigbay --pipe-suffix t1 app start --app-args "--data <scratch> --modules <scratch modules>"
rigbay --pipe-suffix t1 mcp                  the MCP server for that instance
```

A suffix is 1 to 32 letters, digits, `_` or `-`. With `--allow-multi` and no suffix the instance has no pipe at all. `app start` with a
suffix never uses the "Start with Windows" task; `--app-args` is accepted only with a suffix. `settings set start_with_windows` acts on the
real task named `Rigbay` unless the test instance runs with `--task-name`.

The self-test (`--selftest`) runs 12 agent checks over the instance's own pipe when it has a suffix (or is the only instance), and skips
them otherwise.

## Measured

`describe` with the rows of every module took 8 to 12 ms inside the app on the demo set (11 modules, 21 KB reply, about 150 ms for
`rigbay describe --json` end to end). Rows therefore stay in `describe`; `describe <module>` narrows it to one module.

## Verified, and what is not

Verified (2026-12-08): Core unit tests of the service and the pipe (approval, pending, wait, cancel, busy, denial memory, conflicts, change
sets, the scope rules, secrets, limits, the ACL, remote clients refused over the SMB loopback, the old path with a real medium-integrity
token); `rigbay.exe` tests against a fake pipe server; the in-app self-test; a live run against an elevated test instance with the demo
modules: every read op, a change approved and one denied by pressing the dialog's buttons through UI Automation, `pending` then `wait`,
the denial memory, "Allow agents" switched off and on in the Settings page, a settings change, `app quit`, `app start` with a suffix, the
old `cmd` and `quit` refused from a normal PowerShell and `show` accepted, `Rigbay.App.exe demo-fan status` forwarded from an elevated
process.

Not verified: the notification when the window cannot come forward (the window was in front in every run); a real module's change through
this layer (only demo modules were written); `modules install/update/remove` against the real registry; `app restart`; `--uninstall-cleanup`
and the install scripts against the new pipe (they are elevated, which the self-test's forwarded command shows for the same code path);
Narrator on the dialog.

MCP and packaging, verified (2026-12-08): `Rigbay.Cli.Tests` drives the server in process and as the real `rigbay.exe` process: both handshakes,
`tools/list` against the op catalog and against the real `describe` of a Core service on a real pipe, reads, approved, denied (and remembered),
pending then `wait`, `busy`, `disabled`, `failed`, `not_running`, malformed and oversized input, a 900 KB reply, concurrency and cancellation,
protocol-only stdout. A live run against an elevated test instance (`--allow-multi`, scratch `--data`, `--pipe-suffix`, demo modules) with a
JSON-RPC client of its own over `rigbay.exe --pipe-suffix <x> mcp`: `initialize`, `tools/list` (34 tools, one per op of `describe`), `status`,
`page_get`, a `page_set` approved and one denied by pressing the dialog through UI Automation (the dialog named `rigbay.exe`, the row and
`2 -> 5`), the identical denied request refused at once, `pending` then `wait` while the owner approved, the audit lines, `server/discover` and a
stateless 2026-07-28 call, `app_quit` approved, then `not_running` with the `app_start` hint, and exit 0 when stdin closed. `package-app.ps1`
on the branch: all checks, including `rigbay.exe --help` from the extracted folder without UAC; `rigbay.exe` came out byte-equal from two
folders. `tools\test-installer.ps1` on that zip: 36 of 36 elevated (`-NoRunningInstance`) and 6 of 6 non-elevated, `-AddToPath` on a scratch
key only.

Not verified: a real MCP client (Claude Code or another) connected to `rigbay mcp`; nothing was registered in any agent's configuration.
`-AddToPath` against a real user's `Environment` key, the `WM_SETTINGCHANGE` broadcast and a new terminal finding `rigbay` on the PATH (only the
scratch key was used). `app_start` through MCP, and `modules_*` through MCP against the real registry. The installer test's two running-instance
steps (skipped with `-NoRunningInstance` because the owner's Rigbay was running).
