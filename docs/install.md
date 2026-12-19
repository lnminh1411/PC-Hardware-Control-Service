# Installation and maintenance

Guide for installing, configuring, and maintaining the PcHwCtl Windows service and associated tooling.

## Prerequisites

- **.NET 10 runtime**: Windows x64 runtime (.NET 10.0 Windows Desktop / Server runtime).
- **PawnIO driver**: Kernel driver installed on the system (typically already installed by FanControl for direct hardware/SMBus access).
- **Administrator shell**: PowerShell or Command Prompt with elevated privileges (`Run as Administrator`).
- **Git LFS**: the presence models (`models/yolo26x-fp16-ov/*.bin`, `models/yolo26x-depth-fp16-ov/*.bin`) are stored in LFS; publish copies them next to the exe.

## Building and publishing

The service can be built and published as a framework-dependent win-x64 binary using `scripts/publish.ps1`:

```powershell
.\scripts\publish.ps1
```

This publishes `src/PcHwCtl.Service/PcHwCtl.Service.csproj` in Release configuration (`-c Release -r win-x64 --self-contained false`) directly into `publish/` at the repository root.

## Installing the service

Run `scripts/install.ps1` from an elevated PowerShell terminal:

```powershell
.\scripts\install.ps1
```

### Available installation switches

| Switch | Description |
|---|---|
| `-SkipPublish` | Skip compiling and publishing binaries; use existing files in `publish\`. |
| `-TrustExistingData` | Keep files in `C:\ProgramData\PcHwCtl\` that a non-admin account owns (an older install leaves them owned by you). Without it the install stops and lists them, because a planted config or lasso profile would run as SYSTEM. Check the list first. |
| `-ForceConfig` | Overwrite existing `C:\ProgramData\PcHwCtl\pchwctl.json` with repository template, backing up existing file to `pchwctl.json.bak-<yyyyMMdd-HHmmss>`. |
| `-DisableFanControl` | Stop running `FanControl.exe` processes and disable autostart mechanisms (scheduled tasks, registry Run entries, and startup folder shortcuts). Disabled registry entries and shortcuts are renamed with suffix `.disabled-by-pchwctl`. |
| `-DisableOpenRGB` | Stop running `OpenRGB.exe` processes, disable scheduled tasks, rename registry Run entries and startup shortcuts with suffix `.disabled-by-pchwctl`, and stop any Windows service targeting `OpenRGB.exe` while setting its startup type to Disabled. |

### Installation actions

1. Unless `-SkipPublish` is specified, runs `publish.ps1`.
2. Stops the `PcHwCtl` service if already running (waiting up to 15 seconds), then any leftover `pchwctl` process running from the install directory (display agents would lock it).
3. Empties `C:\Program Files\PcHwCtl\` and copies the published binaries (and the presence models) into it.
4. Copies configuration template to `C:\ProgramData\PcHwCtl\pchwctl.json` if missing or if `-ForceConfig` is passed.
5. Restricts `C:\Program Files\PcHwCtl\` and `C:\ProgramData\PcHwCtl\`: owner Administrators, full control for SYSTEM and Administrators. Users can read the install directory (the display agent runs from it) but only `pchwctl.json` in the data directory (the agent reads it); the logs, state file and screenshot deletes stay private.

Safety checks, each of which stops the install:

- **Source tree:** the repository, `scripts\`, `src\`, `config\`, `models\` and `publish\` must not be writable by any account other than SYSTEM, Administrators and you, because the install builds and deploys them as SYSTEM's code. A non-system drive gives Authenticated Users Modify by default; remove it with `icacls "<repo>" /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" "%USERNAME%:(OI)(CI)F" "*S-1-5-32-545:(OI)(CI)RX"`.
- **Junctions:** neither directory may contain a junction or symlink, which the elevated permission reset and deletes would follow.
- **Planted data:** see `-TrustExistingData`.

The install empties `publish\` before building and `C:\Program Files\PcHwCtl\` before copying, so nothing from an earlier install or build survives. The service logs a `SECURITY WARNING` at start if either directory, the exe, the dll or the config is writable by a non-admin.
6. Creates or reconfigures the `PcHwCtl` service with auto-start and failure recovery (restart after 5s, 5s, 30s).
7. Handles `-DisableFanControl` and `-DisableOpenRGB` disabling logic if requested.
8. Starts the service, verifies Running status within 15 seconds, and displays service status alongside the tail of `log.txt`.

## Uninstalling the service

Run `scripts/uninstall.ps1` from an elevated PowerShell terminal:

```powershell
.\scripts\uninstall.ps1
```

### Available uninstallation switches

| Switch | Description |
|---|---|
| `-RestoreFanControl` | Restore FanControl scheduled tasks (re-enabled), startup shortcuts, and registry Run keys previously renamed with `.disabled-by-pchwctl`. |
| `-RestoreOpenRGB` | Restore OpenRGB scheduled tasks, startup shortcuts, registry Run keys, and restore OpenRGB Windows services to Automatic startup and started status. |
| `-RemoveData` | Delete `C:\ProgramData\PcHwCtl\` (including active configuration and log files). Without this switch, configuration and logs are preserved. |

### Uninstallation actions

1. Stops the `PcHwCtl` service (prompting graceful shutdown which relinquishes fans back to BIOS control).
2. Deletes the `PcHwCtl` Windows service.
3. Removes `C:\Program Files\PcHwCtl\`.
4. Retains `C:\ProgramData\PcHwCtl\` unless `-RemoveData` was specified.
5. Re-enables disabled items if `-RestoreFanControl` or `-RestoreOpenRGB` was specified.

## Configuration and logs

- **Configuration path**: `C:\ProgramData\PcHwCtl\pchwctl.json`
- **Log path**: `C:\ProgramData\PcHwCtl\log.txt` (moved to `log.old.txt` at 4 MB). The display agent logs to `%LOCALAPPDATA%\PcHwCtl\display-agent.log` of the signed-in user.
- **Other data files**: `state.txt` (state file for ESP32-Helper), `settings.json` (saved `fan zerorpm` and `rgb brightness`), `shot-deletes.txt` (pending Discord deletes), `lasso\<profile>.ini` (`lasso save`).

Editing `pchwctl.json` needs an elevated editor. The file takes `//` comments and trailing commas. `presence` and `screenshot` are off unless the config enables them, and screenshots also need the webhook's id in `screenshot.webhookIds`.

The service checks `pchwctl.json` every tick and hot-reloads valid changes to `tickMs`, `staleSensorS`, `sensors`, `curves`, `fans` and `rgb`. Other sections (`devices`, `ipc`, `feed`, `displays`, `lasso`, `power`, `vpn`, `presence`, `screenshot`) apply after a service restart; the display agent rereads the file itself, so its monitor models, camera and border settings change without one. If a newly edited configuration is invalid, the service logs the error and continues running using the last good configuration. An invalid file at start stops the service.

## Testing and diagnostics

### Console dry run

To inspect sensor detection and verify fan curve calculations without issuing write commands to hardware controllers:

```powershell
"C:\Program Files\PcHwCtl\pchwctl.exe" --console --dry-run
```

You can also list all detected sensors and their current values:

```powershell
"C:\Program Files\PcHwCtl\pchwctl.exe" --list
```

### Fan controls missing at start

A console run (`--console`) exits with code 3 when a configured fan control matches no sensor, and logs the controls it can see. The service starts anyway. It leaves that fan alone, logs `Starting without fan control(s) ...`, and checks the display adapter driver keys every 60 s. When a display driver is installed, updated or removed, it exits with code 1 and service recovery restarts it against the new driver. This covers a Windows feature upgrade: it starts services before reinstalling the GPU driver, which used to leave PcHwCtl stopped, because recovery does not act on a failed start.

### Querying the running service over IPC

When `PcHwCtl` is running as a Windows service, connect to its named pipe (`\\.\pipe\PcHwCtl`) or issue CLI IPC commands:

```powershell
"C:\Program Files\PcHwCtl\pchwctl.exe" ipc "get state"
```

Common IPC commands include:
- `ping`: Check service IPC responsiveness (`{"pong":true}`).
- `get state`: Return full JSON state of fan speeds, temperatures, curves, and RGB device states.
- `fan set <fan> <pct> [ttl]`: Apply manual speed percentage override with optional time-to-live in seconds.
- `fan release <fan>`: Release manual fan override back to configured curve.
- `rgb set <group> <#RRGGBB> [ttl]`: Apply static RGB override color.

The full command list is in [ipc.md](ipc.md). `pchwctl ipc` exits 0 on `ok:true`, 1 on `ok:false`, and 2 when the service isn't reachable or the pipe isn't held by a `pchwctl` service process in session 0.

### Camera check

`pchwctl presence-test` runs two presence checks in the current console with the installed config's `presence` section (the second shows the time once the model is warm), to tell a camera or model problem from an agent one.
