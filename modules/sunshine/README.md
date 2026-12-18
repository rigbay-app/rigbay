# Game streaming (Sunshine)

Rigbay module `sunshine` (group `network`): turns the [Sunshine](https://docs.lizardbyte.dev/projects/sunshine/) game-streaming host on and off from Rigbay, from its page, the tray, a hotkey or the command line,
and shows whether a device is streaming. After you connect it with your Sunshine web user name and password it also pairs [Moonlight](https://moonlight-stream.org/) devices, edits the common stream settings and the app
list, restarts Sunshine and force-closes the running app. Written against Sunshine 2026.914.

- **Needs Sunshine installed as a service** (`SunshineService`, the Windows installer's default). If it is not there, the module says so and offers nothing. The install folder is read from the service; the web port is the
  stream port plus one (`port` in `sunshine.conf`, default 47989, so 47990).
- **On and off** start and stop the Windows service, like `services.msc`. A separate switch sets the start type (automatic or manual). Turning off ends a stream that is running.
- **Every change asks first**, in words that name the exact action (see below). When Rigbay cannot ask, nothing changes.
- **Without a password the module still does the on/off switch, the start type, the status, the metrics and the toast.** The other parts say "Connect to Sunshine first".
- Metrics on the bus: `sunshine.running`, `sunshine.streaming` (1 while at least one client streams, otherwise 0), `sunshine.clients`, `sunshine.paired` (only while somebody reads it and you are connected).
- One notification when a device starts streaming and one when the last one stops; a page switch turns it off.
- **Virtual display** (0.1.2, off until you choose a device and approve the rule): the software display Sunshine streams from is turned on with Sunshine, off after it, and kept off the desktop while nobody streams.
  See [The virtual display for streaming](#the-virtual-display-for-streaming).
- English and Vietnamese. Version **0.1.2** (pre-release), needs Rigbay 0.1.5 or newer (host API 0.1.4), see [CHANGELOG.md](CHANGELOG.md). Notes for changing it: `.claude/skills/sunshine-module/` in the
  [Rigbay repository](https://github.com/rigbay-app/rigbay).

## Using it

```
rigbay sunshine status        # read only: service, whether a device streams, the web port, the virtual display and its rule, whether you are connected
rigbay sunshine on            # asks, then starts the service (waits up to 30 s)
rigbay sunshine off           # asks; a running stream ends
```

There is no verb that pairs a device, changes a setting or touches an app: those are your own acts on the page. `on` and `off` are declared as a system-setting write with the other one as their undo;
a run that found Sunshine already there reports no undo, so a plan puts back only what it changed.

## What it asks, exactly

| Where | The question names |
|---|---|
| The on/off switch, the tray item, the shortcut, `on`, `off` | "Turns Sunshine on/off by starting/stopping its Windows service (SunshineService)". While a stream runs: "...A device is streaming right now: this ends that stream at once." While the virtual display rule is on, it also names the device and the order ("turns on the virtual display ..., then starts", "stops ..., then turns off the virtual display ..."). |
| The virtual display switch | Once, the device by name and instance ID and the three actions: turned on before Sunshine starts, turned off after it stops, taken off the desktop while Sunshine runs and nobody streams. Turning the switch off asks nothing. |
| Start with Windows | "Changes how Windows starts the Sunshine service: automatically at boot, or only when asked." |
| A paired device's switch | Allows or blocks that device. |
| Unpair, Unpair all | A confirmation on the button. |
| Save settings | Every change as a line ("encoder: auto -> nvenc", "upnp: off -> on"), and that Sunshine restarts, which ends a stream that is running. |
| Save, Delete an app | The app's fields, the commands in plain text, and a warning when it runs as administrator. |
| Restart Sunshine, Force close the running app | What happens, and that a stream ends or unsaved work in the app is lost. |

Typing the PIN and a device name to pair is itself your explicit act, so Pair asks nothing more. "Open Sunshine web page" opens `https://localhost:<web port>` in your browser; the browser warns about the certificate
because Sunshine makes it itself.

## Where the password lives

You type your Sunshine web user name and password into a masked box on the page. Rigbay checks them with one request to Sunshine's web interface at `localhost`, and only if that works it stores them in one file,
`credentials.dat`, in this module's data folder (under Rigbay's `%LOCALAPPDATA%\Rigbay\modules\sunshine`). The file is sealed with Windows data protection (DPAPI) for **your Windows account only**, with this module's own
extra key: another Windows account, or a copy of the file on another PC, cannot open it. The password is never written to Rigbay's settings, log, notes or screenshots, and the page never shows it again. **Forget** deletes the file.
Anything running as you on this PC could ask Windows to open the file, as it could with any saved password; that is what DPAPI protects against and what it does not.

Rigbay talks only to `https://localhost:<web port>`, and only when the server shows **Sunshine's own certificate**, the one in the file `sunshine.conf` names as `cert` (default `config\credentials\cacert.pem`, its public
certificate). Any other server on that port is refused before a byte of the request, with the password in it, is sent. It never opens Sunshine's private key (`cakey.pem`) or its state file (`sunshine_state.json`):
the code does not even contain those names, and a test checks. It reads `sunshine.conf`, that certificate file and `sunshine.log` (read only).

## How it knows who is streaming

Sunshine's web API has no field for it. The plain-HTTP `serverinfo` on the stream port keeps saying "busy" after a client leaves (and is not the web port this module may talk to), and the stream itself is UDP, so
network connections show nothing. Sunshine's own log has one line each time a client joins or leaves (`CLIENT CONNECTED`, `CLIENT DISCONNECTED`, and `<address>: Ping Timeout` when one vanishes), so the module reads the
end of the log (read only, new lines only) and counts. If the log level is set to `warning` or above those lines are not written; then the page says so and no streaming reading is published at all, instead of a false 0.
Under a demand (the page is open, somebody reads the metric, or another module such as Game scenes or Watch asks through the background demand) the module looks at least every 15 s; otherwise it looks every 15 s too
for the service state, and only reads the paired count (an authenticated call) while somebody wants it.

## When the display stays changed after a stream

If Sunshine changes the display for a stream (Display device configuration, for example "Use only this display" with a virtual display), it puts it back when the app is closed. A plain disconnect in Moonlight
(not Quit) leaves the app open, so the display stays as the stream set it. Two ways out:

- Turn on **Put the display back when the last device disconnects** under Display (Sunshine's `dd_config_revert_on_disconnect`, off by default). Sunshine then puts the display back once the last device disconnects,
  after the revert delay, even while the app runs. The trade-off: a short drop in the connection switches the display back and forth.
- Press **Force close the running app**. Sunshine closes the app and puts the display back.

The virtual display rule (below) does not take this decision from Sunshine: while the log shows that Sunshine still holds the display settings of a stream, Rigbay leaves the virtual display where it is and the
page says so, pointing at these two ways out.

## The virtual display for streaming

A virtual display driver (for example the Virtual Display Driver, `ROOT\DISPLAY\0000`) gives Sunshine a screen to stream at the client's resolution. While it is enabled, Windows treats it as a connected monitor:
when you open a lid or plug in a monitor, Windows may extend the desktop to it, and windows and the mouse disappear onto a screen nobody sees. The group **Virtual display** on the page handles that:

- **Virtual display for streaming**: a list of the software display devices on this PC: device class Display, an instance ID that starts with `ROOT\`, and Windows says it is root-enumerated. A real graphics card
  (`PCI\...`) is never listed and the module refuses it at every step. Choosing a device changes nothing by itself.
- **Turn it on and off with Sunshine and keep it off the desktop while nobody streams**: asks once, naming the device and the three actions, and stores your approval sealed with Windows data protection for your account.
  A hand-edited settings file, another device or a later version of the rule ends the approval (the switch shows off and says so). Then:
  - **Turning Sunshine on** (page, tray, shortcut, verb) enables the device first, waits for it, then starts the service. If the device cannot be enabled, Sunshine still starts and a notification says why.
  - **Turning Sunshine off** stops the service first (Sunshine puts its display settings back), then disables the device, but only when another display is connected and Windows names the graphics adapter
    of every display (one it does not name might be the virtual display itself). A refused disable is logged once and tried again at each look. The disable lasts until Windows restarts
    (the device comes back enabled after a restart).
  - **Sunshine started or stopped outside Rigbay** (at boot, `services.msc`): the next look (every 15 s, 2 s while the page is open) brings the device in line. Never during a stream.
  - **Off the desktop**: while Sunshine runs and nobody streams, if the virtual display is on the desktop next to another display, Rigbay takes it off as Settings "Disconnect this display" does: the main display keeps
    its place, the others move to its right in their order (a stacked layout becomes a row), resolutions and refresh rates stay, Windows saves the result. It waits for Sunshine's revert delay
    (`dd_config_revert_delay`, 3 s by default) plus 10 s after the last stream, Sunshine's start or its own enable, and 30 s after Rigbay starts; a display change is noticed at once (debounced 3 s).
  - It **never** does so during a stream, while the log shows Sunshine still holds a stream's display settings ("Display device configuration applied successfully" and no completed revert since), when the log
    cannot tell (a level that hides streams, a log that does not start with Sunshine's first line), or when the virtual display is the only or the main display (the warning on the page says so).
  - Three attempts in 10 minutes (something keeps putting it back) pause it, with one notification, until Sunshine is turned off, the switch is turned off and on, or Rigbay restarts. A device that cannot be turned on or
    off three times in 10 minutes pauses those tries the same way. "Restart required" from Windows stops every device change until Windows restarts, also when Rigbay restarts in between.
- **Ending the rule** (the switch off, None, another device) enables the device again if the rule disabled it in this Windows session; the settings record which device that was, and no other device is ever
  enabled by it. A device that is gone keeps the record until it comes back in the same session. An answer to an on/off question that comes after the rule ended (or another device was chosen) starts or
  stops Sunshine and leaves the device alone; a yes to the rule's own question that comes after the switch was turned off counts for nothing.
- Every action is in Rigbay's log (`vdd: ...`). Rigbay never uninstalls or reconfigures the driver, never changes a resolution or refresh rate, and never touches a graphics card. The design and its reasons:
  [docs/VDD-DESIGN.md](docs/VDD-DESIGN.md).

## Known limits

- Sunshine 2026.914 has no "max clients" setting, so the page has none. Whether this PC can encode AV1 is not in the web API, so the AV1 choice cannot be hidden.
- An app is edited by name, command, working folder, image, its first prepare command and its first detached command; further entries and every key this module does not know are kept as they were
  (edit them on Sunshine's own page). The names of the fields in the question are English in both languages.
- Reading Sunshine's certificate file needs administrator rights, which Rigbay has.

## Building

```
dotnet build Rigbay.Sunshine.slnx -c Release     # 0 warnings expected
dotnet test  Rigbay.Sunshine.slnx -c Release     # fakes: no service, no real network, no sleeping (a local HTTPS server on the loopback and DPAPI in a temp folder are real)
dotnet run --project ../../src/Rigbay.LangCheck -- src/Rigbay.Sunshine/lang --module sunshine --source src/Rigbay.Sunshine --strict
```

Copy `src/Rigbay.Sunshine/bin/Release/net8.0/` (module.json, the icon files, `lang/`, `Rigbay.Sunshine.dll`) to `<modules root>\sunshine\`. The manifest says before any code runs: administrator rights, the service
`SunshineService`, the software display device you choose, the Windows display layout (both only after you approve the rule), and the network use (`https://localhost:<web port>` only, only with Sunshine's own certificate).
An update from 0.1.1 declares these two more changes, so Rigbay turns the module off once after the update: turn it on again to accept them.

## What was verified, and what was not (2026-12-05)

**0.1.2 (2026-12-19):** the virtual display rule was checked by tests with fakes (361 pass, 4 live facts skipped): the allow-list (a graphics card, a `ROOT\` device of another class and a device Windows does not call
root-enumerated are refused; odd instance IDs are refused before any call), the approval (yes, no, a seal Windows cannot make, a device changed while the question is open, a hand-edited file, another device's seal,
garbage, an older rule), the order (enable then start, stop then disable, a failed enable still starts, no disable without another connected display, no device change without the rule), Sunshine started and
stopped outside Rigbay, pending states and streams, the display hold from the log (applied, revert tried, revert failures, a fresh read right before the call), the delays (revert delay from `sunshine.conf`, the
10 s grace, Sunshine's start, the module's own enable, Rigbay's 30 s), the only and the main display, the planner (primary kept, others packed in order, clones), the pause and its end, restart required, the end of
the rule giving the device back (only the device the rule disabled in this Windows session), the fixes of the review (an answer that comes after the rule ended or the choice changed, a graphics
adapter Windows does not name, Rigbay stopping during a check: no device or layout call after it, no listener or timer left, a disable that Windows accepted is still recorded; a refused disable logged once;
restart required kept across a Rigbay restart; each fix checked by undoing it and seeing its test fail), the status verb, both languages, and the rules of the code (device and layout calls in one native file each, no persistent
disable, no `ChangeDisplaySettings`, no topology flags, the native libraries listed). Read only on the development PC (a live fact): the device list finds `ROOT\DISPLAY\0000` as an allowed, started
software display and no graphics card; the display configuration read gives the real active display at 0,0 and the connected targets; the hidden window that hears display changes starts and stops.
**Not verified**: the real enable and disable of the device (its timing, whether a restart is needed), `WM_DISPLAYCHANGE` arriving when Windows extends the desktop, the real `SetDisplayConfig` on the
three-display case, and the boot path (the device comes back enabled after a restart). These need the owner's live check.

**0.1.1 (2026-12-09):** the new switch and the Force close text were checked by tests with fakes only (243 pass, 3 live facts skipped): the row under Display, its default off, on posts `enabled` and off posts `disabled`
in the whole map with every other key unchanged, the question names the change, Force close answers with its own text, both languages. The key, its words and its default were read from the installed Sunshine 2026.914
web page and from `config.cpp`/`stream.cpp` at its tag. Not run against the real Sunshine: no setting was saved, Sunshine was not restarted, no app was closed, and no stream was ended to watch the display come back.

Verified, by tests with fakes (236, no real service or Sunshine file is touched by them):
the probe and its defaults; the stream tracker and the log tail (a temp file: growth, a half line, rotation, a cut file, a file Sunshine keeps open); the service manager (done, already there, disabled, never arrives, busy);
the web client against a local HTTPS server (Basic auth, no Origin or Referer, the CSRF fallback, a wrong certificate refused with no request seen, 401, a redirect to the welcome page, the configuration round trip that keeps unknown
keys, pairing, unpair, apps); DPAPI with the real Windows API in a temp folder (the file holds neither name nor password); the page, the approvals (every question and every no), the verbs and their undo, the demand and the metrics,
the toast, the language files (en and vi: same keys, same placeholders); and the rules of the code (no private key, no state file, HTTP in one place, one process start, the service in one place, no password in a log).

Verified live against the real Sunshine 2026.914 of the development PC, read only (`tools/live-check.ps1`, report in the task record; the service state and start type were the same before and after):
the probe (supported, install folder, web port 47990, the certificate file and the log exist); an unauthenticated GET to the real web port with the certificate pinned from the real `cacert.pem`: **401**, so Sunshine's
certificate is the one in that file; the same GET with a different certificate pinned: **refused**; an authenticated call with no stored password: nothing sent; the module's `status`, `sunshine.running` = 1, `sunshine.streaming` = 0,
`sunshine.clients` = 0 and the page, from the real service and the real log; the Rigbay window itself (own instance, `--allow-multi`, own data) with the page, the Connect form (the masked box is drawn by the host), and the
Vietnamese page, shown in screenshots of that window.

**Not verified** (no web password of the development PC is used by an automated run, and the rules forbid changing the real service):
- anything that needs the password against the real Sunshine: the Connect check, reading and writing the configuration, listing and changing devices, pairing, unpair, the apps, restart, force close. The client code is tested against a
  local server that follows Sunshine's source (`confighttp.cpp`), not against Sunshine itself.
- the real on/off of `SunshineService` by this module (the same Windows calls the other service modules use; tested only on a fake), and the 30 s wait after a start.
- the stream detection with a real Moonlight stream: the log line format was checked against Sunshine's source and the real log's start-up line, but this PC's log holds no stream yet, so `CLIENT CONNECTED` and
  `CLIENT DISCONNECTED` were not seen from a real client.
- typing into the masked box and pressing Connect in the real window (the form is drawn and its click handler is exception-safe, but nobody pressed it), the notification on screen, and the question dialogs on screen.
- the case where Sunshine answers "CSRF" (the fallback is tested against a fake that does).
