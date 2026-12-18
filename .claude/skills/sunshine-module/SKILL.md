---
name: sunshine-module
description: Working knowledge of the Rigbay Game streaming module (modules/sunshine, id sunshine, group network, .NET 8, in process; turns the Sunshine host on and off through its Windows service SunshineService, a separate start-type switch, a Connect form whose password is sealed with DPAPI, Sunshine's own web interface on https://localhost:<port+1> pinned to its certificate for pairing, curated stream settings, apps, restart and force close; stream detection from Sunshine's log; the virtual display rule (a ROOT\ software display enabled with Sunshine, disabled after it, taken off the desktop while nobody streams, under one sealed approval); metrics sunshine.running, sunshine.streaming, sunshine.clients, sunshine.paired; rigbay sunshine status|on|off). Use it before reading or changing anything under modules/sunshine, when touching the approval flow, the web client, the credentials file, the log tail, a language key or a test, and before any live check with the real Sunshine. Saves re-deriving the layers, the safety rules and the traps below.
---

# Game streaming (Sunshine) module: codebase guide

Module id `sunshine`, group `network`, `modules/sunshine/src/Rigbay.Sunshine` (net8.0), tests in `modules/sunshine/tests/Rigbay.Sunshine.Tests`, version 0.1.2 (0.1.0 released 2026-12-05 and 0.1.1 on 2026-12-09 as pre-releases in `rigbay-app/module-sunshine`), host API `>=0.1.4 <0.2`.
Written against Sunshine 2026.914 (LizardByte, commit 63d35f7). This repository is PUBLIC: no real name, address, user name or password in code, tests, docs or shots (`example-user`, `example-phone`, `192.0.2.x`).

## Hard constraints (check before you write code)

- **Never, in any test or live run: stop, start or reconfigure the real `SunshineService`, change its start type, post to its web interface, restart it, pair, unpair or close an app.** The live check
  (`modules/sunshine/tools/live-check.ps1`, `LiveTests`) only reads: the service state, `sunshine.conf`, the certificate file, the log tail and one unauthenticated GET. If a step needs the owner,
  `csm gate open <task> "<exact call>" --options "approve,reject"`; the coordinator runs the owner-facing test.
- **Every change asks.** Page rows that change something carry a `HardwareEffect` (`EffectKind.SystemSetting`): the on/off switch (`effect.page-toggle`, `effect.page-toggle-streaming` while a stream runs; the page is rebuilt
  when a stream starts or ends), the start-type switch, each paired-device switch; unpair buttons carry a `ConfirmKey`. Tray, hotkey and verbs ask in `RequestChangeAsync` through `host.Approval.ConfirmAsync`, saying that off ends a
  stream. Settings save, app save and delete, restart and force close ask in the module (`AskAsync`, effect keys `effect.save-settings`, `effect.save-app`, `effect.delete-app`, `effect.restart`, `effect.close-app`) with the exact
  changes as a `Text.Literal` ("encoder: auto -> nvenc", commands in plain text). Pairing (PIN plus name) is the owner's explicit act and asks nothing more; there is **no pair verb** (a test checks).
  When the host cannot ask, the answer is no.
- **The password.** Typed in `ConnectForm` (a masked `PasswordBox`, built by reflection from the host's WinUI types because the module references no UI framework; the page model has no password row). The box is emptied before
  anything else runs. `ConnectAsync` verifies with one authenticated read (`VerifyAsync`), then `DpapiCredentialStore.Save`: `CryptProtectData`, current user, module entropy `Rigbay.Sunshine.credentials.v1`, UI forbidden, file
  `credentials.dat` in the module's data folder (temp file then move). Never in settings (`SunshineSettings` has one property, a test checks), the log, a toast, a note, a fixture or a shot. `.Password` is read only in `WebClient.cs`
  and `Native.cs` (a test checks); no log line mentions it. "Forget" deletes the file and everything read with it.
- **Requests only to `https://localhost:<web port>`, and only when the server shows Sunshine's own certificate.** The web port is stream port + 1 (`port` in `sunshine.conf`, default 47989). `SunshineWebClient` refuses any
  other base URI in its constructor, pins the raw certificate to the PEM named by `cert` in `sunshine.conf` (default `credentials\cacert.pem`, the PUBLIC certificate) in `RemoteCertificateValidationCallback`, uses no proxy and
  follows no redirect. A wrong certificate ends the connection before one byte of the request (and the password) is sent. HTTP is made nowhere else (a test checks).
- **Never read `sunshine_state.json` or `credentials\cakey.pem`.** The code does not even name them (a test greps for `sunshine_state`, `cakey`, `PRIVATE KEY`). It reads `sunshine.conf`, the certificate file and `sunshine.log`
  (opened `FileShare.ReadWrite | Delete`, read only).
- **The service is touched in `Native.cs` only** (`ServiceControl`: SCM connect, query status and config, start, stop, change start type), asked for by `ServiceManager` and the start-type switch. Nothing else calls `Start`/`Stop`.
- **Rigbay rules** (`docs/ABSTRACTIONS.md` section 12): constructor does nothing (real dependencies are made in `Probe`), `Probe` is read only, `Initialize` writes nothing, catch everything on timer and `Task.Run` threads
  (`ConnectForm.OnClick` too: an exception in a raw UI callback ends the process), all text is a language key, `Shutdown` never changes the service.
- **The virtual display rule (0.1.2, design `modules/sunshine/docs/VDD-DESIGN.md`, approved by the coordinator 2026-12-18).** Acts only under `IsVddApproved()`: `VddFollow` true AND `VddApproval` unseals
  (DPAPI, entropy `Rigbay.Sunshine.vdd-approval.v1`) to `VddRule.Hash(VddDevice)` (SHA-256 of `sunshine-vdd/1|device:<ID upper>|enable-before-start|disable-after-stop|detach-while-idle`). Bump `VddRule.Version`
  when what the rule does changes: every old approval ends. Every device change re-reads the device and checks `VddPolicy.Allows` (class Display GUID `4d36e968-...`, `ROOT\<enum>\<instance>`, `DN_ROOT_ENUMERATED`);
  `DeviceControl.Act` checks it again in the native layer. Disable is `CM_Disable_DevNode(dn, CM_DISABLE_UI_NOT_OK)` only, **never persistent** (a hygiene test forbids `CM_DISABLE_PERSIST`, `ABSOLUTE`, `HARDWARE`).
  The layout change is `SetDisplayConfig(USE_SUPPLIED | ALLOW_CHANGES | VALIDATE)` then `APPLY | SAVE_TO_DATABASE`, with the device's paths dropped (`LayoutPlanner`); no `ChangeDisplaySettings`, no topology
  flags, no `FORCE_MODE_ENUMERATION` (tests). Never detach while streaming, while Sunshine holds the display (`DisplayHoldTracker`), when the hold is unknown, when it is the only or the primary display,
  before revert delay + 10 s and Rigbay's 30 s; the log is read again right before the call. Ending the rule re-enables only the device `VddDisabledDevice` names, when `VddDisabledBoot` is this boot.
  Every device and layout call goes through `SafeDeviceCall` / `SafeLayoutCall` (`_vddCallLock`, `_stopping` checked inside it; the disable record is written inside it); `ShutdownVdd` waits for that lock.
  Approval and choice are re-read inside `_vddGate` before acting (the on/off path and the poll); an answer to an older question (`_vddGeneration`) counts for nothing. An adapter with an empty instance ID
  (`GET_ADAPTER_NAME` failed) makes the read `HasUnknown`: no disable, no detach.
  **Never in a test or a live run**: enable or disable the real device, or call `SetDisplayConfig`; the live fact only lists, finds and reads the layout.
- **Manifest limits**: `requires` entries 1 to 200 characters, description up to 200, name up to 60, JSON backslashes doubled. The manifest description equals `module.sunshine.description` in `en.lang` (a test checks).

## Layers

- `Sun/Contracts.cs`: the interfaces everything is faked through (`IServiceControl`, `IFiles`, `ICredentialStore`, `ISunshineApi`, `ILogTail`, `IClock`) and the result types (`ApiResult<T>`, `ApiStatus`).
- `Sun/Install.cs`: `SunshineFlavour` (the only place with `SunshineService` and `sunshine.exe`), `ConfParser`, `InstallProbe` (install folder from the service image path, config folder, `port`, `cert`, `log_path`,
  `min_log_level`; defaults when a key is missing; a relative path is relative to the config folder).
- `Sun/Streams.cs`: `StreamTracker` (lines `Info: CLIENT CONNECTED`, `CLIENT DISCONNECTED`, `<addr>: Ping Timeout`, `Sunshine version:` which resets) and `FileLogTail` (new complete lines only, restart or rotation
  detected by the first 64 bytes or a shorter file, first read takes at most the newest 2 MiB).
- `Sun/ServiceManager.cs`: one change at a time, waits up to 30 s through `IClock.Delay`, `ChangeStatus`. Win32 1058 = start type disabled, 1062 = not started.
- `Sun/WebClient.cs`: Basic auth on every request (Sunshine has no session), no `Origin` or `Referer` so its CSRF check passes (if it ever answers "CSRF" the client fetches `api/csrf-token` and repeats once),
  per-call timeouts, no body is ever logged, a restart that gets no answer counts as a restart.
- `Sun/Settings.cs`: `CuratedSettings.All` (21 settings, key names and values checked against Sunshine's own `config.html` and `config.cpp`), `ConfigEdit.Merge` (post the FULL map, change only the keys changed).
  A new entry: check the key, the words written for on and off and the default in the installed `C:\Program Files\Sunshine\assets\web\assets\config-*.js` (the default map and the row) and `Checkbox-*.js`
  (a switch writes the same pair of words as the value it was given: the page default `disabled` makes it write `enabled`/`disabled`), and in `config.cpp` at tag `v2026.914.233613` (`bool_f`/`to_bool`, the
  default in the `video` struct). Fetch the source with `gh api -H "Accept: application/vnd.github.raw" "repos/LizardByte/Sunshine/contents/src/config.cpp?ref=63d35f7"`.
- Button answers: `SaveToAction(result, doneKey)` takes each button's own success key (`save.done` with the count, `restart.done`, `close-app.done`). Before 0.1.1 Force close said "Sunshine restarted.".
- `Sun/Vdd.cs` (pure, all tested): `VddPolicy` (the allow-list, adapter path to instance ID), `VddRule`, `DisplayHoldTracker`, `LayoutRead`/`ActivePath`/`ConnectedTarget`, `LayoutPlanner`, `AttemptWindow`.
- `Sun/DeviceNative.cs` (`DeviceControl`: cfgmgr32 list by class, find, enable, disable, CR codes to `DeviceActionStatus`), `Sun/DisplayNative.cs` (`DisplayLayout`: QueryDisplayConfig active + all paths, adapter
  names, `SetDisplayConfig`; `DisplayChangeWindow`: a hidden top-level window thread for `WM_DISPLAYCHANGE`), `Sun/Native.cs` (`Dpapi` helper shared by the credentials store and `DpapiApprovalSeal`).
- `SunshineModule*.cs` (partial class): `.cs` lifecycle, poll, metrics, texts; `.Service` tray, hotkey, `RequestChangeAsync` (under the rule: enable, start; stop, disable; holds `_vddGate`); `.Vdd` the rule (approval, reconcile,
  detach, texts, the one-shot check timer); `.Access` Connect, Forget, refresh; `.Devices`; `.Config`; `.Apps`; `.Commands`; `.Page`.
- `Dependencies.cs`: the one place that builds the real service control, files, credentials store, log tail, web client, device control, display layout, display events and approval seal (and `BootTime`). Tests build `Dependencies` with fakes (`AutoPoll = false`, then `PollOnceAsync`, `WhenIdleAsync`).

## Why the stream state comes from the log

Sunshine's web API has no field for it. `serverinfo` on the plain-HTTP stream port stays "busy" after a client leaves and is not the web port the module may use. The streams are UDP, so TCP shows nothing.
The log writes one line each time a client joins or leaves the control stream, at the default level `info`. When `min_log_level` hides them (`warning` and above) the module publishes NO `sunshine.streaming` or
`sunshine.clients` (a false 0 would be worse) and the page says so. `sunshine.streaming` is 1 while at least one client streams, otherwise 0, republished at every poll; under a demand the poll is at most 15 s,
so it is never older than twice its interval. The sibling screen-saver task relies on this.

## Facts and traps

- `api/config` GET returns every value as a string; POST drops empty values (so an empty string means "not set"). The answer holds `status`, `platform`, `version`: never post them back.
- `Row.Line` is NOT drawn by the host on a `CustomRow` (the doc says every row kind draws it; `RowRenderer.Custom` does not). The connection state is a `ValueRow` of its own (`row.access.header`).
- No "max clients" key exists in this version (the brief said "if the key exists"). AV1 availability is not in the web API, so the page cannot hide the AV1 choice.
- **A plain disconnect leaves the display changed** unless `dd_config_revert_on_disconnect` is on (page row "Put the display back when the last device disconnects", Display, a switch, default off, written
  `enabled`/`disabled`). In `stream.cpp` (end of a session) Sunshine reverts the display when the last session ends only if this flag is on or no app runs; a Moonlight disconnect without Quit leaves the app
  (for example "Desktop") running, so with the flag off the display stays as the stream set it (on 2026-12-08 a virtual display stayed the only display and the real monitor stayed dark for a day, until Force close).
  Closing the app (`proc.terminate`) always reverts. The revert waits `dd_config_revert_delay` first. Trade-off of the flag: a short drop in the connection switches the display back and forth. Sunshine's own page
  shows this switch only when `dd_configuration_option` is not `disabled`; Rigbay's page always shows it.
- An app edit covers name, command, working directory, image, the FIRST prepare command (do, undo, administrator) and the FIRST detached command; every other key and entry is kept as Sunshine sent it
  (the draft edits a clone of the app's JSON). The question labels (`command`, `prepare: do`) are English text. Apps are addressed by position; the list is read again and the name compared before a save or delete.
- Reading Sunshine's certificate file needs administrator rights (its `credentials` folder). Rigbay runs elevated; a normal shell cannot run the live facts (run them with `-Verb RunAs`, as `live-check.ps1` does).
- Property names in the page model are `HeaderKey`, `DescriptionKey`, `HelpKey` (not `Header`); `MetricDescriptor` has `LabelKey`.
- **Sunshine writes no line for a successful revert.** libdisplaydevice (`settings_manager_revert.cpp`) logs "Trying to revert applied display device settings. API is available: true" and returns quietly on success;
  failures log an error (and Sunshine's "Failed to revert display device configuration (will retry ...)"). So `RevertTried` turns `Free` after 10 s without a failure line. "applied successfully" and
  "API is temporarily unavailable" mean held; a failure line means held whatever came before; a log that is replaced or unreadable is unknown until Sunshine's first line ("Sunshine version:").
- With `dd_configuration_option` other than `ensure_only_display` the virtual display becomes an extra non-primary display at launch, before `CLIENT CONNECTED`: that is why the hold, not only the stream count, gates the detach.
- `WM_DISPLAYCHANGE` is a broadcast to top-level windows: a message-only window (`HWND_MESSAGE`, as power-rules uses for power events) does not get it. `DisplayChangeWindow` is a hidden `WS_POPUP` tool window; the hygiene
  test exempts its `_thread.Start(` from the "no `.Start(` outside the service layer" scan.
- The update from 0.1.1 declares two more `requires.services` entries, so `RegistryDeclares.Covers` fails and the host turns the module off after the swap; the owner turns it on again (docs/INSTALL.md).
- The settings file now has `NotifyStreaming`, `VddDevice`, `VddFollow`, `VddApproval` (the seal's base64), `VddDisabledBoot`, `VddDisabledDevice`, `VddRestartBoot` (a test lists them).
- Windows shells: a Bash heredoc collapses backslashes (write module.json, regexes and paths with the Edit or Write tool); python `'\t'` in a path becomes a tab (it did, in `Rigbay.sln`).

## Tests (361 plus 4 live facts that are skipped unless `RIGBAY_SUNSHINE_LIVE=1`)

`SunLayerTests` (probe, conf, tracker, log tail with a temp file including rotation, service manager, certificate pin, settings table), `WebClientTests` (a local HTTPS server with its own certificate: auth, CSRF,
wrong certificate refused with no request seen, 401, config round trip with unknown keys, pairing, unpair, apps), `CredentialStoreTests` (real DPAPI in a temp folder), `ModuleTests`, `AccessTests`, `HygieneTests`
(what the code can and cannot say, the manifest, icons, language files), `VddModelTests` (allow-list, rule text, hold tracker, planner, attempt window), `VddModuleTests` (approval, order, outside Rigbay,
rule end, detach, status, languages; fakes `FakeDevices`, `FakeLayout`, `FakeDisplayEvents`, `FakeSeal` with seal "sealed:<text>"), `VddReviewTests` (the review fixes: stale answers, the
record's device, nothing after Shutdown through the `OnFind`/`OnValidate`/`OnDisable` hooks, a refusal said once, unnamed adapters, restart required per session), `LiveTests` (the fourth fact reads the device list and the layout, needs no admin).
Language: `dotnet run --project src/Rigbay.LangCheck -- modules/sunshine/src/Rigbay.Sunshine/lang --module sunshine --source modules/sunshine/src/Rigbay.Sunshine --strict` (the three `form.*` keys are read into
locals before the XAML string so the checker sees the literals; the `set.*` and `choice.*` keys are built from `SettingDef` and match the family check).

## Live check

`tools\build.ps1 -SkipDemo`, `dotnet build modules\sunshine\src\Rigbay.Sunshine -c Release`, then `modules\sunshine\tools\live-check.ps1`: your own instance (`--allow-multi`, own `--data`, own `--modules`), the page and
`rigbay sunshine status`, shots of the instance's own window (`--shot-mode rtb`, never the real screen), the unit project's live facts elevated, a report whose first lines say whether the service state and start type
are unchanged. Stop only your own pid (`Stop-Process -Id`), never `stop-elevated.ps1` (it ends the owner's Rigbay too).
