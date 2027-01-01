<p align="center">
  <img src="Assets/logo-animated.svg" width="128" height="128" alt="WinGovernor logo" />
</p>

# WinGovernor

A native Windows 10/11 system optimizer built with **C# / .NET 10 (LTS)** and **WPF**. It does the work the built-in tools leave alone: it purges the NT standby list, throttles background CPU hogs with EcoQoS, pauses noisy services while you game, work, study, take a call or sit idle, and logs applications that stop responding.

WinGovernor does not copy Task Manager, Focus Sessions or OEM utilities such as Acer Sense. It runs in the tray at about 25 MB of RAM.

> **Run as administrator.** Standby-list purging, service control and the registry tweaks need elevation. `app.manifest` requests it at launch.

---

## Download

**Install page:** [aaradhyadt.github.io/WinGovernor](https://aaradhyadt.github.io/WinGovernor/)

**Quick install.** Open an administrator PowerShell window (use 64-bit PowerShell on 64-bit Windows). The installer detects your OS architecture, downloads the matching release (`WinGovernor.exe` for 64-bit Windows, `WinGovernor-x86.exe` for 32-bit Windows 10), checks its SHA-256, and installs to the administrator-protected `%ProgramFiles%\WinGovernor` folder.

```powershell
irm https://raw.githubusercontent.com/Aaradhya-Dev-Tamrakar/WinGovernor/main/install.ps1 | iex
```

Run the same command to migrate an older installation. It replaces your WinGovernor Start Menu shortcut and repoints an existing startup task to the new path. It then deletes the older copy in `%LOCALAPPDATA%\Programs\WinGovernor` and points your desktop, Start Menu and taskbar shortcuts at the new one. Your settings stay in place. You can update the new installation from the download button in the app's title bar. A dot on that button means an update is waiting. If the window is hidden, a Windows notification also tells you once about each new Stable release.

Or download the exe directly:

- **64-bit Windows 10 (1607+) / Windows 11:** **[WinGovernor.exe (v2.7.0)](https://github.com/Aaradhya-Dev-Tamrakar/WinGovernor/releases/download/v2.7.0/WinGovernor.exe)** (~73 MB self-contained single file; no .NET runtime install needed) · [SHA-256](https://github.com/Aaradhya-Dev-Tamrakar/WinGovernor/releases/download/v2.7.0/WinGovernor.exe.sha256)
- **32-bit Windows 10 (e.g., college-lab PCs):** **[WinGovernor-x86.exe (v2.7.0)](https://github.com/Aaradhya-Dev-Tamrakar/WinGovernor/releases/download/v2.7.0/WinGovernor-x86.exe)** (self-contained 32-bit build; live Windows 10 1607 / 22H2 x86 VM smoke verification is tracked in [#138](https://github.com/Aaradhya-Dev-Tamrakar/WinGovernor/issues/138)) · [SHA-256](https://github.com/Aaradhya-Dev-Tamrakar/WinGovernor/releases/download/v2.7.0/WinGovernor-x86.exe.sha256)

- Release notes: [v2.7.0](https://github.com/Aaradhya-Dev-Tamrakar/WinGovernor/releases/tag/v2.7.0)
- **Runtime:** Self-contained **.NET 10 LTS** single-file builds (no separate .NET runtime required).
- **Administrator requirement:** Elevation is required for memory purging, service control, registry tweaks, and managed installation. Standard-user read-only diagnostics live separately in `WinGovernor.Diagnostics`.
- **Architecture & verification status:**

| Download | Arch | Target OS | Current verification status |
|---|---|---|---|
| `WinGovernor.exe` | x64 | Windows 10 (1607+) / Windows 11 (64-bit) | Verified on Windows 11 (x64 VM & physical build 26300); Windows 10 22H2 (19045) x64 VM tracked in [#138](https://github.com/Aaradhya-Dev-Tamrakar/WinGovernor/issues/138) |
| `WinGovernor-x86.exe` | x86 | Windows 10 (1607+) (32-bit, e.g., college labs) | Build published; Windows 10 1607 (14393) / 22H2 (19045) x86 VM smoke verification tracked in [#138](https://github.com/Aaradhya-Dev-Tamrakar/WinGovernor/issues/138) |

- See [compatibility matrix](docs/testing/compatibility-matrix.md), [verifying your download & Windows SmartScreen](#verifying-your-download--windows-smartscreen), the [privacy policy](PRIVACY.md), the [code signing policy](#code-signing-policy) and [how to uninstall](#uninstall).

**Self-installing releases (2.6.5 and later).** Double-click the downloaded `WinGovernor.exe`,
accept the Windows elevation prompt, and choose **Install**. **Start with Windows**
is optional. **Run portable** (or `--portable`) opens the downloaded copy without
registering it or changing the startup task.

From an already elevated terminal, run `WinGovernor.exe --install --quiet` for
unattended setup. It preserves the existing startup preference and exits without
opening WinGovernor. Exit code `0` means success and `1` means setup failed.

### Verifying your download & Windows SmartScreen
Releases are not Authenticode-signed yet (see [Code signing policy](#code-signing-policy)). Because of that, every Stable and nightly release publishes a matching `.sha256` checksum asset alongside the executable:

- **PowerShell `install.ps1` and in-app updates** download the `.sha256` file over HTTPS and verify the binary automatically before installing or updating, with no browser SmartScreen prompt.
- **Manual `.exe` downloads** from a web browser carry a Mark-of-the-Web flag and trigger Windows Defender SmartScreen. Verify the SHA-256 digest **before** bypassing SmartScreen:

1. Download both the executable and its `.sha256` checksum file from [GitHub Releases](https://github.com/Aaradhya-Dev-Tamrakar/WinGovernor/releases/tag/v2.7.0) ([`WinGovernor.exe.sha256`](https://github.com/Aaradhya-Dev-Tamrakar/WinGovernor/releases/download/v2.7.0/WinGovernor.exe.sha256) for 64-bit, or [`WinGovernor-x86.exe.sha256`](https://github.com/Aaradhya-Dev-Tamrakar/WinGovernor/releases/download/v2.7.0/WinGovernor-x86.exe.sha256) for 32-bit) into the same folder.
2. Open PowerShell in that folder and compare the computed SHA-256 hash against the `.sha256` file:

```powershell
$exe = ".\WinGovernor.exe" # use .\WinGovernor-x86.exe on 32-bit Windows 10
$actual = (Get-FileHash $exe -Algorithm SHA256).Hash.ToLowerInvariant()
$expected = ((Get-Content "$exe.sha256" -Raw).Trim() -split '\s+')[0].ToLowerInvariant()
if ($actual -ne $expected) { throw "SHA-256 mismatch! Delete $exe and re-download from GitHub Releases." }
"SHA-256 verified: $actual"
```

3. **Expected prompts on launch:** Double-click the verified executable. Windows Defender SmartScreen will show **"Windows protected your PC"** with **Publisher: Unknown publisher**. Only after step 2 prints `SHA-256 verified`, click **More info** → **Run anyway**, approve the Windows User Account Control (UAC) administrator prompt, and choose **Install** (or **Run portable**). If step 2 reports a mismatch, **never** click *Run anyway*—delete the file immediately.

### Insider channel
To try new features early, choose **Join Insider** under **Settings** (`Ctrl+,`) or **Feedback & Privacy** (`Ctrl+5`). You are then offered nightly builds as well as Stable releases, and you still choose when to install each one. Joining requires sharing health and usage data ([what that includes](PRIVACY.md)); sharing app names stays optional.

- **In-app verification:** Clicking the title-bar update button verifies the nightly or Stable `.sha256` checksum automatically before replacing `%ProgramFiles%\WinGovernor\WinGovernor.exe`, so in-app updates do not show another SmartScreen dialog. If you download a nightly pre-release `.exe` manually from GitHub Releases, verify its matching `.sha256` asset with the steps above first.
- **Leave:** choose **Return to Stable**, or turn sharing off. You keep your current build until the next Stable release replaces it.
- **If a nightly will not start:** open PowerShell as administrator and run the install command above. It puts the latest Stable version back. Then choose **Return to Stable** in the app, or it will offer the nightly again.

### Uninstall
**2.6.3 and later:** open **Settings > Apps > Installed apps** (or **Programs and Features** / `appwiz.cpl` in Control Panel), find WinGovernor and choose **Uninstall**. It offers to put back the Windows settings it changed before deleting anything, closes the running app, restarts paused services, removes the startup task, shortcut, install folder, and uninstall entry, and **keeps your preferences, logs, and install ID unless you explicitly choose to delete them**. `install.ps1` registers the entry immediately on install (and WinGovernor refreshes it on launch).

For unattended removal (`QuietUninstallString`; keeps existing Windows tweaks and user data; exit codes `0` = success, `1` = error, `2` = not an installed copy):

```powershell
& "$env:ProgramFiles\WinGovernor\WinGovernor.exe" --uninstall --quiet
```

**2.6.2 and older**, or if the entry is missing:

1. On the **System Tweaks** tab (`Ctrl+2`), press **Revert All** to put back the settings WinGovernor saved. It does not change tweaks that have no saved original; switch those off one by one if you want Windows defaults.
2. Right-click the tray icon and choose **Exit**. This also restarts any services a boost paused.
3. Open PowerShell with **Run as administrator** and run:

```powershell
Unregister-ScheduledTask -TaskName WinGovernor_Autostart -Confirm:$false -ErrorAction SilentlyContinue
Remove-Item "$env:ProgramFiles\WinGovernor" -Recurse -Force
Remove-Item "$([Environment]::GetFolderPath('Programs'))\WinGovernor.lnk" -ErrorAction SilentlyContinue
```

4. To delete your settings, logs and install ID as well, run the commands below. They also delete the saved original values, so do step 1 first.

```powershell
Remove-Item "$env:LOCALAPPDATA\WinGovernor", HKCU:\Software\WinGovernor, HKLM:\SOFTWARE\WinGovernor -Recurse -Force -ErrorAction SilentlyContinue
```

If you downloaded the exe yourself, delete that file too. To have data you already shared deleted, copy your install ID from the app before step 4 and see [PRIVACY.md](PRIVACY.md#your-choices).

---

## Features

### 1. RAM purge
WinGovernor calls the NT memory manager directly:

- **Working-set trim.** Calls `EmptyWorkingSet` on user and background processes. Protected system processes are skipped; the list lives in `Native/SystemProcessAllowlist.cs`.
- **Standby-list purge.** Calls `NtSetSystemInformation(SystemMemoryListInformation)` with `MemoryPurgeStandbyList` and `MemoryPurgeLowPriorityStandbyList`.
- **Auto-purge watchdog.** On by default. Every 15 s it checks the following shares of total RAM:
  - At 85% in use, it trims working sets and purges the standby cache.
  - Below 85% in use, it purges only the standby cache if standby reaches 20%, or if free RAM falls below 5% and standby holds at least 5%. These triggers require a valid standby reading.
  - Manual deep cleanup still trims working sets and purges the standby cache.

### 2. Turbo Boost profiles
Each profile pauses a set of services and ends a set of processes. Turning the boost off restarts every service it paused and puts back any process priority it changed. Services also come back if you exit or update during a boost, and on the next launch after a crash. Power plans are left alone (see section 8).

| Profile | Services paused | What else it does |
|---|---|---|
| **Game** | `DiagTrack`, `SysMain`, `WSearch`, `WerSvc`, `MapsBroker`, `PcaSvc`, `DPS` | Ends idle updaters and bloat agents |
| **Work / Dev** | `DiagTrack`, `WerSvc`, `MapsBroker`, Xbox services | Trims idle apps so IDEs and containers get the RAM |
| **Study** | Work set + `SysMain` | Ends distractions: Discord, Spotify, Steam, Epic, Teams |
| **Online Call** | Telemetry, indexers, `BITS`, `DoSvc`, Xbox services | Raises WhatsApp, Zoom, Teams and Discord to *AboveNormal* priority. The audio and network stack is left alone |
| **Idle** | Telemetry, indexers, Xbox services | Applies EcoQoS to background CPU hogs for a quiet, low-power cooldown |

The updater and bloat agents it ends include `AdobeUpdateService`, `GoogleUpdate`, `MicrosoftEdgeUpdate`, `GameBarFTServer`, `Cortana`, the Killer and Intel `esrv` agents, and the Acer AICO / DI agents.

### 3. CPU cooldown and hog tamer
- Shows CPU load live, with a status badge for the current threshold.
- Finds the top background CPU users. Foreground apps and protected OS processes are never touched.
- **Auto-tamer**, off by default, puts hogs in EcoQoS (`PROCESS_POWER_THROTTLING_EXECUTION_SPEED`) at Idle priority. A single background app counts as a hog at about 2.5 CPU threads (never below 12% of the whole CPU), or any background app once total load reaches 75%.

### 4. Startup and registry tweaks
- **Auto-start.** Install WinGovernor in Program Files before enabling **Start with Windows**. The scheduled task starts it at logon with highest privileges, hidden in the tray, and runs on battery. Look for `WinGovernor_Autostart` in Task Scheduler (because it uses Task Scheduler for elevation, it does not appear in Task Manager's **Startup apps** list).
- **Single instance.** Launching WinGovernor while it is already running brings the open window to the front instead of starting a second copy. An in-app update or a different build replaces the running copy. If WinGovernor is installed in Program Files, opening another copy of the same or an older version opens the installed one instead.
- **Tweaks.** Each one has its own switch. Only tweaks that apply to this PC are listed.
- **Revert.** Before changing anything, WinGovernor saves the value your PC had, under `HKLM\SOFTWARE\WinGovernor`. Revert puts exactly that back. *Revert All* leaves alone any tweak that was already on before originals were saved; switching one of those off by hand asks first, because it can only use typical defaults.


| Tweak | Effect |
|---|---|
| Disable Game DVR / background captures | Turns off background recording, which removes its input latency |
| Disable network throttling | `NetworkThrottlingIndex = 0xFFFFFFFF` |
| Prioritize foreground apps | Gives 100% of CPU scheduling to foreground tasks |
| Disable diagnostic data and telemetry | Stops diagnostic uploads |
| CPU scheduler, MMCSS and timer resolution | `Win32PrioritySeparation = 0x26`, MMCSS Audio/Games set to High, global timer-resolution requests enabled |
| Let the CPU idle at lower clocks when plugged in | Lowers the current power plan's plugged-in minimum processor state to 5%, so the fans are quieter. Listed only when it is higher than that |
| Updaters and storage tiering to Manual | Google Play Games services, versioned `GoogleUpdater*`, `edgeupdate`, `TieringEngineService` |
| Dev-lab daemons to Manual | `mosquitto` and leftover EDA licence servers |

**Hardware-specific tweaks.** These appear only on PCs that have the matching services or Wi-Fi adapter.
- Disable Killer Performance Suite and its network telemetry
- Tune Wi-Fi for low-latency calls: turn off packet coalescing and MIMO power save, turn on Throughput Booster
- Disable Intel System Usage Report and Energy Server (`esrv.exe`)
- Disable Intel DTT telemetry (`dptftcs`). The `ipfsvc` thermal engine keeps running
- Set OEM bloat and DSA updaters to Manual
- Disable Acer AICO Parallax, ADESv2 consent and DI telemetry. `ASMSvc` / `AcerServiceSvc` stay on, so Acer Sense fan and battery controls still work

### 5. Hung-process watchdog
- Checks desktop windows with `IsHungAppWindow` to find apps that show *Not Responding*.
- Logs when each freeze started, how long it lasted and how it ended, and can end the hung task.
- Shows a toast notification when an app freezes and again when it recovers.

### 6. Storage View (read-only)
The **Storage** tab (`Ctrl+4`) scans local drives and classifies artifacts with owner, layout evidence, and source-protection safeguards. It is strictly read-only in v2.6.5: it inspects and groups disk usage without deleting or modifying files. The scanner defaults to 3 worker processes for bounded parallelism.

### 7. Unified Settings
The **Settings** panel (`Ctrl+,`, gear icon in the title bar) consolidates runtime preferences in one place: auto-purge, auto-tamer, hung-process watchdog, minimize to tray, start with Windows, automatic Stable updates (idle in the tray on managed installs; manual title-bar update trigger always remains available), Insider channel enrollment, and storage worker count.

### 8. Themes and power plans
- **Light and dark themes** that switch instantly, with no restart. The first launch follows the Windows app theme. After that the choice is saved in `HKCU\Software\WinGovernor`.
  - Dark: canvas `#262624`, cards `#30302E`, text `#FAF9F5`, accent `#E58F70`
  - Light: canvas `#FAF9F5`, cards `#FFFFFF`, text `#141413`, accent `#9E4A2A`
  - CI checks that body text in both palettes reaches WCAG 4.5:1 contrast.
- **Power plans** are switched separately from boosts: Balanced, High Performance or Ultimate Performance in one click.

### New in v2.7.0
Highlights included in WinGovernor v2.7.0:

- **Startup Orchestration (`#139`):** Read-only startup inventory across Run keys, startup folders, scheduled tasks, and services with protection policies, review-gated actions, reversible snapshots, and on-demand dependency launching.
- **Storage Cleaner (`#155`, `#157`, `#174`):** Extends the Storage tab (still read-only by default) with Python environment and duplicate build analyzers, reviewed cleanup manifest previews, user-confirmed quarantine with rollback/restore, and an optional off-by-default BYOK AI advisor.
- **Auto-Update & Architecture-Aware Routing (`#138`, `#183`, `#188`):** Hardened idle Stable updates on managed installs with architecture-matched `WinGovernor.exe` / `WinGovernor-x86.exe` selection, mandatory SHA-256 verification, and rollback-safe replacement.

### Privacy and feedback
The **Feedback & Privacy** tab (`Ctrl+5`) has a form for bugs and ideas, with no account needed. If WinGovernor crashes, the form opens filled in the next time you open the window, and nothing is sent until you press **Send**. Otherwise WinGovernor shares nothing unless you opt in on first use. App names are a separate second choice. See [PRIVACY.md](PRIVACY.md) for exactly what is sent, and the same tab to change your choices or see the data waiting to be sent.

Settings such as auto-purge, auto-tamer and the watchdog are saved under `HKCU\Software\WinGovernor` and kept across reboots.

### Keyboard shortcuts

| Key | Action |
|---|---|
| `Ctrl+1` ... `Ctrl+5` | Boost / Tweaks / Hung Log / Storage / Feedback & Privacy tab |
| `Ctrl+,` | Unified Settings |
| `F5` or `Ctrl+R` | Refresh |
| `Ctrl+T` | Toggle the light / dark theme |
| `Esc` | Dismiss the notification banner |

---

## Build and run

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and Windows 10/11 (x64 or x86).

| Goal | Command |
|---|---|
| Build and launch | `Run.bat` (builds Release, then starts `bin\Release\net10.0-windows\WinGovernor.exe`) |
| Run from the CLI | `dotnet run -c Release` |
| Self-contained single-file releases | `Publish-Release.bat` → `bin\Publish\win-x64\WinGovernor.exe` and `bin\Publish\win-x86\WinGovernor-x86.exe` |

`Publish-Release.bat` publishes both architectures and writes matching `.sha256` files:

```powershell
dotnet publish WinGovernor.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o bin\Publish\win-x64
dotnet publish WinGovernor.csproj -c Release -r win-x86 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o bin\Publish\win-x86
```

### Releases
`.github/workflows/release.yml` tests, builds and publishes the exe with its checksum.

- **Nightly:** runs once a day and publishes a pre-release if `main` has changed. Its version is the last Stable version plus the number of commits since, for example `2.5.0.57`.
- **Stable:** set `<Version>` in `WinGovernor.csproj`, merge to `main`, then push the matching tag. Do not create the release by hand; the workflow does it and would fail if one exists.

```powershell
git tag v2.7.0 origin/main
```

```powershell
git push origin v2.7.0
```

### Unified CLI, MCP server, and Named-Pipe IPC (`WinGovernor.Cli`)

For full read-only telemetry plus opt-in runtime controls (`ram purge`, `boost`, `cpu tame`, `power set`) over a per-user ACL-hardened Windows Named Pipe, build `tools/WinGovernor.Cli`:

```powershell
dotnet build tools/WinGovernor.Cli -c Release
$cli = (Resolve-Path tools/WinGovernor.Cli/bin/Release/net10.0/WinGovernor.Cli.exe).Path
& $cli status --json
& $cli memory --json
& $cli mcp
```

Read-only queries fall back locally when `WinGovernor.exe` is closed. Mutating runtime controls require `WinGovernor.exe` to be running **and** the administrator-protected **Local CLI & MCP runtime controls** toggle (`HKLM\SOFTWARE\WinGovernor\LocalIpcControlEnabled`, off by default) to be enabled in **Settings** (`Ctrl+,`). See [`docs/interfaces/cli-mcp-ipc.md`](docs/interfaces/cli-mcp-ipc.md) for the complete CLI reference, exit codes, and 11-tool MCP configuration.

### Read-only diagnostics CLI and MCP

Build the separate Windows console app with the .NET 10 SDK. It runs as the
current user and can sample memory with the desktop app closed.

```powershell
dotnet build tools/WinGovernor.Diagnostics -c Release
$exe = (Resolve-Path tools/WinGovernor.Diagnostics/bin/Release/net10.0/WinGovernor.Diagnostics.exe).Path
& $exe memory --json
& $exe hangs --limit 10 --json
```

Memory sizes are in bytes. Unavailable counters are `null`, and the result
reports `ok`, `partial`, or `unavailable`. Hang history reports `missing`
when the current user has no watchdog log, `unavailable` on a read failure, and
`partial` if malformed recent entries were skipped. The default limit is 10,
with an accepted range of 1–100. Results contain the latest logged update per
episode and describe recorded history. An episode without an end event may
no longer be active. Executable paths are omitted.

For an MCP client, set the local stdio command to the absolute path of
`WinGovernor.Diagnostics.exe` and pass `mcp` as its only argument. On Windows,
clients using JSON configuration require doubled backslashes in that path.
The server exposes `get_memory_status` and `list_recent_hangs`, with the same
structured results as the CLI. It uses stdout for the protocol and exits when
the client closes stdin.

#### Linux preview

The [diagnostics previews](https://github.com/Aaradhya-Dev-Tamrakar/WinGovernor/releases)
include standalone archives for Ubuntu 24.04 x64 and Arm64. Choose the
`linux-x64` or `linux-arm64` archive and its matching `.sha256` file. For
example, on x64:

```sh
sha256sum --check WinGovernor.Diagnostics-linux-x64.tar.gz.sha256
tar -xzf WinGovernor.Diagnostics-linux-x64.tar.gz
./WinGovernor.Diagnostics memory --json
```

Run as your regular user. The command reports physical memory, available
memory, swap usage, and the kernel's 10-second memory pressure averages.
Unavailable readings appear as `null`. Watchdog history and MCP are
available on Windows.

#### macOS source preview

Download the source archive from the
[macOS diagnostics preview](https://github.com/Aaradhya-Dev-Tamrakar/WinGovernor/releases/tag/diagnostics-macos-v0.1.0).
On macOS 15 or later with the [Arm64 .NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0),
extract the archive, open a terminal in the extracted folder, and run:

```sh
dotnet run --project tools/WinGovernor.Diagnostics -c Release -- memory --json
```

The command runs as your regular user and reports physical memory, swap used,
and the physical memory occupied by compressed pages. All sizes are in bytes.

### Headless service debloat
> Unlike the app, this script does not save your original settings, so it cannot be undone automatically. Use the app's tweaks instead unless you know you want it.

To tune services without the GUI, right-click **`Run-Optimization.bat`** → **Run as administrator**. It runs `optimize-services.ps1`, which:
- disables Intel and Killer telemetry (`IntelCollectorService`, `IntelTelemetryAgent`, Killer Analytics, `Killer Network Service`);
- disables Intel System Usage Report (`ESRV_SVC_QUEENCREEK`, `USER_ESRV`, `SUR QC SAM`);
- sets `DSAService`, `AcerCCAgent`, `PresentMon`, `edgeupdate` and `GoogleUpdater` to Manual and stops them;
- leaves `chromoting` (Chrome Remote Desktop) on Automatic.

`SYSTEM_OPTIMIZATION_LOG.md` records the audit that these tweaks came from.

---

## Project structure

```
WinGovernor/
├── App.xaml / App.xaml.cs        # Theme resources, startup, single instance, newest-build relaunch
├── MainWindow.xaml / .cs         # Shell: sidebar nav, status bar, toasts, hotkeys
├── app.manifest                  # requireAdministrator, PerMonitorV2 DPI
├── WinGovernor.csproj            # net10.0-windows WPF, v2.7.0
├── Assets/                       # App icon (ico/png), logo.svg, and logo-animated.svg
├── Controls/
│   ├── SmoothScroll.cs           # Eased mouse-wheel scrolling
│   └── ToggleSwitch.xaml(.cs)    # Themed toggle switch
├── Models/                       # HungProcessRecord, MemoryMetrics, TweakItem
├── Native/
│   ├── NativeMethods.cs          # P/Invoke: ntdll, kernel32, psapi, advapi32, user32
│   ├── SystemProcessAllowlist.cs # Processes that must never be trimmed or killed
│   ├── IconHelper.cs             # Executable icon extraction
│   └── TrayIconManager.cs        # Tray icon and background mode
├── Services/
│   ├── RamOptimizerService.cs    # Working-set trim, standby purge, auto-purge watchdog
│   ├── TurboBoostService.cs      # Game/Work/Study/Call/Idle profiles and restore
│   ├── CpuOptimizerService.cs    # Hog detection and EcoQoS tamer
│   ├── PausedServices.cs         # Services a boost paused, kept until they run again
│   ├── SystemTweakService.cs     # Registry and service tweaks
│   ├── TweakSnapshot.cs          # Saves and restores the values tweaks change
│   ├── StartupManagerService.cs  # Logon scheduled task (self-healing)
│   ├── HungProcessWatchdogService.cs # IsHungAppWindow polling and events
│   ├── PowerPlanService.cs       # Power plan list and switch
│   ├── TelemetryService.cs       # Opt-in, consent-gated event queue and sender
│   ├── PendingCrash.cs           # Last crash, kept locally until the feedback form offers it
│   ├── PinTip.cs                 # When to suggest pinning to the taskbar
│   ├── UpdateService.cs          # Stable and nightly release check, SHA-256 verified self-update
│   └── ThemeService.cs           # Light/dark palettes and persistence
├── Views/                        # TurboBoostView, StartupAndTweaksView, HungLogView, StorageView, SettingsView, FeedbackView, InsiderJoinView
├── telemetry/                    # Google Apps Script receiver and its setup guide
├── Run.bat / Publish-Release.bat # Build-and-launch / release publisher
├── Run-Optimization.bat          # Admin launcher for optimize-services.ps1
├── optimize-services.ps1         # Headless service debloat
├── SYSTEM_OPTIMIZATION_LOG.md    # Audit and tuning log
├── docs/                         # Security trust boundaries, compatibility matrix & validation evidence
├── packaging/winget/             # winget-pkgs v1.6.0 submission guide
├── tools/WinGovernor.Diagnostics/# Read-only diagnostics CLI and MCP server (Windows/Linux/macOS)
├── scripts/verify.py             # CI verification gate
├── scripts/generate_winget_manifest.py # Deterministic winget-pkgs manifest generator
├── scripts/release-plan.sh       # Picks the version the release workflow publishes
├── tests/                        # xUnit & Python tests (WinGovernor.Tests, WinGovernor.Diagnostics.Tests)
├── sync.bat / sync.ps1           # Build check, secret scan, commit and push
└── .github/                      # CI and release workflows, issue and PR templates
```

---

## Contributing

See the [contributor guide](CONTRIBUTING.md), [validation roadmap](ROADMAP.md), and [security policy](SECURITY.md).

1. Open an issue with the issue template. For UI changes, add screenshots.
2. Branch off `main` as `<type>/<slug>-#<issue>`.
3. Commit through `sync.bat`. Do not use raw `git commit`. Every message must reference an issue, or the commit is refused:

```powershell
.\sync.bat -m "fix(ui): summary (#42)"
```

```powershell
.\sync.bat -PullOnly
```

```powershell
.\sync.bat -WhatIf
```

`sync.ps1` pulls with rebase, runs `dotnet build`, scans the staged diff for secrets, commits and pushes. Pass `-SkipBuild` to skip the build or `-NoPush` to commit without pushing.

4. Open a PR with the PR template, which asks for test proof and screenshots. CI (`.github/workflows/verification.yml`) runs `python scripts/verify.py`. It checks the required files, C# file integrity, that no synthetic SHAs appear, the workflows, and theme contrast. A second job builds the app on Windows and runs the tests.

---

## Code signing policy

Releases are not signed yet. On 2026-12-11, SignPath Foundation declined the application because the project does not yet have enough public adoption; WinGovernor will reapply once it does. Until then, every release ships a `.sha256` checksum that `install.ps1` and the in-app updater verify before installing. A deterministic `winget-pkgs` manifest generator is also ready in `scripts/generate_winget_manifest.py` (see [`packaging/winget/README.md`](packaging/winget/README.md)).

To verify a manual download in PowerShell, follow [Verifying your download & Windows SmartScreen](#verifying-your-download--windows-smartscreen) or compare:

```powershell
(Get-FileHash .\WinGovernor.exe -Algorithm SHA256).Hash
```

against the `WinGovernor.exe.sha256` (or `WinGovernor-x86.exe.sha256`) asset on the release page before clicking **More info** → **Run anyway** in Windows Defender SmartScreen.

If WinGovernor is accepted later, Stable releases will be signed under this policy: free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).

- **Committer, reviewer and approver:** [AaradhyaDT](https://github.com/AaradhyaDT), who maintains WinGovernor alone, reviews every change proposed by anyone else, and approves each signing request by hand.
- **What is signed:** only Stable `WinGovernor.exe` files that GitHub Actions builds from a version tag in this repository. Nightly builds are not signed.
- **Privacy policy:** [PRIVACY.md](PRIVACY.md).

---

## License

MIT. See [LICENSE](LICENSE).
