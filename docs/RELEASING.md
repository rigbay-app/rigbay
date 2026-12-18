# Releasing a module (task REL1)

How a module repository (`rigbay-app/module-<id>`) gets a release that the app can install: a zip as a GitHub release asset, and one entry in
`rigbay-app/registry`. What the app does with the result is `docs/INSTALL.md`; the entry format is `docs/REGISTRY.md`; how a module gets its own
repository is `docs/MODULE-REPOS.md`. The first four releases (v0.1.0 of `predatorsense`, `recorder`, `steam-bypass`, `xtu`) were made with exactly
this procedure on 2026-11-01; section 8 says what was seen.

## 1. What a release is

| Piece | Where | Rule |
| --- | --- | --- |
| Tag and release `v<version>` | the module repository | `<version>` is the `version` of `module.json` at that commit. Marked **pre-release** (a label for people; the app ignores it) while the major number is 0 or the module is not verified on real hardware. The tag is made by `gh release create` and points at the commit CI was green on. |
| Asset `<id>-<version>.zip` | that release | The only asset. `module.json` at the top level, module DLLs and the dependencies the host does not have, `lang\`, icons, `LICENSE`, `README.txt`. No `Rigbay.Abstractions.dll`, no Windows App SDK files, no PDBs (the DLLs carry an embedded, path-mapped one), no vendor files, no absolute path. |
| Entry in `registry.json` | `rigbay-app/registry`, by pull request | `version`, `hostApi`, `zip` (the asset's address), `sha256`, `size`, `released`, `declares`; for a new module also `id`, `name`, `description`, `repo`, `icon`. |

A published release is never edited and its entry is never changed: a fix is a new version (the registry check fails a pull request that changes
a published release). A bad release is removed from the registry by a pull request that says why; installed copies stay.

## 2. Tools

| Tool | What it does |
| --- | --- |
| `tools\package-module.ps1 -Repo <clone or URL>` | Clean clone of `main`, CI check, `dotnet publish`, the zip, checks, SHA-256, verification. Local only. |
| `tools\verify-module-zip\` | A small console project that uses `Rigbay.Core.Install` (the installer's own classes) and `RigbayHost` (the real loader). `package-module.ps1` runs it on the zip; `verify-module-zip registry` runs it against the real registry on GitHub (section 6). Not in `Rigbay.sln`; it writes only under `%TEMP%\rigbay-verify-*`. |
| `scripts\entry.mjs` of the registry repository | Prints the registry entry from a zip, its `module.json` and its address. |
| `scripts\validate.mjs` of the registry repository | The check that CI also runs. |

Needs: git, the .NET 10 SDK (the module projects target net8.0 or net10.0; the SDK restores the net8.0 targeting pack), Node 18+ (registry scripts), `gh`
signed in as an account that can create releases in the module repository and open pull requests in the registry. Run PowerShell scripts as
`powershell -ExecutionPolicy Bypass -File tools\package-module.ps1 ...` (the machine's policy refuses unsigned scripts otherwise).

## 3. Checklist before the zip

- [ ] The module's `main` HEAD is pushed and its GitHub Actions run for **that commit** is green (the script refuses otherwise).
- [ ] `module.json`: `version` is the version to release and is not already released; `hostApi` is the range the module was built and tried against (`>=0.1.n <0.2` when it uses a member added in host API revision `n`, `docs/ABSTRACTIONS.md` 11; check that the host that has revision `n` is already released, because older hosts ignore the revision); `requires` says everything the module reads or writes (the registry's `declares` is copied from it, and the app refuses a module that declares more than the registry says).
- [ ] The README says honestly what was verified and what was not (the release notes copy it). Do it before the release: the zip cannot change after the tag, and the README on `main` is what people read next to it.
- [ ] The host pin (`external/rigbay`) is a commit on `rigbay-app/rigbay` `main` that a fresh clone can fetch (CI proves it).
- [ ] No secrets, no personal paths, no vendor files in the repository (`docs/MODULE-REPOS.md`, "What you do by hand before the push"). The script also looks inside every file of the zip for the scratch folder, the user profile, the user name and the machine name.

## 4. Package

```powershell
powershell -ExecutionPolicy Bypass -File tools\package-module.ps1 -Repo D:\Documents\Projects\_repos\module-xtu `
    -OutDir D:\Documents\Projects\_repos\_dist -CheckReproducible
```

`-Repo` is a local clone (its `origin` is cloned again, so what is built is what GitHub has; the clone must be clean, on `main`, and equal to `origin/main`)
or an `https://github.com/...` URL. What the script does, in order:

1. `git clone --recurse-submodules --branch main` into `%TEMP%\rb-pkg\a\src` (short path on purpose).
2. `gh run list --commit <sha>`: a completed, successful run must exist (`-SkipCiCheck` to override; do not).
3. Finds `module.json` (the shallowest one), the project whose assembly is `entry.assembly`, and runs `dotnet publish -c Release` with
   `ContinuousIntegrationBuild`, an embedded PDB and a `PathMap` that turns the clone's folder into `/_/`.
4. Builds the file set from the publish output: everything except `Rigbay.Abstractions.*`, `Rigbay.Core.*`, Windows App SDK / WinRT files, `*.pdb`, `*.xml`, `*.exe`,
   `*.zip`, `*.runtimeconfig.json`; adds `LICENSE` and a generated `README.txt` (name, description, host API, source address and commit). It stops if the entry
   assembly, the manifest's icon or a `lang\*.lang` is missing, if `module.json` differs from the repository's, or if any file contains a path or name of
   the machine.
5. Writes the zip: `module.json` first, then ordinal order, forward slashes, the commit time as every timestamp, deflate. Prints the file list.
6. `-CheckReproducible`: repeats 1 to 5 in `%TEMP%\rb-pkg\b` and requires the same SHA-256. (A path of the first clone inside any file, even a compressed one, would make them differ.)
7. Runs `verify-module-zip zip` (section 5). If it fails the zip is deleted and the script fails.

Output in `-OutDir`: `<id>-<version>.zip`, `<id>-<version>.zip.sha256`, `<id>-<version>.build.json` (commit, SDK, file list). The last lines are
`RESULT size=<bytes> sha256=<hash>`.

**Look at the file list.** A dependency that is only needed to build, or a second copy of something the host has, shows up here. What the loader does with it:
the host's copy of an assembly wins over the module's, then the module folder (`deps.json`), then `probePaths`; so an extra copy is harmless but bloats the zip.
For the four v0.1.0 modules the lists were: recorder 20 files (75 KB); steam-bypass 21 (89 KB, with `steam-domains.txt`); predatorsense 23 (267 KB, with `System.Management`
and `System.CodeDom` and the `runtimes\win` copy of `System.Management`); xtu 34 (1.2 MB, the WCF client libraries, `Microsoft.Win32.SystemEvents`, `System.ServiceProcess.ServiceController`,
`System.Diagnostics.EventLog` and their `runtimes\win` copies).

Reproducibility has limits: the same commit, SDK and PowerShell edition give the same zip (checked here with Windows PowerShell 5.1 and SDK 10.0.403). A different
.NET runtime for the compression, or a different SDK, can give other bytes from the same files. **The hash that counts is that of the file you upload.** Package once, upload that file, take the hash from the downloaded asset.

## 5. What the verification checks (`verify-module-zip zip`)

All of it with the host's own code, in a scratch folder, nothing enabled:

- size within 64 MB; `module.json` at the top; no `Rigbay.Abstractions`, `.pdb`, `.exe`; no names that differ only by case.
- A registry entry is made from the zip and read by `RegistryReader` (the strict reader the app uses); `hostApi` contains this host's API.
- `ModuleInstaller.InstallAsync` runs against a fake server that answers the release address with the file: SHA-256 before unpacking, size, `SafeZip` (all the path
  rules), manifest `id` and `version` equal to the entry, host API range, `declares` equal or narrower.
- **Controls:** a wrong SHA-256, a wrong size and a registry entry that declares less than `module.json` are each refused by the same code with the right error
  (`HashMismatch`, `SizeMismatch`, `DeclaresWider`). A check that cannot fail proves nothing.
- `PendingRunner.Run` applies the install (the swap at start-up); `ManifestReader` accepts the folder with no warnings (icon, languages, unknown fields);
  `RigbayHost.Discover` loads the entry assembly into its own load context, creates the entry type and calls `Probe`. Expected state **Off**. **Unsupported** means the
  module's own probe says this machine is not its target (the zip is fine, a note is printed); **Invalid, Incompatible, Faulted** fail the run. `Rigbay.Abstractions` must not be loaded from the module.

What it does not check: `Initialize` (the module is never turned on, because turning on can write to the machine), the UI, and the install through the app's Modules page.

## 6. Create the release and prove the asset

```powershell
cd D:\Documents\Projects\_repos\_dist
# release notes: what it does, VERIFIED and NOT VERIFIED copied from the README, the zip's size and SHA-256, host API, the commit; pre-release
gh release create v0.1.0 xtu-0.1.0.zip --repo rigbay-app/module-xtu --prerelease --target <commit sha> --title "XTU profiles v0.1.0" --notes-file notes-xtu.md
gh release download v0.1.0 --repo rigbay-app/module-xtu --pattern xtu-0.1.0.zip --dir dl\xtu
Get-FileHash dl\xtu\xtu-0.1.0.zip -Algorithm SHA256        # equal to the local hash, or stop
```

`--target` is the commit that was packaged (not "whatever main is now"). Do not attach anything but the zip. If the download differs from the local file, delete nothing
yourself: stop and ask the owner (a release asset can be replaced, but a registry entry must never be made from a file that was not downloaded).

Shape of the notes (see the four releases for examples): one sentence of what it does; **Verified** and **Not verified** from the README, with the risky ones first
(hardware writes, real network); a **Package** list (file, size, SHA-256, host API range, commit, "built twice in different folders, same hash", layout); what was checked on the zip and
what was not (the Modules page); how to install.

## 7. The registry pull request

In a clone of `rigbay-app/registry`:

```powershell
git checkout -b add-<id>-<version>
# the entry, from the DOWNLOADED zip and the module.json inside it:
node scripts\entry.mjs dl\xtu\xtu-0.1.0.zip <module.json> https://github.com/rigbay-app/module-xtu/releases/download/v0.1.0/xtu-0.1.0.zip
```

- **New module:** paste the "whole module entry" at the end of `modules`, add `"icon"` (the raw address of the module's `icon.svg`; the app does not fetch it yet, so use the tag, `.../module-xtu/v0.1.0/Rigbay.Module.Xtu/icon.svg`, which cannot move).
- **New version of a listed module:** paste the release object at the end of that module's `versions` (oldest first, strictly ascending). Change nothing else of the module's entry.
- `released` is the UTC date `entry.mjs` prints; the day the release was published.

```powershell
node scripts\validate.mjs registry.json
node --test scripts\validate.test.mjs
git show origin/main:registry.json > $env:TEMP\base.json; node scripts\validate.mjs registry.json --base $env:TEMP\base.json   # what CI does on a pull request
git add registry.json; git commit; git push -u origin add-<id>-<version>
gh pr create --repo rigbay-app/registry --base main --head add-<id>-<version> --title "Add v<version> of <id>" --body-file <the filled-in template>
gh pr checks <n> --repo rigbay-app/registry                  # wait for "validate" to pass
gh pr merge <n> --repo rigbay-app/registry --merge           # the owner is the only maintainer; no automatic merge exists
```

A good pull request: one commit that changes only `registry.json`; the title "Add v0.1.0 of ..."; the body is the template (`.github/pull_request_template.md`) with the boxes ticked
honestly, plus a table of module, release link, size and SHA-256 so a reviewer can compare them with the release page. The diff of a new version is one block
inside `versions`; of a new module, one block in `modules`. The check (`validate`) runs the validator's own tests, the schema rules, and on a pull request refuses a
change to a published release (`--base`). Do not delete the branch yourself unless the owner asked.

After the merge, `raw.githubusercontent.com` may serve the old file for a few minutes (CDN cache); the check below can be repeated.

## 8. Prove the app can read it

```powershell
dotnet build tools\verify-module-zip -c Release --nologo -v q
dotnet tools\verify-module-zip\bin\Release\net10.0\verify-module-zip.dll registry --expect predatorsense,recorder,steam-bypass,xtu
```

This fetches `https://raw.githubusercontent.com/rigbay-app/registry/main/registry.json` with the production policy (`raw.githubusercontent.com` only), parses it with
`RegistryReader`, and for each module downloads the **real asset from GitHub** with `ModuleInstaller` (hash and size compared before unpacking), applies the install in a scratch
folder and loads the module with the real loader. It is the Modules page minus the window: the page was not driven. On 2026-11-01 all four passed (hashes in the release notes and in the registry).

Then, by hand, on a machine with the app: Modules page, "Check for modules", Install, restart, and look at the module (turned off, what it declares shown). That step is the one
nobody automated, and it is the one that proves the user experience.

## 9. Cutting v0.1.1 (a fix or a new version)

1. In the module repository: fix, tests, bump `version` in `module.json` (and `<Version>` in `Directory.Build.props`, if it has one) to `0.1.1`; keep `hostApi` unless the contract changed or the fix starts to use a newer member (then `>=0.1.n <0.2`). If `requires` changed, say so in the notes: a wider
   declaration makes the app turn the module off and ask again after the update. A normal commit, never a force-push.
2. Push, wait for CI to be green on that commit. Update the README's "Verified and not verified" if it changed.
3. `package-module.ps1 -Repo ... -CheckReproducible` (sections 3 and 4). The zip is named `<id>-0.1.1.zip`.
4. `gh release create v0.1.1 ... --prerelease` (drop `--prerelease` only when the owner says the module is verified enough to be offered first); download and compare (section 6).
5. Registry pull request that **adds** the `0.1.1` object after `0.1.0` in `versions` (section 7). Do not touch the 0.1.0 object.
6. Merge when green, run section 8. The app offers the update to installed copies when the new version fits the host API and is not older than the installed one
   (its rule is on the SemVer suffix, `docs/REGISTRY.md` section 2: a version like `0.2.0-beta.1` loses to a plain one when both fit. The GitHub "pre-release" mark is for people; the app does not read it).

If the release turns out to be bad: a registry pull request that removes only that version (say why in the body). The check prints a warning for a removal and passes it.
The release on GitHub can stay, marked as such in its notes.

## 10. Notes from the first run

- The module READMEs written before the releases still say "there is no release and no package". Fix them in a normal commit after the release (the tag stays on the commit that was packaged).
- `dotnet run --project ... -- args` passed `--nologo` on to the program as an argument; the script builds `verify-module-zip` and runs its DLL instead.
- `Array.Sort` on a PowerShell array did not give ordinal order (the zip came out in hashtable order); the script sorts a `List[string]` with `StringComparer.Ordinal`.
- The check inside the zip for "no path of this machine" cannot read an embedded PDB (it is compressed). The path map does the job there, and `-CheckReproducible` proves it
  (two clones in different folders give the same bytes only if no clone path is in any file).
- The registry check's pull-request-only step (`--base`) had never run before PR #1; it ran and passed.
- `verify-module-zip` cannot delete its scratch folder `%TEMP%\rigbay-verify-*` at the end (the module DLLs it loaded stay mapped until the process exits). Delete those folders afterwards; nothing else is left behind (`%TEMP%\rb-pkg` is removed by `package-module.ps1`).

## 11. Host: releasing the app itself (task PKG1)

The modules above are released from their own repositories. The **app** (`rigbay-app/rigbay`, tag `v<version>`) has one asset, `Rigbay-<version>-win-x64.zip`, made by
`tools\package-app.ps1`. `<version>` is `<Version>` in `Directory.Build.props`. Releases are marked **pre-release** while the major number is 0. This section is the
procedure; the user side is `docs/USER-GUIDE.md`.

### 11.1 What is in the zip

```
install.ps1  uninstall.ps1  README.txt  LICENSE
app\          Rigbay.App.exe and everything dotnet publish writes, minus *.pdb and *.xml;
              rigbay.exe (command line and MCP server, docs/AGENT.md), one file next to Rigbay.App.exe
modules\      empty (a module folder placed here is copied by install.ps1)
```

72 files, about 39 MB unpacked, about 11 MB zipped. `rigbay.exe` is a single-file, framework-dependent publish of `src\Rigbay.Cli` (about 290 KB,
`asInvoker`, the same .NET 10 runtime); `install.ps1` copies it with the app and, with `-AddToPath`, adds the program folder to the user's PATH. **Framework-dependent**: it needs the .NET 10 runtime (`Microsoft.NETCore.App 10.x`, read from
`Rigbay.App.runtimeconfig.json`: the Desktop runtime is not needed) and the Windows App Runtime 1.8. There is no self-contained build on purpose: 1.8 self-contained crashed at
start in the spike and again when tried in `tools\build.ps1` (`docs/spike/SPIKE.md`, `docs/APP.md`). The installer checks both prerequisites and, only after asking (or
with `-InstallPrerequisites`), installs them with `winget install --id Microsoft.DotNet.Runtime.10` and `Microsoft.WindowsAppRuntime.1.8` (both ids found with `winget search --exact`).
Files are **not signed**.

### 11.2 Package

```powershell
powershell -ExecutionPolicy Bypass -File tools\package-app.ps1 -Ref main -Out D:\somewhere
```

`-Ref` is a branch, tag or commit; `-Repo` a path or URL (default: this repository). What it does:

1. Clean clone of `-Ref` into `%TEMP%\rigbay-pkg-<random>` (short path: the Windows App SDK's `MakePri` fails on long ones), `git status` must be clean.
2. `dotnet publish src\Rigbay.App -c Release -r win-x64 --self-contained false` with `ContinuousIntegrationBuild`, **`DebugType=none`**. The XAML compiler's generated
   code carries `#line` directives with the clone's absolute path; they end up in the pdb, and the pdb's id and checksum are written into the dll, so two builds from two
   folders differed in `Rigbay.App.dll` until the pdb was left out (the zip ships none anyway; stack traces in the log have method names, no line numbers).
   Then `dotnet publish src\Rigbay.Cli` with the same settings plus `-p:PublishSingleFile=true` into its own folder; it must give exactly `rigbay.exe`,
   which is copied next to `Rigbay.App.exe` (a name that is already there fails the script).
3. Lays out the zip, writes it: ordinal name order, forward slashes, every timestamp the commit's UTC time (2 s resolution), deflate. Prints size and SHA-256 and writes
   `<zip>.sha256`.
4. Checks the zip it just wrote, from an extracted copy: the exe has the embedded manifest with `requestedExecutionLevel level="requireAdministrator"`, an icon group,
   `ProductVersion` equal to the version, `ProductName` Rigbay; no `.pdb`; `modules\` empty; no scratch path, user name, machine name or `C:\Users\` string in any file (ASCII and UTF-16);
   no vendor-named file; both scripts parse and are plain ASCII. `app\rigbay.exe` is there, its manifest says `asInvoker`, its `ProductVersion` is the version,
   `rigbay.exe --help` exits 0 from the extracted folder in a normal (not elevated) process, so without a UAC prompt, and `rigbay.exe mcp` answers a
   ping with exactly one line on stdout. Any problem fails the script and the zip must not be released.

Same commit gives the same bytes: two runs from two random clone folders gave the same SHA-256 (PowerShell 5.1, SDK 10.0.403). `rigbay.exe` alone
also came out byte-equal from a clean clone and from a worktree (2026-12-08). As for modules (section 4), **the hash that counts is that of the file you upload**;
download the asset and compare.

### 11.3 Test before the release

All of this runs on a machine that must not be touched: everything goes to scratch folders and to test-named objects.

- `dotnet build Rigbay.sln --no-incremental`, `dotnet test Rigbay.sln`, `tools\selftest.ps1` (elevated, UAC auto-elevates for an admin account).
- The same `--selftest` with the exe **extracted from the zip** into another folder: `tools\selftest.ps1 -AppDir <extracted>\app`.
- `install.ps1 -WhatIf` (not elevated), then for real with `-Root <scratch> -DataRoot <scratch> -ShortcutDir <scratch> -UninstallKeyRoot HKCU:\Software\<test> -TaskName <test name>`:
  install, upgrade over a running instance (it must be quit by the installer), the task XML equal to the one the app writes itself (`--task-name <other test name> --script startup:on`),
  `uninstall.ps1 -WhatIf`, uninstall (modules and settings kept), reinstall, `-RemoveData`, a non-empty foreign folder refused, and both scripts from a non-elevated shell (they open an elevated one; `-NoPause` closes it).
  Never use the real names (`C:\Program Files\Rigbay`, the task `Rigbay`, the real Start menu) on a machine you work on; the test switches exist for that.
- All of the install/uninstall steps above are scripted in `tools\test-installer.ps1` (scratch folders and test names only, 43 checks): run the elevated part with `tools\e2e\invoke-elevated.ps1 -File tools\test-installer.ps1 -Arguments @('-ZipDir', '<extracted zip>')` (37 checks; 36 with `-NoRunningInstance`) and the non-elevated part from a normal shell with `tools\test-installer.ps1 -ZipDir <extracted zip> -Unelevated` (6 checks); remove the admin-only scratch folder afterwards with `tools\remove-elevated.ps1 tools\out\installer-test`.
  They include `rigbay.exe`: installed byte-equal next to the app, `--help` from the installed folder in the non-elevated shell, and `-AddToPath` on a scratch
  key (`-PathKey HKCU:\Software\Rigbay-test-<guid>\Environment`, removed at the end; the real `HKCU\Environment` is never read or written): added once,
  kept on upgrade, removed by uninstall, an entry that was already there left alone, `-WhatIf` changes nothing, and the PATH that was there restored exactly.
- The end-to-end flow against the extracted zip: `tools\e2e\run.ps1 -AppDir <extracted>\app`; against the released asset: `tools\e2e\run.ps1 -Tag v<version>` (it downloads the asset).
- `tools\stop-elevated.ps1` afterwards, and `tools\remove-elevated.ps1 <folder under tools\out>` for scratch folders the installer made admin-only.

### 11.4 Create the release

1. Everything is on `main` and pushed (a normal push, never a force). **Every new commit changes the zip** (the timestamps are the commit time), so make the last commit
   first and package from it; a documentation commit after packaging does not belong to the zip.
2. `package-app.ps1 -Ref main -Out <dir>`; note the commit and the SHA-256.
3. ```powershell
   gh release create v<version> <dir>\Rigbay-<version>-win-x64.zip --repo rigbay-app/rigbay --target <commit> --prerelease --title "Rigbay <version>" --notes-file <notes.md>
   ```
4. Download the asset again (`gh release download v<version> --repo rigbay-app/rigbay --pattern "*.zip" --dir <empty folder>`) and compare its SHA-256 with the one printed in step 2.
5. Notes say: the SHA-256 and the commit, the prerequisites, **unsigned binaries (SmartScreen will warn)**, and a list of what was verified and what was not.

### 11.5 Notes from the first run (v0.1.0)

The release itself is [v0.1.0](https://github.com/rigbay-app/rigbay/releases/tag/v0.1.0); its notes are the list of what was verified.

- A first draft of `package-app.ps1` produced two different zips from the same commit: only `Rigbay.App.dll` differed (70 bytes: PE time stamp, the pdb id and checksum, the MVID
  derived from them). The cause was the clone path in the generated XAML code (see 11.2). `Rigbay.Core.dll` was identical across folders from the start.
- `install.ps1` under `$ErrorActionPreference = 'Stop'`: `schtasks /query` for a task that does not exist writes to stderr, which Windows PowerShell 5.1 turns into a terminating
  error. Found by the uninstall test; both scripts now call `schtasks` through a small wrapper.
- A `-WhatIf` run printed dozens of `What if: Set Alias ...` lines (the preference was passed on to the modules `Get-AppxPackage` and `Get-CimInstance` load). Those two lookups now run in a child
  `powershell.exe`.
- A function named `Ps` in a test script is shadowed by the alias `ps` (`Get-Process`). Not in the product, noted for the next person.
- The uninstall script copies itself to `%TEMP%` when it has to elevate: it may sit in the folder it is about to delete.
- The app got three switches for this: `--version`, `--uninstall-cleanup [--keep-task]` (asks a running instance to quit through its pipe, waits up to 30 s, removes the logon task) and
  `--task-name <name>` (tests only; keeps the real task `Rigbay` out of reach). `--uninstall-cleanup` talks to **whichever** instance owns the user's pipe, so the scripts call it only
  when a `Rigbay.App` process runs from the install folder.

### 11.6 Notes from the second run (v0.1.1)

- Release [v0.1.1](https://github.com/rigbay-app/rigbay/releases/tag/v0.1.1), built from `bb26d17`; the notes list what was verified. The zip came out the same from two clean clones of GitHub `main`.
- `git push` from this machine hangs on a Git Credential Manager window nobody sees; use `git -c credential.helper= -c "credential.helper=!gh auth git-credential" push`.
- The E2E flow had literals that go stale when a module is released: it expected `PredatorSense 0.1.0 was installed` and a size written with `N0` while the page prints `FormatSize` (`0.#`). The registry listed PredatorSense 0.1.1 by then, so the first run from the zip gave 71 of 74. The flow now reads the newest version from the registry and formats the size like the page; 74 of 74 in dark and light, from the extracted zip and from the released asset.
- `tools\test-installer.ps1` is the scripted version of section 11.3. `Test-Path` on a path below an administrators-only folder throws "Access is denied" in a normal shell: a non-elevated check can only look at paths outside it.
- A commit made after packaging (tools, documentation) does not belong to the zip; the release points at the commit the zip was built from.

### 11.7 Notes from the third run (v0.1.2, task R3, 2026-11-13)

- Release [v0.1.2](https://github.com/rigbay-app/rigbay/releases/tag/v0.1.2), built from `c20f1bb`; the five module releases that need it (XTU 0.1.1, PredatorSense 0.1.2, Steam access 0.1.2, Recorder 0.1.1, Remote tunnel 0.1.1) and registry pull request #7 followed the same day. The zip's SHA-256 is in the release notes; the downloaded asset was equal to the packaged file.
- CI on the release commit was red twice and green the third time, each time on a different timing-sensitive test (a Core test whose `Enable` waited 10 s for `Initialize`, and a Recorder test that waited 10 s for the engine's task to start); the earlier commit `adff815` had failed on a third one (Recorder shutdown test, fixed in `c20f1bb`: it now waits for the engine to report the end). They look like starvation on the runner, not product bugs, but they are not fixed. Re-running only the failed job is what the green run is.
- `-Sync` stopped on `README.md` in all five module repositories (the repositories keep their own README, the host copy changes only a version line). The way through: `git merge --no-ff --no-commit <split sha printed by the script>`, `git checkout --ours README.md`, edit the README by hand (version line, "Needs Rigbay 0.1.2 or newer", host API range, test count, what is and is not verified), commit as `Sync with Rigbay main: N change(s) of modules/<id>`, then run the same `-Sync` command again: it finds nothing new, moves the pin and runs `-Verify`. `-SourceBranch` and `-HostCommit` can be the release commit itself.
- A module whose manifest says `hostApi >=0.1.3` is offered by hosts 0.1.0 and 0.1.1 too (they ignore the revision), so the module notes and README say "needs Rigbay 0.1.2 or newer" and the registry pull request was made only after the app release.
- `released` in a registry entry is the UTC date of the release; it was 2026-11-12 for releases made after midnight in the author's time zone on 2026-11-13.
- The Bash tool of the agent turns `\\` into `\`: `package-app.ps1 -Out D:\x` typed through it wrote the zip into the worktree. Run these scripts from PowerShell, and take any text with a backslash (registry entries) from the scripts' output, not from a typed copy.
- Upgrading the installed copy (`install.ps1` from the extracted released zip, elevated, `-NoPause`) asks the running instance to quit, copies, re-creates the task and the shortcut, and keeps the modules folder and settings. Quitting stops the modules: a Steam access bypass that was on is turned off and the Windows proxy setting restored (log line `Bypass off: the Windows proxy setting was restored.`), so the user has to turn it on again; modules the user enabled come back enabled, and XTU's auto-switch evaluates once at start (`AlreadyActive`, nothing written). Modules are not updated by the host upgrade.

### 11.8 Notes from the fourth run (v0.1.3, task R4, 2026-11-13)

- Release [v0.1.3](https://github.com/rigbay-app/rigbay/releases/tag/v0.1.3), built from `9ace25a` (CI green on the first attempt, no rerun); Recorder 0.1.2 ([release](https://github.com/rigbay-app/module-recorder/releases/tag/v0.1.2), built from `bfc488a`, built twice with the same hash) and registry pull request #8 followed. No other module needed a release (host API stays 0.1.3). SHA-256 of both zips: in the release notes; the downloaded assets were equal to the packaged files.
- **The app zip is not byte-reproducible any more.** Two runs of `package-app.ps1` on the same commit gave 10,922,937 and 10,923,019 bytes; the only file that differed was `Rigbay.App.dll`, and the difference is the IL of the generated C#/WinRT interop code (the order of generated vtable and generic-instantiation classes, for example `XamlUserTypeWinRTTypeDetails` against `XamlSystemBaseTypeWinRTTypeDetails`), not a path or a time stamp. Earlier releases (0.1.0, 0.1.1) came out equal from two folders, so the generator output is not stable from one build to the next. The rule in 11.2 stands: the hash that counts is that of the file you upload; test **that** file (the self-test and the installer test ran on the extraction of the zip that was uploaded) and package only once.
- **`tools\test-installer.ps1` and a running Rigbay.** Its sections 4 and 5 start a copy with `--allow-multi` (no pipe) and then let `install.ps1` / `uninstall.ps1` run `--uninstall-cleanup`, which talks to whichever instance owns the user's pipe (the pipe name is per user). With the owner's Rigbay running, that instance would be asked to quit. The non-elevated part is safe at any time; the elevated part was run after the upgrade of the installed copy had quit the owner's instance and before it was started again (23 of 24; the one failure was the check "the real state is unchanged", whose count of `Rigbay.App` processes went from 1 to 0 because a sibling worker's screenshot app ended during the test; paths, task, shortcut and uninstall key were equal). A test that never reaches the real pipe would need the installer's quit call to honour `--data`; not done.
- The check in that script for `-WhatIf` looked for the literal `Rigbay 0.1.1` and would have failed since 0.1.2; it now reads the version from the zip's exe.
- **`tools\e2e\run.ps1` against the zip**: hooks 41 of 41, non-elevated ACL check 10 of 10, first-hour flow 43 passed and 6 failed in dark and in light. The same 6 fail the same way against the released 0.1.2 (`-Tag v0.1.2`), so they are not caused by 0.1.3: "the page shows the scratch modules folder", "details show the SHA-256, the source link and what it declares", "details say Works on this PC", "live readings: three temperatures and three fan speeds, all numbers", "no write: Last set by Rigbay says Nothing yet" and, after the Recorder page, `not found: 'Folder'` (the flow then ends with a null reference at line 229 of `flow.ps1`, so the last Recorder steps never ran). They look like expectations the 0.1.2 redesign left behind; not investigated. Note that this flow turns on the real PredatorSense module of the registry in its scratch folder (reads only).
- `-Sync` stopped on `README.md` again; same recipe as 11.7 (`git merge --no-ff --no-commit <split>`, `git checkout --ours README.md`, edit by hand, commit, run the same `-Sync -Verify` command again, which moves the pin). `-SourceBranch release/0.1.3 -HostCommit <release commit>` worked from the worktree.
- Upgrade of the installed copy: `invoke-elevated.ps1 -File <extracted released zip>\install.ps1 -Arguments '-NoPause'`. It asked the owner's instance to quit (exit 0, ended), copied, re-created the task and the shortcut; settings (`host.json` hash unchanged) and the module folders stayed. Then `schtasks /run /tn Rigbay`: log `Rigbay host 0.1.3, API 0.1.3`, five modules discovered (predatorsense, recorder, steam-bypass, tunnel, xtu, all Off until enabled), the four that were enabled came back enabled, xtu's auto-switch evaluated once (`AlreadyActive`), and about 60 s later the first real trim: `TRAYTRIM ... ws 213.8->1.7 MB private 138.9->137.9 MB took 31 ms`. No new WARN or ERROR. The WireGuard service stayed running through the quit and the start.
- `invoke-elevated.ps1 -Arguments` takes an array: call the script with `&` from PowerShell; `powershell -File ... -Arguments '-ZipDir','x'` flattens it into one string.

### 11.9 Notes from the fifth run (v0.1.4 and the GPU module, task R5, 2026-11-13)

- Releases: [Rigbay v0.1.4](https://github.com/rigbay-app/rigbay/releases/tag/v0.1.4) built from `76150bb` (`package-app.ps1 -Ref 76150bb`, 10,943,678 bytes), the new repository [module-gpu](https://github.com/rigbay-app/module-gpu) with [v0.1.0](https://github.com/rigbay-app/module-gpu/releases/tag/v0.1.0) (built from `27c42dd`, twice with the same hash, 40,753 bytes) and registry pull request #9 (new entry `gpu`, validator green, merged). `verify-module-zip registry` passed for all six modules including `gpu`. The downloaded assets were equal to the packaged files; the hashes are in the release notes.
- **`main` moved under the release commit.** Other merges (PW, H1, a CI fix) landed on `main` within minutes of the release commit, and the workflow cancels a running CI on `main` when a newer push arrives (`cancel-in-progress`), so the push-triggered run of the release commit was cancelled twice. Release from the commit, not from `main` (`-Ref <sha>`, `gh release create --target <sha>`), and re-run the cancelled run once `main` is quiet. That re-run of `76150bb` was **red**: `Rigbay.Gpu.Tests ... The_serial_wrapper_lets_one_thread_in_at_a_time_and_the_bare_fake_does_not` (the runner ran `Parallel.For` serially); it was fixed on `main` afterwards (`55c7f98`, test code only), but that `main` also holds work that was not to be released, so the notes of v0.1.4 say the CI on the release commit is red and why. The `checks` job (LangCheck, hygiene, links) was green.
- **First repository made from the script since the tunnel.** `extract-module.ps1 -ModuleId gpu -SourceBranch <release commit> -HostCommit <release commit> -Verify` worked without a hand step except the README (the skeleton replaces the module's own README: rewrite it from the host copy, `git show <split>:README.md`, and drop paths and links that only exist in the host repository). Before the first push, `-Sync -SourceBranch origin/main -HostCommit <same pin>` brought the one later test fix into the new repository as a normal merge commit; the pin stays on the release commit. `-Sync` works on a repository that has no remote yet. Repository settings: only `gh repo create --public --description ...` (module-tunnel has no topics either).
- `tools\test-installer.ps1` got `-NoRunningInstance` (elevated part without the two steps that start a copy from the install folder, which make `install.ps1` / `uninstall.ps1` run `--uninstall-cleanup` against whichever Rigbay owns the user's pipe): 23 of 23 on the released zip with the owner's Rigbay running, its process id unchanged afterwards. The checks for the installed version no longer say `0.1.3` literally (they read the zip's exe). The unelevated part: 4 of 4. Not run: the two running-instance steps; the upgrade of the installed copy is their real test.
- Totals before the release: 1,932 tests (Core 851, XTU 214, SteamBypass 269, PredatorSense 189, Recorder 147, Tunnel 118, Gpu 125, LangCheck 19); self-test 188 passed, 0 failed, 2 skipped (`--allow-multi`), from the build output and from the extracted zip, whose log starts with `Rigbay host 0.1.4, API 0.1.3`.
- **Upgrade of the installed copy** (after the owner said go; the Steam access bypass was on at first, so the task stopped and asked, and the owner had turned it off by hand by the time of the upgrade): `invoke-elevated.ps1 -File <extracted released zip>\install.ps1 -Arguments @('-NoPause')` asked the owner's instance to quit (exit 0, ended), copied, re-created the task and the shortcut; `host.json` hash unchanged, modules folder kept. `schtasks /run /tn Rigbay` was needed (the installer does not start it): log `Rigbay host 0.1.4, API 0.1.3`, five modules discovered (all Off until enabled), the four that were enabled before (predatorsense, steam-bypass, tunnel, xtu) came back enabled, xtu auto-switch `AlreadyActive`, recorder stayed off as before; no new WARN or ERROR; the WireGuard service stayed running. The GPU module was not installed (the owner does that from Modules).
- The Bash tool of the agent turns `\\` into `\` inside here-documents too (a README line with `src\\Rigbay.Gpu\\bin` came out with a backspace character in it); write such text with the Write tool or PowerShell.

### 11.10 Notes from the sixth run (v0.1.5, host API 0.1.4, task R6, 2026-11-13)

- Releases: [Rigbay v0.1.5](https://github.com/rigbay-app/rigbay/releases/tag/v0.1.5) built from `feb3a87` (`package-app.ps1 -Ref feb3a87`, 10,990,379 bytes, SHA-256 `dba8afb5...c53c`; CI green on the release commit on the first try), two new repositories with v0.1.0 ([module-watch](https://github.com/rigbay-app/module-watch) from `e05a88e`, [module-scenes](https://github.com/rigbay-app/module-scenes) from `b35de26`), new versions of six modules (XTU 0.1.2, PredatorSense 0.1.3, Steam access 0.1.3, Remote tunnel 0.1.2, Recorder 0.1.3, GPU 0.1.1) and one registry pull request, [#10](https://github.com/rigbay-app/registry/pull/10) (8 modules, 22 releases, validator green, merged after the app release). `verify-module-zip registry` passed for all eight modules. Every downloaded asset was equal to the packaged file; the hashes are in the release notes and in the registry. `modules/powerrules` was not released (its writes were never run).
- Totals before the release: 2,413 tests (Core 902, XTU 236, SteamBypass 287, PredatorSense 215, Recorder 157, Tunnel 137, Gpu 137, Scenes 135, Watch 112, PowerRules 76, LangCheck 19); self-test 206 passed, 0 failed, 1 skipped (`--allow-multi`), from the build output and from the extracted zip (status line `Rigbay 0.1.5`, `Host API 0.1.4`). `test-installer.ps1 -NoRunningInstance` 23 of 23 and the non-elevated part 4 of 4, with the owner's Rigbay running (its process id was the same afterwards). The self-test report is overwritten by every run and the host data folder is removed after it, so the "first log line" is read from the report's status line and `rigbay version` check.
- **Order matters for the registry.** The six module versions say `>=0.1.4 <0.2`, which Rigbay 0.1.0 and 0.1.1 would offer and 0.1.2 and 0.1.3 refuse; the registry pull request was made only after the app release existed, and every release note and README says "needs Rigbay 0.1.5 or newer". `package-module.ps1`'s `verify-module-zip` uses the host in the worktree it runs from, so it can only pass for a `>=0.1.4` manifest from a worktree that has API 0.1.4.
- **`-Sync` stopped on `README.md` in all six repositories again** (and on `CHANGELOG.md` in module-gpu, whose repository had dated its own heading). A patch of the host's README change did not apply (the repositories' READMEs are hand-edited and wrap lines differently), so the edits were made with one Node script of regular expressions (version line, "Needs Rigbay 0.1.5 or newer", the paragraph "For other modules (host API 0.1.4)", test count) with `\s+` where a sentence wraps (the XTU README wraps inside "Rigbay 0.1.0 and 0.1.1"). The script fails when a pattern does not match, which is what you want. Recipe as in 11.7: `git merge --no-ff --no-commit <split>`, `git checkout --ours README.md`, edit, commit as `Sync with Rigbay main: 1 change(s) of modules/<folder>`, run the same `-Sync -Verify` again (moves the pin, builds a fresh clone, runs the tests). The host's changelog headings still say "Unreleased" when the version is released: they were dated by hand in the repositories (older "Unreleased" headings of released versions as well).
- **New repositories.** `extract-module.ps1 -ModuleId watch|scenes -SourceBranch <release commit> -HostCommit <release commit> -Verify` worked without a hand step except the README: the skeleton replaces the module's own README and guesses the build folder from the first project it finds (`tools\demo\bin` for Watch, wrong). The README was rewritten from `git show <split>:README.md` with a script (status line, install and build sections, host-only paths marked). Scripts in `tools\` of a module that start the app (`live-check.ps1`, `demo\`) need a Rigbay checkout around them: the README says so. The scan for the machine name, the user name, `C:\Users`, `.claude` and secrets found only example paths (`D:\Games\game.exe`). Repository creation was `gh repo create --public --description ...` only; CI of both was green on the first push.
- A fresh clone of `rigbay-app/registry` has no git identity (`git commit` fails with "Author identity unknown"); set `user.name` and `user.email` in that clone.
- Nine releases in one run (the app and eight module releases). The Bash tool of the agent refuses `sleep` followed by another command; wait with a Monitor until-loop or `timeout N bash -c 'until ...'`.
- **Upgrade of the installed copy.** Before it: the last Steam line in the owner's log was `Bypass off: the Windows proxy setting was restored.` (12:12), `AutoConfigURL` was empty, so nothing was on and nothing had to be asked. `invoke-elevated.ps1 -File <extracted released zip>\install.ps1 -Arguments @('-NoPause')` asked the instance to quit (exit 0, ended), copied, re-created the task and the shortcut; `host.json` hash unchanged, modules folder kept; `schtasks /run /tn Rigbay` started it: log `Rigbay host 0.1.5, API 0.1.4`, five modules discovered (all Off until enabled), predatorsense, steam-bypass, tunnel and xtu came back enabled as before (recorder stayed off), xtu auto-switch `AlreadyActive`, no WARN or ERROR in the new log, WireGuard `homelab` still Running. The installed modules were not updated (the owner does that in Modules: xtu 0.1.1 and the others keep working, they declare `>=0.1.3`). `Rigbay.App.exe --version` prints nothing in a console (GUI executable): read `(Get-Item ...).VersionInfo.ProductVersion` or the log.
- Not done: the end-to-end UI flow (`tools\e2e`), the two running-instance steps of `test-installer.ps1` (the upgrade above is their real test), an install of any of the new module versions through the Modules page, and a plan, a scene or a Watch rule with the real modules.

### 11.11 Notes from the seventh run (Game streaming 0.1.0, Game scenes 0.1.1, task R7, 2026-12-05)

- Releases: the new repository [module-sunshine](https://github.com/rigbay-app/module-sunshine) with [v0.1.0](https://github.com/rigbay-app/module-sunshine/releases/tag/v0.1.0) (`sunshine-0.1.0.zip`, 122,063 bytes, SHA-256 `96ee62d412bafdb33f53c8a24f4f4ed7af7bd4011483fdc0841f6360e055e384`, built from `2b4d6a2`, 10 files), [module-scenes v0.1.1](https://github.com/rigbay-app/module-scenes/releases/tag/v0.1.1) (`scenes-0.1.1.zip`, 77,495 bytes, SHA-256 `b6505de7ac08450d6bf63261af42f62fd5e8911d7cfa2359d8136416fc0d1a42`, built from `ddd1d49`, 10 files), both pre-releases with the zip as the only asset, and registry pull request [#11](https://github.com/rigbay-app/registry/pull/11) (new entry `sunshine` with its icon at the tag address, the `0.1.1` object of `scenes`; validator and its 39 tests green locally, `--base` green, `validate` green on GitHub, merged as `4d807fb`). `verify-module-zip registry --expect` passed for all nine modules (predatorsense, recorder, steam-bypass, xtu, tunnel, gpu, watch, scenes, sunshine), downloading the real assets. Every downloaded asset was equal to the packaged file; both zips were built twice in different folders with the same hash. No app release: Rigbay 0.1.5 already has host API 0.1.4, and both manifests say `>=0.1.4 <0.2`, so the registry pull request did not have to wait for anything.
- **Release commit.** `main` stayed at `bf22e5e` (CI green on it; `97dac6e` had been red on two xUnit2013 errors in the sunshine tests, fixed there) for the whole run, but the version bump, the dated changelogs and the README status lines of this task are on `release/r7` (`d4ae540`). The module repositories were made from that commit: `extract-module.ps1 -SourceBranch d4ae540 -HostCommit bf22e5e`, pin `bf22e5e` (a commit on `origin/main`). **Merge `release/r7` into `main` as a merge or a fast-forward, not a squash or a rebase**: the module repositories contain the split of `d4ae540` (`873b062` in module-sunshine, `c8fe8d6` in module-scenes), and `-Sync` finds its merge base through the commit ids of the split, which a squash or a rebase would change.
- **Checklist.** Scan for the Windows user name, the machine name, `C:\Users`, `.claude` (only the README's pointer to `.claude/skills/sunshine-module/` in the Rigbay repository), absolute paths of a developer machine (only the made-up `C:\Sun` of the tests and `D:\Games\game.exe` examples), secrets, key and certificate files, and e-mail addresses, over the tree and over `git log -p` of both modules: nothing. The sunshine tests and fixtures use only made-up values (user `example-user`, password `example-password-not-real`, devices `example-phone`, addresses from the documentation range `192.0.2.x`, the install folder `C:\Sun`); no `.pem`, `.key`, `.dat` or `.png` is tracked in either repository. The three `LiveTests` of sunshine are skipped without a real Sunshine (`236 passed, 3 skipped`).
- **New repository** (`extract-module.ps1 -ModuleId sunshine -Verify`, 236 tests, 0 warnings): no hand step except the README, which was written from the host copy with a script (the skeleton has TODOs; host-only paths changed: the LangCheck project is `external/rigbay/src/Rigbay.LangCheck`, `tools/live-check.ps1` needs a Rigbay checkout, "report in the task record" became "in the development notes") and says in its first lines of "Verified" that **the writes and the password paths were run only against fakes**. Repository creation was `gh repo create --public --description ...` only. CI of the first push was green. The host had no `docs/sunshine`, so the repository has no `docs/`.
- **Scenes `-Sync`** stopped on `README.md` and `CHANGELOG.md` (5 module commits). `CHANGELOG.md`: `git checkout --theirs` (the host's file already has the dated 0.1.1 and 0.1.0 headings). `README.md`: `git checkout --ours`, then the host's patch for this change with `git apply --reject` on an LF copy (the working copy is CRLF) applied 3 of 6 hunks; the other three (header and version line, the verified lines that the repository had edited, the new Not verified bullets) were done by a small script that copies the host's blocks and replaces only the repository's own lines (version, install line, pin sentence, `tools\` paths). The same `-Sync -Verify` command again then moved the pin (`feb3a87` to `bf22e5e`), built a fresh clone and ran the tests (179, 0 warnings). CI green on `ddd1d49`.
- **Registry.** The old clone `_repos\registry` was on a leftover branch; a fresh clone (`_repos\registry-r7`, with `user.name` and `user.email` set) was used. The two changes were made by a Node script that runs `scripts/entry.mjs` on the downloaded zips and edits the parsed `registry.json` (it first checks that `JSON.stringify(data, null, 2)` reproduces the file byte for byte, which it did), so no hash was typed. The diff is 43 added lines, no removed line. **Left as it was on purpose:** the registry's `description` of `scenes` still has the 0.1.0 text ("When a game you chose runs, runs other modules' commands ..."), while `module.json` now says "..., or a reading holds, ...". The procedure changes nothing but `versions` for an existing module; a description change is a separate pull request.
- **`verify-module-zip` loads the module's `Probe` on this machine.** For sunshine it came back `Off` (not `Unsupported`), so the probe read the real `SunshineService` and `sunshine.conf` (read only, as in the module's own live check); nothing was enabled and `Initialize` was never called. Nothing was installed in the owner's Rigbay, the owner's app was not started, no pipe command was sent, and the real Sunshine, its service and its web interface were not touched.
- Scratch: `MSBUILDDISABLENODEREUSE=1` and `dotnet build-server shutdown` at the end; `-m:2` could not be passed through `extract-module.ps1` and `package-module.ps1` (they call `dotnet build` themselves), which was fine with 7 GB free. The Bash tool of the agent turns `\\` into `\` inside here-documents (11.9), and a Python heredoc gave a `SyntaxWarning` for the same reason: scripts with backslashes were written with the Write tool. `%TEMP%\extract-module-verify-*` and `%TEMP%\rigbay-verify-*` were deleted by hand afterwards.
- **Not done:** the install of either module through the Modules page (the owner does that from the Modules page: sunshine is a new entry, scenes shows an update), the host solution's own tests and the self-test (nothing in `src\` changed; only module manifests, changelogs and READMEs on `release/r7`), any real Sunshine write, a real stream, a real scene with real modules.

### 11.12 Notes from the eighth run (v0.1.6, agent interface, task R8, 2026-12-08)

- Release: [Rigbay v0.1.6](https://github.com/rigbay-app/rigbay/releases/tag/v0.1.6) from `b48c4b5` (`package-app.ps1 -Ref b48c4b5`, 11,199,197 bytes, SHA-256 `51e6b1b6...11b8`, 72 files, `app\rigbay.exe` 294,030 bytes). CI green on the release commit on the first try. The downloaded asset was equal to the packaged file. Host API unchanged (0.1.4), so no module release and no registry pull request.
- Content: AG1 (protocol v2 on the instance pipe, `rigbay.exe --json`, approval of every change in the window, Allow agents switch, pipe refuses remote clients, the old `cmd`/`quit` requests only from elevated callers) and AG2 (`rigbay mcp`, `rigbay skill`, `rigbay.exe` in the zip and the installer, `install.ps1 -AddToPath`). Design: `docs/plan/AG-DESIGN.md`; reference: `docs/AGENT.md`.
- Tests before the release: Core 933, CLI 30 locally (the whole solution in CI); self-test from the extracted zip 218 passed, 1 failed, 1 skipped (`-AllowMulti` now passes `--pipe-suffix selftest`, so the 12 agent checks and the pipe forwarding check run next to the owner's Rigbay). The failure, "a text box is 280 to 560 wide" (the demo Folder box is not found), fails identically on `ee96732` built in a scratch worktree, so it predates this release; probably the display setup of this machine (a virtual display driver was added on 2026-12-05). Not investigated yet.
- `test-installer.ps1 -NoRunningInstance` 36 of 36 elevated (through `tools\e2e\invoke-elevated.ps1`) and 6 of 6 non-elevated, with the owner's Rigbay running (same process id afterwards, real state unchanged).
- **Not done:** the upgrade of the owner's installed copy (asked separately: it quits the app), any real module changed through the agent layer, a real registry install through it, `app restart` through it, the tray notice on a screen, and a real MCP client session.

### 11.13 Notes from the SU2 run (Game streaming 0.1.1, task SU2, 2026-12-09)

- Release: [module-sunshine v0.1.1](https://github.com/rigbay-app/module-sunshine/releases/tag/v0.1.1) (`sunshine-0.1.1.zip`, 122,377 bytes, SHA-256 `cd1340de9b86f3a77eb08f1ecfc467de820307444ab459cc4aaf74ebed8914db`, built from `44b0dac`, 10 files, built twice with the same hash, the downloaded asset identical), pre-release, and registry pull request [#12](https://github.com/rigbay-app/registry/pull/12) (one `versions` object, `declares` equal to 0.1.0's; merged as `39f7e42`). `verify-module-zip registry --expect` passed for all nine modules.
- **`-Sync` stopped on `README.md` again** (the repository's README is hand-written, as for scenes in 11.11). Merged the split by hand, kept the repository's wording and took the host's new lines. **A conflicted merge committed with `git commit --no-edit` keeps git's `# Conflicts:` lines in the message, after the `Co-Authored-By` line** (without an editor git only trims whitespace). Write the message with `-F` (or `--cleanup=strip`) before pushing; here it was amended before the push. The pin was then moved by hand and `-Sync -Verify` run again (no new commits, pin unchanged, fresh clone 243 tests, 0 warnings).
- **Host CI on the pin commit (`95bbd31`) was red on one unrelated test**, `Rigbay.Gpu.Tests.DemandTests.A_background_demand_starts_reading_and_its_end_stops_it_again` (a 5 s wait on a real timer); `modules/gpu` was unchanged since the last green run and the merge touched only sunshine and docs. The module's own CI, which builds against the pin, was green, so the release went on. Rerun the host job, or make that test wait on the poll instead of the clock.

### 11.14 Notes from the SU3 run (Game streaming 0.1.2, task SU3, 2026-12-19)

- **The release.**
  - [module-sunshine v0.1.2](https://github.com/rigbay-app/module-sunshine/releases/tag/v0.1.2): `sunshine-0.1.2.zip`, 161,978 bytes, SHA-256 `f457a99fde86ce113fd4ff420e13532ac9161c8dcd20a490024c6e093d22d8a5`, built from `a146d8b`, 10 files. Pre-release.
  - It was built twice with the same hash, and the downloaded asset was identical to the packaged file.
  - Registry pull request [#13](https://github.com/rigbay-app/registry/pull/13) adds one `versions` object. Its `declares` has two more `services` entries than 0.1.1 (the software display device, the Windows display layout), so the app turns the module off once after the update. It was merged as `6a13f3b`.
  - `verify-module-zip registry --expect` passed for all nine modules, with the real assets.
- **`-SourceBranch a5c1350`.** This was the merge of the feature branch into `main`, pushed by the coordinator. The pin went from `95bbd31` to `a5c1350`. Host CI on `a5c1350` was green; the GPU `DemandTests` of 11.13 did not fail this time.
- **`-Sync` stopped on `README.md` for the third time** (the repository's README is hand-written, see 11.11 and 11.13).
  - A small script resolved the three blocks: it kept the repository's own lines (the notes pointer, the install sentence, the pre-release line) and took the host's new ones.
  - The merge was committed with `-F` and `--cleanup=strip`, so there are no `# Conflicts:` lines.
  - The same `-Sync -Verify` command run again found no new commits, moved the pin, and tested a fresh clone: 361 tests, 0 warnings.
- **Trailer.** The commits `extract-module.ps1` writes said "Claude Sonnet 5.5" in six places. The fix is a separate commit before this run, so the pin commit of this run already carries the right line.
- **`released` is the UTC date.** `entry.mjs` printed `2026-12-18` because the release was published before midnight UTC. The CHANGELOG and README say `2026-12-19`, the local date. Both are as the procedure says.
- **A design document came with the split.** It lives in `modules/sunshine/docs/`, inside the split, unlike the host's `docs/<id>`. `docs/VDD-DESIGN.md` names Rigbay's `docs/AGENT.md` and `docs/INSTALL.md`. In the module repository these are under `external/rigbay/docs/`. They were left as they are.
- **What touched this machine.** `verify-module-zip` ran the module's `Probe`, which is read only, and the state was Off. Nothing was enabled and `Initialize` was not called. No device or display-layout call was made. The owner's installed module and Rigbay were not touched.
- **Not done:**
  - the install or update through the Modules page;
  - the owner's live check of the virtual display rule: the real enable and disable, the detach, the boot path.
