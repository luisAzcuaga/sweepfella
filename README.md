# Sweepfella

A small, free Windows cleaner — a CCleaner alternative without ads, telemetry or a background monitor.
One ~200 KB executable, no installer, no runtime to download: it runs on the .NET Framework that ships with Windows 10/11.

## Features

**Summary**
The first tab: a pie of used and free space per disk and a bar of the memory split among the programs using the most
(drawn by Sweepfella itself, refreshed every 5 seconds if you tick the box), plus the figures that only inform: disks,
power plan, how long Windows takes to start. **Analyze everything** runs the other tabs' read-only scans and says in
one line each what there is to do — how much the recommended Cleanup categories would free, how many leftover folders,
what Health and Registry found — with a link to the tab where it is dealt with. Nothing is changed from here.

**Cleanup**
Temporary files, Recycle Bin, error reports and crash dumps, thumbnail cache, DirectX/GPU shader cache and browser caches
(Chrome, Edge, Brave, Vivaldi, Opera, Firefox — cache only: history, cookies and passwords are never touched).
It also finds copies of older Sweepfella versions (and their zips) in Downloads, Desktop and Documents, files that
AMD, NVIDIA and Intel driver installers leave in `C:\AMD`, `C:\NVIDIA` and `C:\Intel`, and the Application Verifier DLLs
the Windows SDK installer drops in the drive root by mistake. As administrator it can also delete old System Restore
points, always keeping the newest one (off by default; Windows doesn't report a restore point's size, so Sweepfella
shows the most it could free and measures what was actually freed afterwards).
Also as administrator: Windows' servicing logs and, off by default, older versions of drivers in the driver store
(Windows refuses to delete one a device still uses) and compacting WSL and Docker disks, which shuts WSL down and gives
back the space freed inside Linux. The last two warn in red before doing anything.
Part of the recommended selection: the installers that games from Steam, Epic Games, GOG, EA, Ubisoft Connect and Battle.net carry along
(Visual C++, DirectX, .NET… in `_CommonRedist` or `Redist` folders). Only installer files go; a folder that also holds
a program that isn't an installer is left alone, and so are Steam games never started, which still need them.
**All**, **None** and **Recommended** above the list check categories in one click.
Expand any category with its arrow to see exactly what it would delete (each Recycle Bin item, each file or folder) and
uncheck what you want to keep. Analyze first, confirm, then clean. Temporary files from the last 24 hours are kept by default so running installers don't break.
Freed space is counted towards a lifetime total; for uninstalls it's measured as the free space each drive actually
gained, so it reflects the real size rather than the size the program claims.

**Uninstall › Programs**
An uninstaller that explains what each entry is. For Visual C++ and .NET runtimes it goes further:

- Detects runtimes **superseded** by a newer version of the same family (e.g. VC++ 2013 12.0.30501 → 12.0.40664;
  every VC++ 2015–2022 entry is covered by the latest v14 runtime).
- **Find dependencies** reads the import table of every installed `.exe`/`.dll` (and every `*.runtimeconfig.json`)
  to show which programs actually use each runtime, per architecture, ignoring programs that bundle their own copy.
- Flags .NET versions that are out of support.

**Uninstall › Leftovers**
Finds folders in AppData (Roaming, Local, LocalLow), ProgramData, Program Files and your Steam libraries that no
installed program, service, running process, shortcut or driver accounts for — what uninstallers leave behind,
including the mods and shader caches of games you've uninstalled from Steam. Folders shared by several programs are
checked one level down: in `LocalLow\miHoYo`, `Genshin Impact` belongs to the installed game and is kept, while
`ZenlessZoneZero` is offered for removal; the details pane and the confirmation list exactly what goes and what stays.
Nothing is pre-selected, recently
modified folders are flagged, and deleted folders go to the Recycle Bin. A folder the Recycle Bin can't hold (bigger than
its maximum size, or on a drive without one) is listed apart in the confirmation as a permanent deletion, instead of
Windows silently destroying it. Folders you mark as ignored never show up again.

- Select a folder to see **clues** about it: programs running from it, the publisher of the files inside, whether it
  only holds caches or logs, Unity game data (which may include saved games), the largest items and the latest change.
- **Show folders in use** lists every other folder with who it belongs to and how that's known — e.g.
  *"Comfy Desktop includes uv.exe"* or *"Folder of Steam"*. Those can be opened and inspected, never deleted from Sweepfella.

## Portable, no traces

Sweepfella never installs anything and keeps no data outside its own folder. The only file it may create is
`Sweepfella.ini`, next to `Sweepfella.exe`, and only once you change something (language, window size, which Cleanup
categories you check, ignored folders, live updates of the Health summary) or free some space. Deleting both files removes Sweepfella completely. Give it its own folder, such as
`Documents\Sweepfella`; in a read-only folder like Program Files it still works, it just can't remember anything.

The About dialog shows where the settings live, how much space Sweepfella has freed so far, and a
*Delete my data and exit* button.

## Updates

At startup Sweepfella asks GitHub, in the background, whether a newer release exists, and shows a banner with a
download link if so. It's a single anonymous request to GitHub's public API: nothing is stored, nothing is downloaded
or installed automatically, and failures (offline, timeouts) are silent. You can check by hand or turn the startup
check off in the About dialog.

## Safety

- Nothing is deleted without a confirmation listing exactly what will go.
- Symlinks and junctions are never followed.
- A path guard refuses to empty critical folders (Windows, user profile, AppData roots, Program Files…) even if a path is miscomputed.
- Runs without admin rights; features that need them say so and offer to restart elevated.

## Languages and themes

Light and dark themes, or follow Windows' own setting (the default, which also switches live when you change it in
Windows). English (default) and Spanish. Both are picked from the top-right corner of the window. Translations live in [`lang/`](lang) as plain
`key = text` files embedded in the executable; to add a language, copy `lang/en.txt`, translate it and rebuild.
Missing keys fall back to English.

## Building

Sweepfella is compiled with the C# compiler included in Windows (`csc.exe` from .NET Framework 4.x), so there is nothing to install.
From WSL:

```sh
./build.sh            # bin/Sweepfella.exe
./build.sh --console  # bin/Sweepfella-console.exe — same app with a console, for the read-only report modes below
```

**Health › Findings**
Looks for what makes a Windows installation feel older than it is, as general patterns rather than a list of known
products: scheduled tasks, services, drivers and right-click extensions left behind by removed programs; everything
that starts with the PC, grouped by maker; drivers, services, programs and components that fail again and again;
shutdowns without warning; environment variables that point at what is gone, make programs load or run something,
list a folder twice, or leave the PATH for all users open to any account; plus disk health, TRIM, free space and the power plan. Each result
explains what it is and what to do.
**Findings** lists every check that looks for problems, including the ones that found none. The figures that only
inform (free space, disks, the power plan, how long a start takes) are in the Summary tab; one moves here when it needs
a look (a disk running out of space).

Where the fix is safe and can be undone, a button does it: deleting a task, service or menu extension whose file is
gone, removing leftover startup switches, or an environment entry that is repeated or leads nowhere (each saved first as a `.reg` or `.xml` in `Sweepfella-backups` next to the
exe), and turning startup entries off with the same switch Task Manager uses. Findings made of several items expand
so you can tick only the ones to act on. Environment variables are the exception: no ticking there, the
button removes the one entry that is selected, one confirmation at a time. A driver no program owns can be removed
too; that has no backup and no way back, and the confirmation says so in red. Everything else opens the Windows tool
where it is dealt with. Without administrator rights the tab only reports.
Repeated failures come with a diagnosis instead of a count: whether the device works now, the error a service gives and
whose it is (one that fails on every start can be set to Manual, with a backup), whether a crash is in the program, in a
driver or in an add-on placed next to it, and whether a component that doesn't answer belongs to a program or to
Windows. When the culprit is an installed program, the button shows it in the Programs tab.
**Startup performance** reads Windows' own timing of every start and shutdown (how long it takes, and which program,
service, driver or device Windows blames for the delay; administrator only) and lists what uses the most memory and
processor now, pointing out what does so with no window open. Processor use is a percentage of the whole processor,
as in Task Manager.

**Health › Registry**
Checks registry settings that malware is known to change: blocked Task Manager, Registry Editor or command prompt,
programs redirected through Image File Execution Options, a hijacked sign-in (`Winlogon` Shell/Userinit),
`AppInit_DLLs`, broken `.exe` handling, "Show hidden files" that won't stick, Microsoft Defender turned off by policy,
missing Safe Mode keys and a forced proxy. Each one is compared with Windows' default and explained, including when it
can be legitimate. For now it only reports.

Read-only reports (they never delete anything):

```sh
Sweepfella-console.exe --analyze     # what the Cleanup tab would free
Sweepfella-console.exe --details     # the same, item by item
Sweepfella-console.exe --programs    # installed programs, runtime status and dependencies
Sweepfella-console.exe --leftovers   # leftover folders
Sweepfella-console.exe --registry    # Health › Registry checks
Sweepfella-console.exe --health      # Health checks (findings and summary together)
Sweepfella-console.exe --inspect <folder>   # clues about who owns a folder
```

The icon is generated by `tools/make_icon.py` (pure Python, no dependencies).

## License

[MIT](LICENSE) © 2026 Luis Azcuaga

## Name

Part of the *-fella* family of projects, named after Dogfella, my dog. It started life as *Escoba* — Spanish for broom.
