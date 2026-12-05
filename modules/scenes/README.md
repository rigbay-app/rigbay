# Game scenes (Rigbay module)

When a game you chose runs, or a reading on the metrics bus holds (for example "game streaming is on"), Rigbay runs commands of other modules for you, and puts things back when it ends.
A scene is what starts it (a game, or several programs, or a reading) plus an ordered list of steps; a step is one command of another module with its exact arguments (`xtu apply Gaming`, `steam-bypass on`,
`recorder start`) and how it is undone.

Module id `scenes`, group power, .NET 8, host API `>=0.1.4 <0.2` (it uses `IHostServices.Verbs`, `VerbPlan` and `CommandInfo`). Version 0.1.1 (pre-release; 0.1.0 was the first release), needs Rigbay 0.1.5 or newer.

## The approval model, in plain words

A scene writes to your machine with nobody at the window, so it never starts on its own authority.

1. **You approve each scene once.** Switching a scene on (or pressing *Approve*) opens one question from Rigbay itself, not from this module. It lists every
   step: the command, what the module says it changes, the exact values when the module can say them, and how the step is undone.
2. **Rigbay stores what you approved** (a hash of the scene's steps, the version of every module they call, the arguments and the undo) in an admin-only
   folder. The host runs a scene only when what it is asked to run now is exactly what you approved. This module cannot add, change or reorder a step.
3. **Every run shows a notification**, from Rigbay (not from this module, so it cannot skip it), when the steps run and when they are put back.
4. **Editing a scene asks again.** A new step, a changed argument or undo, a different program, a different trigger (programs or reading) or, for a reading, a different metric, comparison or value, or an update of a module the scene calls (the host sees that) ends
   the approval. The scene then waits, says *Needs your approval* and stops polling. A rename does not ask again.
5. **You can revoke at any time:** the *Revoke approval* button, `rigbay plans revoke scenes/<scene id>`, or turning the module off. Undoing a run that is already open
   stays possible after a revoke (`rigbay plans undo <run>`).
6. **The modules keep their own limits.** A plan removes the dialog a module would ask, not the checks the module does (allow-lists, ranges, write latches).
   Today the other modules do not yet declare what their commands change, so for them the question says *the module did not say what the step changes* and
   *the module decides the exact values*. That is the honest state, and a reason to read the list before approving.

What approval does **not** protect against: a module that is malicious (modules run as administrator in the host anyway), and a scene you approved that you should not have.
The rate limit (6 starts of one scene per hour, 20 of all plans) is the guard against a game that crashes and restarts in a loop.

## How it works

* **Trigger.** While at least one scene is switched on *and* approved, or a run is open, Rigbay looks at the running programs **every 5 seconds**, by name
  (`Process.GetProcessesByName` for the programs of those scenes only; it never lists all processes while a scene waits). With nothing armed there is no timer and no read.
  The picker on the page lists programs that have a window, read when the page opens or on *Refresh list*, never by the poll.
  WMI process start/stop events were **not tried**: a poll is needed anyway to find a game that already runs when Rigbay starts and to adopt a run after a restart, and a
  read by name every 5 s costs nothing worth a second mechanism. The process source is one small interface (`IProcessSource`), so an event-based one can replace it.
* **Trigger: a reading.** Instead of programs a scene can start from any metric on the bus: its id (picked from the bus's catalogue, or typed for one nobody publishes yet), a comparison
  (*at or above*, *at or below*, *equals*) and a value. The scene is due to start while the condition holds and due to end when it has stopped holding for the 10 s grace, exactly like a game that stopped.
  The first use is `sunshine.streaming` (1 while a client streams from this PC, 0 otherwise) with *at or above 1*, but nothing here knows Sunshine.
  * The module asks for the reading with `SubscribeBackground` (never `Subscribe`, which would make every publisher poll fast), at the 5 s poll interval, **only while that scene is switched on
    and approved or has an open run**; otherwise the request is dropped. Scenes on the same reading share one request.
  * A value older than twice the interval (10 s), a withdrawn metric, or a metric nobody publishes is **no data**: it never starts a scene, and an open run ends after the grace like a "false"
    (the page says *No data from <metric>*). A publisher built before host API 0.1.4 ignores a background request and may not publish at all: its scene then waits for data.
  * The programs and the reading never mix in one scene; the process list is not read when only reading scenes are on.
* **Matching** (programs). The file name, case-insensitive (`game.exe`), or a full path (`D:\Games\game.exe`) that matches only that file. A bare name gets `.exe`. Relative paths,
  shares, `..` and anything that is not an `.exe` are refused.
* **Start.** The first look that finds a program of the scene calls `StartAsync(plan)`. The host checks the approval, rate limit and open runs, writes its journal, runs the steps in
  order (the first failure puts back the ones done) and notifies.
* **End.** When no program of the scene has run for **10 seconds** (so a launcher that restarts the game does not flap the machine), `EndAsync(run)` puts the steps back in reverse order.
* **Two scenes.** They start in the order of the page; the last started wins; they are put back in reverse order of starting. A scene whose game ended first waits (*Waiting for X to end first*)
  until the newer one is put back. A run whose undo failed does not hold the others up.
* **Rigbay restarted while a reading scene runs.** The run is adopted when the condition still holds at the **first fresh value** within 30 s of the start, else it is ended (also when no fresh value
  comes within 30 s: an old value left in the bus is never believed). Nothing is asked for beyond that wait when the scene is not on.
* **Rigbay restarted while a game runs.** At start the module reads the host's open runs (the host never undoes by itself, it only tells you). A run whose game still runs is **adopted**
  (the scene goes on, ends with the game); a run whose game is gone, or whose scene was deleted, is ended; a run whose undo failed before is shown as *Could not put everything back*.
  The module waits up to 30 s for the modules the run needs to be up before it tries.
* **Turning the module off, or closing Rigbay,** puts back what an open scene changed (it waits up to 3.5 s; if it cannot, the host's journal keeps the run for the next start or `rigbay plans undo`).
* **The host's answers are shown and never retried in a loop.** `RateLimited`, `Changed`, `NeedsApproval`, `TooManyRuns`, a failed step: the scene says why and does not try again until the game
  has ended and started again. *Stop* while the game runs also holds the scene until the next start of the game. A failed undo is retried only when you press *Stop*.
* **Nothing else.** The module never starts, stops or changes a process, never calls a verb of another module on its own (no `InvokeAsync`), has no hotkey, tray item, metric, file access or registry access.

## The page

*Add a scene*, then one expander per scene: the switch is in its header, its state is the line under its name (*Off*, *Needs your approval*, *Waiting for game.exe*, *Running since 21:04 for game.exe*,
*Did not run: ...*). Inside: last run, name, *Starts when* (*A program runs* / *A reading holds*), then either the programs (a comma-separated list, or pick a running program) or the reading (pick one from the list, or type an id;
*Compared how*; *Value*; *Reading now*: the last value and its age, or *no data from ...*), the steps (each with a choice to move it up or down or remove it, and how it is undone),
the new-step editor (module, command with its description, usage, what it changes and whether it can report its own undo; arguments; *Put back by*: the value it had before / a command you write / nothing),
*Approve the scene*, *Run now* (a test: runs the steps once without the game), *Stop*, *Revoke approval*, *Delete the scene*.

Only commands that change something, or that did not say, are offered (a read-only command has nothing to approve). Choosing `steam-bypass on` suggests `steam-bypass off` as its undo; a command that
reports its own undo (`UndoVerb`) suggests *the value it had before*.

**No "browse" button.** The declarative page has no file picker; type or paste a full path in *Programs*.

A reading scene's line says *Waiting while Game streaming at or above 1* (the label is the catalogue's, else the id), *Running since 21:04, while ...*, *No data from ...*.

Command line (both read only): `rigbay scenes list` (one line per scene with its trigger: `programs: game.exe` or `while <reading> <comparison> <value>`), `rigbay scenes status` (the head, one line per scene with
its trigger and, for a reading scene, the reading now, then the open runs). Starting, stopping and approving are on the page only, because approval is a question to the person at the window.

## Files

| File | What |
| --- | --- |
| `Settings.cs` | the stored scenes (`ScenesSettings`); nothing in it can make a step run |
| `Readings.cs` | the reading side: `ReadingFeed` (the `SubscribeBackground` requests, the age test), `ReadingState`, the metric id normaliser |
| `Model.cs` | rules a scene must keep (the host's limits), program names, command lines, the plan and its fingerprint, the undo suggestion |
| `Ports.cs`, `Windows/WindowsProcesses.cs` | the process list (`IProcessSource`), the poll timer, the clock |
| `Runtime.cs` | the engine: approvals, poll, start, grace, end order, adoption after a restart, shutdown |
| `Page.cs`, `Commands.cs` | the page and `rigbay scenes list|status` |
| `lang/en.lang`, `lang/vi.lang` | English and Vietnamese |
| `tools/live-check.ps1`, `tools/live-check-reading.ps1` | the live checks described below (programs; reading). `tools/drive` is a TEST-ONLY publisher of one made-up reading for the second; it is never shipped |

## Verified

* **179 unit tests on fakes** (44 of them for the reading trigger, `ReadingTests.cs`) (`dotnet test modules\scenes\tests\Rigbay.Scenes.Tests`): a fake host with a fake plan engine (hash-checked approval, one open run per plan, four open at most, every
  outcome forcible), a fake process list, a fake clock and a fake timer. They cover: the poll exists only while a scene is on and approved or a run is open; start once; the grace (9 s is not
  enough, 10 s is); a launcher restart inside the grace; several programs; a full path; two scenes (order of start and end, the older one waits, a failed undo does not block); a restart with an open run
  (adopted, ended, deleted scene, undo failed before, waiting for modules); every refusal of the host (rate limit, changed, revoked elsewhere, too many runs, failed step, undo failed on start and on end, an
  open run found by surprise) shown and not retried; an edit asks again (a step, the programs, a hand edit of the settings file; a rename does not); approve, decline, revoke, run now, stop, switch off, delete; shutdown;
  hand-edited settings (bad or duplicate ids, nulls); the page in both languages; the editor; the two verbs; and hygiene scans of the source (no registry, file, process start/kill, network, native call, free
  verb call; the manifest; the icons; both language files).
* **Strict LangCheck** on `lang\` (183 keys, en and vi).
* **Reading trigger, unit tests** (fake bus with values over time, a stale value, a withdrawn metric, no publisher): start while the reading holds and end after the 10 s grace; 1-0-1 inside the grace keeps one run;
  the three comparisons; no data (no publisher, older than twice the interval, withdrawn) never starts and ends an open run after the grace, with the page saying so; `SubscribeBackground` only (no `Subscribe`, no
  `Publish`), only while the scene is on and approved or has an open run, shared by scenes on one metric, dropped when it is switched off and at shutdown; a programs scene's fingerprint equals a copy of the old code's
  (also with reading fields set), an old settings file (no trigger fields) loads as a programs scene that is still armed; changing the metric, comparison, value or trigger asks again; mixed programs and reading scenes
  (end order, the older one waits); restart adoption both ways (first fresh value holds: adopted, also after a wait; does not hold, no value in 30 s, or only an old value in the bus: ended); the editor, the picker, bad
  input, both languages, `list` and `status`.
* **Reading trigger, live, in my own Rigbay instance** (`modules\scenes\tools\live-check-reading.ps1`, 2026-12-05: own `--data`, `--allow-multi`, `demo-plan-target` as the step, and `scenes-drive`, a TEST-ONLY publisher
  of `scenes-drive.streaming` that a file drives; it publishes only while something asks, like a 0.1.4 publisher, and logged 30 background-demand lines and none for a fast one, so the module's request is a background one).
  Seen in the log and in the page shots: *No data* while nobody publishes (14 s, no start); 0 did not start; 1 started the two steps (host notice and tray balloon); 1-0 (4 s)-1 kept the same run; 0 for good put the steps
  back 19 s later (10 s grace plus the 5 s poll plus the value's own 5 s); 1 again started a new run, and when the publisher went silent the run was put back 27 s later (the value is "old" after 10 s, then the grace);
  Rigbay stopped while the scene ran and the reading still 1: the host announced the interrupted run and the module adopted it ("the reading still holds"), then ended it when the reading went 0; Rigbay stopped
  while it ran and the reading 0 at the next start: the run was ended at the first fresh value and not adopted. The page shows the trigger choice, the reading rows and *Reading now* (`1 (read 5 s ago)`).
  Shots: dark theme, 1240 px, the window's own render (`--shot-mode rtb`).
* **Live, in my own Rigbay instance** (`modules\scenes\tools\live-check.ps1 -Restart`: own `--data`, `--allow-multi`, the demo module `demo-plan-target` that changes a number in its own memory, and `scenesgame.exe`,
  a copy of `ping.exe` under its own name, as the game): the page shows *Needs your approval*; *Approve* opens the host's plan question (answered by the test harness) and it is stored; when the game starts the
  steps run (`set 5`, `mark on`), the host logs one notification and the tray balloon; when the game ends the steps are put back in reverse (`mark off`, then `set` with the value recorded before) about 15 to 20 s later
  (grace plus poll), with a second notification; and with Rigbay stopped and started again while the game ran, the host announced the interrupted run, the module adopted it and ended it when the game ended.
  Shots of the page: dark theme, 1240 px, the window's own render.

## Not verified

* **A real module's verb.** No XTU, Steam, tunnel, recorder or PredatorSense command was ever run by a scene, in a test or live (a rule of the task). The first real scene needs its own gate.
* **A real game**: launchers that re-spawn the game, anti-cheat that hides a process, a game that runs under another user, or a game whose path Windows will not tell (a path entry then never matches).
* **The plan question was answered by the harness, not clicked**, and the tray balloon was counted in the log (`Windows displayed it`), not seen on a screen.
* The poll's CPU cost over hours (it reads a few process names every 5 s; not measured), and many scenes at once beyond the unit tests.
* Other widths, light theme, 150 % scaling and screen readers on the page (only dark at 1240 px was looked at). The move/remove choice next to a step is an action that springs back to *Keep*; it was not tried with a keyboard only.
* The Vietnamese text was written by the author of the module and not read by a native speaker.
* Turning the module off or closing Rigbay with a scene running was tested with fakes only, not live.
* WMI process events (see above).
* **A real `sunshine.streaming`.** The reading trigger was only tried with the test-only `scenes-drive` publisher and in unit tests, never with the Sunshine module or a real Moonlight stream, and never with a real writing
  verb (XTU, Steam bypass, tunnel, PredatorSense, power rules, Sunshine). The first real reading scene needs its own gate.
* **Publishers built before host API 0.1.4** (they ignore a background request and may publish nothing while nobody looks): a scene on such a reading waits with *No data*; not tried live.
* The reading picker lists the catalogue as of the last page build or page open; its drop-down was not opened in the live shots, so its entries were tested with the fake bus only.
  Vietnamese and light theme for the new rows were not looked at in the window. The page summary line does not distinguish programs from reading scenes ("waiting to start").
* The 30 s wait for a first fresh value after a restart was tested with a fake clock; live, the first value came in a few seconds.
