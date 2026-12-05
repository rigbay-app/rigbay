# Changelog

## 0.1.1 (2026-12-05)

Pre-release. Needs Rigbay 0.1.5 or newer (host API 0.1.4, `hostApi` and `requires` unchanged). Still no real module's command has been run by a scene (see the README, "Not verified").

- A scene can start from a reading on the metrics bus instead of a program: any metric (picked from the bus's catalogue, or typed), *at or above* / *at or below* / *equals* and a value. The first use is `sunshine.streaming` at or above 1.
  The module asks for the reading with `SubscribeBackground` (never `Subscribe`), only while the scene is on and approved or has an open run. A reading with no fresh value (older than 10 s, withdrawn, nobody publishes it) is *no data*: it never starts a scene and ends an open run after the 10 s grace.
- A different trigger, metric, comparison or value ends the approval and asks again, like a different program. A scene saved by 0.1.0 loads as a programs scene and keeps its approval.
- After a restart, a run of a reading scene is adopted only if the condition holds at the first fresh value within 30 s; otherwise it is ended.
- Page: *Starts when* (*A program runs* / *A reading holds*), the reading rows with *Reading now*, *Last run* says *Running now* while a run is open, the step choice reads *Change this step...*.
- `rigbay scenes list` and `status` show each scene's trigger (and, for a reading scene, the reading now).

## 0.1.0 (2026-11-13)

First version. No real module's command had been run by a scene (see the README, "Not verified").

- A scene is the programs that start it plus up to 8 steps, each one command of another module with its exact arguments and an undo (the value the command reports it had before, a command you write, or nothing).
- One question per scene, from Rigbay itself, listing every step. After the answer the scene runs by itself each time one of its programs starts, with a notification from Rigbay for every run.
  Editing a scene (a step, an argument, an undo, a program) asks again; a rename does not.
- The programs are looked at every 5 s, only while a scene is on and approved or a run is open; the scene is put back 10 s after the last program ended, newest scene first.
- A Rigbay that restarted while a game ran: the open run is adopted while the game runs and ended when it is gone. Turning the module off puts back what an open scene changed.
- The host's refusals (rate limit, changed, revoked, too many runs, a failed step) are shown on the page and never retried in a loop.
- Page: scenes with state line, programs (typed or picked from the programs that have a window), step editor, *Approve*, *Run now*, *Stop*, *Revoke approval*, *Delete*.
- `rigbay scenes list` and `rigbay scenes status` (read only).
- Needs Rigbay host API `>=0.1.4 <0.2`. English and Vietnamese.
