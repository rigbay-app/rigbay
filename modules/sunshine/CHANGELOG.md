# Changelog

## 0.1.2 (2026-12-19)

Needs Rigbay 0.1.5 or newer, like 0.1.1 (host API unchanged, `hostApi` `>=0.1.4 <0.2`). Written against Sunshine 2026.914.

- New group **Virtual display**: choose the software display device Sunshine streams from (only devices of class Display whose instance ID starts with `ROOT\` are offered, for example the Virtual Display Driver;
  a graphics card never is), and the switch **Turn it on and off with Sunshine and keep it off the desktop while nobody streams**. It asks once, naming the exact device and the three actions, and stores the
  approval sealed for your Windows account. Then Rigbay enables the device before Sunshine starts and disables it after Sunshine stops (also when Sunshine was started or stopped outside Rigbay), and while Sunshine
  runs and nobody streams it takes the virtual display off the desktop as Settings "Disconnect this display" does: the main display keeps its place, the others move to its right, no resolution or refresh rate changes.
  This stops Windows from extending the desktop to the virtual display when a lid is opened or a monitor is plugged in.
- It never acts during a stream, while Sunshine's log shows that Sunshine still holds the display settings of a stream, when it cannot tell (a log level that hides streams, a log without Sunshine's first line), when the
  virtual display is the only or the main display, or before Sunshine's revert delay (`dd_config_revert_delay`) plus 10 s after the last stream, Sunshine's start or its own enable, and not in Rigbay's first 30 s.
  It disables the device only when another display is connected and Windows names the graphics adapter of every display. Three attempts in 10 minutes pause it (one notification); a "restart required" answer
  from Windows stops it until Windows restarts, also across a restart of Rigbay.
- Turning the rule off, choosing None or choosing another device ends the approval and enables the device again if the rule disabled it in this Windows session (the settings name the device; no other is
  enabled). The disable does not survive a restart of Windows. An answer to a question that comes after the rule ended or the choice changed does not touch the device.
- The on/off question names the virtual display while the rule is on; `rigbay sunshine status` shows the device, its state and the rule.
- The manifest declares two more changes (the software display device, the Windows display layout), so the update turns the module off once: turn it on again to accept them. The rule starts off.

## 0.1.1 (2026-12-09)

Needs Rigbay 0.1.5 or newer, like 0.1.0 (host API unchanged, `hostApi` `>=0.1.4 <0.2`). Written against Sunshine 2026.914.

- New setting under Display: **Put the display back when the last device disconnects** (Sunshine's `dd_config_revert_on_disconnect`, off by default, written as `enabled`/`disabled` like Sunshine's own page does).
  When it is on, Sunshine puts the display back as soon as the last device disconnects (after the revert delay), even while the app is still running. When it is off, a plain disconnect in Moonlight (not Quit) leaves the
  app open and the display as the stream set it, until the app is closed. The trade-off: a short drop in the connection switches the display back and forth. It is saved like every other setting: it asks first with
  the change, then Sunshine restarts.
- Fix: **Force close the running app** said "Sunshine restarted." after it closed the app. It now says that the app was closed and that Sunshine puts the display back if it changed it for the stream.

## 0.1.0 (2026-12-05)

First version. Needs Rigbay 0.1.5 or newer (host API 0.1.4, `hostApi` `>=0.1.4 <0.2`). Written against Sunshine 2026.914.

- Reads whether Sunshine is installed (the service `SunshineService`), where, and which port its web interface uses (`sunshine.conf`, with Sunshine's defaults when a key is missing). Not installed: the module says so and offers nothing.
- On and off through the Windows service, a separate start-type switch, a tray item, an optional shortcut and the verbs `rigbay sunshine status|on|off`. Every change asks first and names the exact action; turning off says that a running stream ends.
- Connect form (user name, masked password). Checked with one authenticated read, then stored sealed with Windows data protection for the current user in the module's data folder. Never in settings, logs, notes or shots. Forget deletes it.
  Requests go only to `https://localhost:<web port>` and only when the server shows Sunshine's own certificate.
- Pairing by PIN and device name (your own act, no verb), a list of paired devices with allow/block, unpair one and unpair all.
- Curated stream settings (host name, encoder, HEVC and AV1 modes, NVENC preset and two-pass, display device options, output display, gamepad, input switches, encryption, UPnP, who may open the web interface). Save reads the
  configuration again, changes only the keys you changed, posts the whole map back, asks first with each change, and restarts Sunshine through its API.
- Apps: list, add, edit and delete, with the commands shown in plain text in the question. Restart Sunshine, Force close the running app, Open Sunshine web page.
- Metrics `sunshine.running`, `sunshine.streaming` (1 while at least one client streams), `sunshine.clients`, `sunshine.paired`. Stream state comes from Sunshine's log. One notification when a device starts and one when the
  last stops, with a page switch. The poll rate follows `MetricDemand` (fast 2 s, idle 15 s, background demand in between).
- English and Vietnamese.
