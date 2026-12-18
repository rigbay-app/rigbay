# Game streaming 0.1.2: the virtual display follows Sunshine (design)

Status: approved by the coordinator on 2026-12-18 with the changes below (decision 6 changed; A, B and C added). Built in 0.1.2.

## The problem

A virtual display driver (an IddCx driver such as "Virtual Display Driver" by VirtualDrivers/MTT, device `ROOT\DISPLAY\0000`, class `Display`)
is enabled all the time, so Windows treats its monitor as always connected. When Windows meets a combination of monitors it has not seen
(a lid opened, a monitor plugged in), it extends the desktop to every connected monitor, the virtual one included. Sunshine is not the cause:
it only changes the layout when a stream starts and reverts it when the stream ends.

Sunshine's `display_device::configure_display` runs before `proc::proc.execute` (`src/nvhttp.cpp` launch, `src/process.cpp`, tag
v2026.914.233613), and `execute` is where the prep commands run. A prep command that enables the device is too late. So the device follows the
**service**, not the stream.

## What the owner sees

A new group **Virtual display** under the service group:

| Row | Kind | What |
| --- | --- | --- |
| Virtual display for streaming | choice | Every **present** device of class Display whose instance ID starts with `ROOT\`, shown as "name (instance ID)", plus **None** (default). A stored device that is gone stays listed as "(not found)". Choosing changes nothing on the machine; choosing another device ends the approval. |
| Turn it on and off with Sunshine and keep it off the desktop while nobody streams | switch, no host effect (the module asks, as power-rules does) | Disabled while the choice is None. Its line says where the rule stands: off; on; approval ended (device changed); paused (gave up, see below); needs a Windows restart; Rigbay cannot see streams at this log level, so it only turns the device on and off. |
| Virtual display now | value | Enabled and on the desktop / enabled, not on the desktop / disabled / not found / has a problem (code n). Read at every poll. |
| Info (warning) | info, open only when it applies | "The virtual display is the only display (or the main one) and nobody streams. Sunshine still holds it: an app is still open. Use **Force close the running app** below." |

`rigbay sunshine status` gets one line: the device, its state, and the rule (off, on, paused, needs restart).

## Approval

- Turning the switch on asks once through `host.Approval.ConfirmAsync`, effect `effect.vdd-rule` (`SystemSetting`), with the exact
  detail: the device name and instance ID and the three actions (turn it on before Sunshine starts, turn it off after Sunshine stops, take it off
  the desktop while Sunshine runs and nobody streams). No answer or no = the switch goes back off. If the choice changed while the question was
  open, the answer counts for nothing (as power-rules).
- What is approved is `RuleText = "sunshine-vdd/1|device:<INSTANCE ID upper case>|enable-before-start|disable-after-stop|detach-while-idle"`.
  The `/1` is the version of the rule text: when a later module version changes what the rule does, it bumps it and every approval ends.
- **Stored sealed, not as a plain hash.** Settings get `VddDevice` (the choice), `VddFollow` (the switch) and `VddApproval`: the SHA-256 of the
  rule text sealed with DPAPI (current user, module entropy `Rigbay.Sunshine.vdd-approval.v1`, no UI), base64. `IsApproved()` unseals and
  compares on every use. A hand-edited `settings.json` (a copied hash, another device, garbage) never counts: power-rules' plain hash can be
  computed by anyone who reads the source. Honest limit: a program that runs as the owner can call DPAPI too; the allow-list below is the
  real boundary.
- After the approval the module acts on its own and logs every action (`vdd: enabled ROOT\DISPLAY\0000 (Sunshine started outside Rigbay)`).
  A notification only for taking the display off the desktop (the owner sees windows move), a failure, a pause and a restart request.
- Turning the switch off, choosing None or choosing another device ends the approval. As the last act of the old approval the module
  **enables the old device again if the rule disabled it** in this Windows session (that is its state at rest and after a restart, and
  power-rules also puts back what it changed); a device that is already enabled is left alone, one the owner disabled is left alone. The
  enable is logged, and a restart-required answer is shown.
- Turning Sunshine on or off still asks as today. While the rule is approved the page switch uses `effect.page-toggle-vdd` /
  `effect.page-toggle-streaming-vdd` (the page is rebuilt when the approval changes) and tray, hotkey and verbs add the device to the detail
  text. The verbs keep their effect keys (`effect.verb-on/off`, whose texts now mention the rule), so an agent's approved `verbs run` still
  answers the module's question (docs/AGENT.md, same effect text).

## Allow-list

Only a device that is present, of class GUID `{4d36e968-e325-11ce-bfc1-08002be10318}` (Display), with an instance ID starting with `ROOT\`
**and** the status flag `DN_ROOT_ENUMERATED`, may be listed, chosen or touched. Never `PCI\` (the RTX and the Intel UHD are real GPUs). The check
runs in one pure function (`VddPolicy.Allows`) on a fresh read right before every enable and disable; the native layer refuses an ID that does
not start with `ROOT\` before it calls anything. The device's display paths are found by their **adapter**: `DisplayConfigGetDeviceInfo`
(`GET_ADAPTER_NAME`) gives `\\?\ROOT#DISPLAY#0000#{5b45201d-...}`, which is the instance ID (read on the owner's PC: the "VDD by MTT" target
belongs to that adapter; the panel and the LG belong to `PCI\VEN_8086` and `PCI\VEN_10DE`). No match by monitor name.

## Enable and disable: `CM_Disable_DevNode` / `CM_Enable_DevNode`

- `CM_Locate_DevNodeW(id, NORMAL)`, then `CM_Disable_DevNode(dn, CM_DISABLE_UI_NOT_OK)` (polite: the driver may refuse) or
  `CM_Enable_DevNode(dn, 0)`. Never `CM_DISABLE_ABSOLUTE`, `CM_DISABLE_HARDWARE`, `CM_DISABLE_PERSIST` (a hygiene test scans for them).
- **Not persistent, on purpose.** Without `CM_DISABLE_PERSIST` a disable lasts until Windows restarts (documented). The device's state at rest
  stays "enabled", as it was installed. At boot Sunshine (start type Automatic) finds the device enabled, which a stream before logon needs;
  Rigbay puts it right at its first poll when Sunshine is off. Nothing is left behind: when Rigbay or the rule is gone, a restart gives the
  device back as it was.
- Why not SetupDi `DIF_PROPERTYCHANGE`: it is always persistent (Device Manager's switch) and runs the class installer; whether
  `CM_Enable_DevNode` clears a persistent disable is not documented. Why not `pnputil`: a process, locale-dependent text, always persistent.
- Answers: `CR_SUCCESS` then the status is read back (`CM_Get_DevNode_Status`): enable waits up to 10 s for `DN_STARTED`, disable expects
  problem `CM_PROB_DISABLED`. `CR_REMOVE_VETOED` / `CR_NOT_DISABLEABLE` = refused (line, log). **A restart is required** when the status shows
  `DN_NEED_RESTART` or problem `CM_PROB_NEED_RESTART`: the module stops acting on the device until Windows restarts (keyed on the boot time),
  says so on the line and in one notification, and never loops. Timing: a disable returns when the device is stopped (well under a second for
  an IddCx driver); an enable returns before the device has started, hence the wait.

## Sunshine's display hold (from the log)

Sunshine 2026.914 writes `Display device configuration applied successfully.` (`src/display_device.cpp`) when it has changed the layout
for a stream. A **successful revert writes no line of its own**: libdisplaydevice 6e9722f (`src/windows/settings_manager_revert.cpp`)
logs `Trying to revert applied display device settings. API is available: true` and then returns Ok silently; only a failure logs
(an error line, then `Failed to revert display device configuration (will retry once devices are added or removed)` in Sunshine).
So `DisplayHoldTracker` reads these lines:

| Line | Hold |
| --- | --- |
| `Sunshine version:` (a new process; a state left from before is reverted at start and logs "Trying to revert") | free |
| `Display device configuration applied successfully.` / `... API is temporarily unavailable. Will retry.` | held |
| `Trying to revert applied display device settings. API is available: true` | revert tried (still held) |
| `... API is available: false`, `Failed to revert display device configuration`, a revert error line (whatever the state before) | held |
| a tried revert with no failure line within 10 s (by the time the module read the line) | free |
| a log that restarted without its first line, an unreadable log, a log level that hides info lines | unknown |

The module never takes the display off the desktop while the hold is **held, tried or unknown**, and it reads the log tail again right
before the call (not only the poll's read). With `ensure_active` or `ensure_primary` the virtual display is an extra, non-primary display
from the launch on, before `CLIENT CONNECTED` is written; the hold covers that gap.

## Order

- **Turning on** (page, tray, hotkey, verb): re-check the device, enable it, wait for it to start, then start the service. If the device cannot
  be enabled, the service is still started (the owner asked for Sunshine) and a warning says why streams to the virtual display will fail.
- **Turning off**: stop the service (Sunshine ends its app and reverts its display settings), then disable the device. Before the disable the
  layout is read: if no other display target is connected, nothing is disabled (that would leave no picture) and the line says so. If the
  virtual display is still the only *active* one but a real monitor is connected, the disable goes ahead: Windows then lights the real monitors
  with their saved layout, which is the way back from the 12-08 case.
- **Never** enable or disable while a stream runs (the poll waits for it to end).

## Outside Rigbay

One function, `ReconcileDeviceAsync`, runs at every service poll (15 s, 2 s while the page is open) under the approved rule:

| Service | Device | Action |
| --- | --- | --- |
| Running (started at boot, services.msc, another tool) | disabled | enable (log: "started outside Rigbay") |
| Stopped | enabled | disable (same checks as Turning off) |
| StartPending / StopPending | any | nothing this tick |
| any | not found / not allowed | nothing; the line says so |

A client that launches within the seconds between an outside start and the next poll gets Sunshine's own "display not found" error and can
retry. Failed enables and disables have a pause of the same size as below (3 in 10 minutes), so a refusing driver is not hammered; it ends
when the switch is turned off and on or Rigbay restarts. A "restart required" answer stops every device change until Windows restarts.

## Taking the virtual display off the desktop

- **Noticed by** a hidden top-level window on its own thread that receives `WM_DISPLAYCHANGE` (a message-only window does not get broadcasts),
  debounced 3 s, plus a check at every service poll as a fallback. Neither runs unless the rule is approved and Sunshine runs. Separate code
  from power-rules' `WindowsPanel`; same style (byte buffers with named offsets, or the structs of the coordinator's `detach-vdd.ps1`).
- **Acts only when all hold**, checked on a fresh `QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS)` read: Sunshine runs; the log has been read once
  and shows streams (not `_logHidden`); `sunshine.streaming` is 0; the display hold is free (above); the module has been idle for
  `dd_config_revert_delay` (read from `sunshine.conf`, Sunshine's default 3 s) + 10 s, counted from the latest of: the last stream's end,
  Sunshine's start (no stream since then counts as idle) and the module's own enable of the device; Rigbay started at least 30 s ago (a
  fixed delay that ends, so it never blocks for good); at least one active path belongs to the device; at least one active path does
  **not**; the primary (source at 0,0) is not the device's. A check that is blocked only by one of these delays sets a one-shot timer for
  the moment it ends.
- **Right after the module enables the device** (Sunshine started), Windows may put it on the desktop at once for a combination of monitors it
  has not seen: the bug the owner hit. That goes through exactly these rules: the display change (or the next poll) arms a check, the
  grace counts from the enable, and the display is taken off when it ends.
  When the device is the only display or the primary, nothing is done and the warning row points at Force close.
- **The new layout** (pure `LayoutPlanner`, tested on fakes): the active paths minus the device's; modes not used any more dropped and indices
  remapped; the primary keeps (0,0); the other sources go to its right in their current left-to-right order, top edges at 0 (a stacked layout
  becomes a row: the trade-off of the rule the brief asked for). Refresh rates and resolutions are the current target modes, untouched; no
  `ChangeDisplaySettingsEx` anywhere.
- **The call**: `SetDisplayConfig(..., SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_ALLOW_CHANGES | SDC_VALIDATE)` first, then the same with
  `SDC_APPLY | SDC_SAVE_TO_DATABASE` (as Settings "Disconnect this display", and as the coordinator's fix), then read back. Never
  `SDC_TOPOLOGY_*`, `SDC_FORCE_MODE_ENUMERATION` or `SDC_RESET` (hygiene test).
- **Not fighting the owner**: each apply (and each failed one) is an attempt. A third attempt within 10 minutes pauses the rule: nothing more is
  taken off the desktop, the line says "The virtual display came back 3 times in 10 minutes; Rigbay stopped taking it off", one notification.
  The pause ends when Sunshine is turned off (the device is disabled anyway), the switch is turned off and on (asks again) or Rigbay restarts.

## Rigbay starting

`Initialize` writes nothing (Rigbay rule). The first poll runs right after it, as today: it reads the log tail (streams and the hold known
when the log starts with Sunshine's first line), then `ReconcileDeviceAsync` may enable or disable the device. Taking the display off the desktop
waits the 30 s start grace. Not approved (or a
hand-edited file) = nothing is touched, the switch shows off.

## Manifest and update

`requires.services` gets two entries (each under 200 characters):
- "Software display device you choose (class Display, ROOT\\ only, never a graphics card): turned on and off with SunshineService, only after you approve the rule"
- "Windows display layout: the chosen virtual display taken off the desktop while nobody streams (saved by Windows, no refresh-rate change), only after you approve the rule"

The registry entry for 0.1.2 declares the same. `RegistryDeclares.Covers` compares the entries as written, so 0.1.2 declares more than
0.1.0 and 0.1.1: the Modules page and `modules_update` show what it asks before the download, and the swap **turns the module off and forgets
it as accepted** (docs/INSTALL.md, update). The owner turns it on again and sees the declarations in the turn-on dialog. The rule itself starts
off in 0.1.2 (no device chosen), so nothing acts before the owner chooses and approves.

## CLI and MCP

The status verb shows the device and the rule. The switch and the choice are normal page rows: `page_set` on the switch opens the agent dialog,
then the module's own question with the device and the three actions (a question asked after the action returned goes to the normal dialog,
docs/AGENT.md), so the owner always sees the exact device. No new verb.

## Ports and tests

New ports in `Sun/Contracts.cs`: `IDeviceControl` (list software display devices, read one, enable, disable; results with the `CR_` code and a
restart flag), `IDisplayLayout` (read active and connected paths with adapter instance ID, source position and size, primary; validate and
apply a plan), `IDisplayEvents` (changed), `IApprovalSeal` (seal, unseal). The real ones live in `Sun/DeviceNative.cs`, `Sun/DisplayNative.cs` and
`Sun/Native.cs` (the seal), built only in `Dependencies.Real()`. Tests (fakes): allow-list refuses `PCI\...`, a `ROOT\` device of another class, a device without
`DN_ROOT_ENUMERATED`; approval (approve, decline, no answer, change of device ends it, hand-edited approval / another device's seal / garbage,
rule-text version bump); order (enable then start; stop then disable; a failed enable still starts; turning off with no other display
connected disables nothing); reconcile (started outside, stopped outside, pending states, streaming waits); off the desktop (refused while
streaming, when only display, when primary, before revert delay + grace, before the start grace, when the log hides streams; the plan keeps
the primary and packs the others in order and drops unused modes; validate before apply; pause after 3 in 10 minutes and its end); a
restart-required answer stops further tries; the status line; the language keys in en and vi; hygiene (no `CM_DISABLE_PERSIST`/`ABSOLUTE`/
`HARDWARE`, no `ChangeDisplaySettings`, no `SDC_TOPOLOGY_*`, device and layout calls in the native layer only, the native allow-list).

## Review of the first implementation (2026-12-19)

The review of 3720711 (an independent reviewer and the coordinator) found these; each has a test in `VddReviewTests.cs`, and each test was
seen to fail with its fix undone.

1. **A stale answer.** The on/off question can stay open for minutes (tray, hotkey, verb, MCP). The device to act on was read before the
   question and not after. Now `RequestChangeAsync` takes `_vddGate` and checks again that the rule is approved for the same device; if not,
   Sunshine is started or stopped and the device is left alone. The poll (`VddTickAsync`) also reads the approval and the choice inside the gate.
   Ending the rule and choosing another device hold the gate, so neither can change while a device call runs.
2. **The record names its device.** `VddDisabledBoot` now comes with `VddDisabledDevice`, written right after Windows accepts the disable.
   The end of the rule enables only that device. A record of another Windows session is dropped; a device that is gone keeps its record.
3. **Nothing after Shutdown.** The timer's poll is tracked, so Shutdown waits for it. Every device and layout call goes through
   `SafeDeviceCall` / `SafeLayoutCall`. These take `_vddCallLock`, check `_stopping` inside it, then call. A disable Windows accepted is
   recorded inside the same lock. `ShutdownVdd` waits for the lock (15 s at most), so no call is in flight when it returns.
   This uses a lock for the native call only, not `_vddGate`: the gate is also held across the service's 30 s wait, and Shutdown should not
   wait that long. The display listener and the check timer are made and dropped under `_vddTimerGate` with the same `_stopping` check.
   A cancelled wait for the device's state still records a disable that Windows accepted.
4. **A refused disable is said once.** The reason is kept: the warning is logged when the reason changes, and the refusal goes on quietly
   at every poll. A successful disable, Sunshine running, an approval and the end of the rule clear it.
5. **An adapter Windows does not name.** When `GET_ADAPTER_NAME` fails the adapter is `""`. It might be the virtual display's own adapter, so
   `LayoutRead.HasUnknown` makes `OthersConnected` false (no disable). The planner answers `Unreadable` (no detach). The line says that
   Windows did not name every display adapter.
6. **Restart required for the whole Windows session.** `VddRestartBoot` keeps the boot time of the answer; Initialize reads it, so a Rigbay
   restart does not try or notify again before Windows restarts.
7. **A stale yes to the rule.** `_vddGeneration` goes up at every change of the switch or the choice. A yes counts only if the generation is
   still the one of its question. The check and the save run under `_vddGate`.

## Not verified until the owner's live check

The real enable and disable of the device (timing, no restart needed), `WM_DISPLAYCHANGE` arriving when Windows extends the desktop, the
apply on the real three-monitor case, and the boot path (non-persistent disable comes back enabled).
