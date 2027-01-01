# WinGovernor CLI, Stdio MCP Server, and Local IPC

`WinGovernor.Cli` is the unified unprivileged command-line interface and stdio Model Context Protocol (MCP) server for WinGovernor. It communicates with the elevated `WinGovernor.exe` host over a per-user local Windows Named Pipe (`WinGovernor.Core`) and falls back selectively to unprivileged local read-only telemetry when `WinGovernor.exe` is closed.

---

## 1. Architecture Overview

```
AI Client / Terminal (Standard User)
   │
   ├── CLI subcommands (`WinGovernor.Cli <cmd> [--json]`)
   └── Stdio MCP (`WinGovernor.Cli mcp`, JSON-RPC on stdout, logs strictly on stderr)
           │
           ▼
   WinGovernorClient (`tools/WinGovernor.Cli`)
     ├── Primary: NamedPipeIpcClient (`\\.\pipe\WinGovernor.Ipc.v1.<user-sid>`)
     │      │  4-byte little-endian length-prefixed UTF-8 JSON frames (max 1 MiB)
     │      ▼
     │   WinGovernor.exe (Elevated Host)
     │      └── NamedPipeIpcServer → IpcMethodRouter (fail-closed gate) → Backend
     │
     └── Fallback (read-only only when pipe returns `NotRunning`):
         LocalReadOnlyFallback (unprivileged memory, hang JSONL, power plans, 150ms CPU delta)
```

- **Protocol:** Length-prefixed UTF-8 JSON frames (`ProtocolVersion = 1`, `MaxMessageBytes = 1 MiB`) defined in `tools/WinGovernor.Core/IpcProtocol.cs`.
- **Selective offline fallback:** When `WinGovernor.exe` is not running (`IpcErrorCodes.NotRunning`), read-only inspection commands (`status`, `memory`, `cpu`, `hangs`, `boost status`, `power list`) automatically degrade to `LocalReadOnlyFallback` (`source: local-fallback`).
- **Strict IPC-only operations:** `tweaks list` and all four mutating runtime control commands (`ram purge`, `boost start/stop`, `cpu tame`, `power set`) **never** fall back locally and always return `NotRunning` (CLI exit code `4`, MCP `McpException`) when `WinGovernor.exe` is closed.

---

## 2. Trust Boundaries & Privacy Invariants

1. **Per-User Hardened Named Pipe ACL (`NamedPipeIpcServer.CreatePipeSecurity`):**
   - Pipe name is scoped to the current user SID: `WinGovernor.Ipc.v1.<sanitized-user-sid>`.
   - Explicit `Deny FullControl` to `NetworkSid` (blocks remote SMB/network named-pipe access).
   - `Allow ReadWrite` to the current Windows user SID **without** `CreateNewInstance` (prevents unelevated pipe-instance squatting/hijacking).
   - `Allow FullControl` to `BuiltinAdministrators` and `LocalSystem`.
   - Clients connect with `PipeOptions.CurrentUserOnly`.

2. **Opt-In Mutating Runtime Controls (Fail-Closed):**
   - All mutating RPC methods (`ram.purge`, `boost.set`, `cpu.tame`, `power.set`) are gated by the administrator-owned registry setting `HKLM\SOFTWARE\WinGovernor\LocalIpcControlEnabled`, which defaults to **off (`0`)**.
   - Standard users cannot modify `HKLM\SOFTWARE\WinGovernor`.
   - When disabled (or if reading the gate throws), `IpcMethodRouter` fails closed with `IpcErrorCodes.ControlDisabled` (CLI exit `3`, MCP `McpException` directing the user to enable **Local CLI & MCP runtime controls** in WinGovernor Settings).

3. **Privacy Omission & Error Sanitization:**
   - `CpuHogDto` (`cpu.status`) and `HangRecordDto` (`hangs.list`) intentionally omit full executable paths (`executablePath` is stripped when parsing `hung_process_log.jsonl`).
   - Router error messages sanitize argument validation failures and internal errors so local file paths and stack traces are never returned over IPC or MCP.

4. **Stdio MCP Stream Purity:**
   - `WinGovernor.Cli mcp` clears default logging providers, configures `ConsoleLogger` with `LogToStandardErrorThreshold = LogLevel.Trace`, and suppresses hosting status messages so `stdout` carries exclusively valid JSON-RPC frames.

---

## 3. CLI Reference

### Global Options

| Flag | Description |
| --- | --- |
| `--json` | Emit deterministic camelCase JSON (`IpcJson.Options`) to `stdout`; structured error JSON to `stderr` on failure. |
| `--pipe <name>` / `--pipe=<name>` | Override the default per-user named pipe identifier. |
| `-h`, `--help` | Print CLI usage and exit `0`. |
| `--version` | Print `WinGovernor.Cli` version and exit `0`. |

### Commands

| Command | IPC Method | Mutating | Offline Fallback | Description |
| --- | --- | --- | --- | --- |
| `status [--json]` | `system.status` | No | Yes | Overall runtime state, hardware metrics, boost profile, active power plan, automation flags. |
| `memory [--json]` | `memory.status` | No | Yes | Physical, in-use, standby cache, free, and available memory breakdown. |
| `cpu [--top 1-50] [--json]` | `cpu.status` | No | Yes | Overall CPU utilization and top CPU-consuming processes (default `--top 5`). |
| `hangs [--limit 1-100] [--json]` | `hangs.list` | No | Yes | Recent deduplicated hang episodes from `hung_process_log.jsonl` (default `--limit 10`). |
| `boost status [--json]` | `boost.status` | No | Yes | Active boost profile and list of available profiles. |
| `boost start <profile> [--json]` | `boost.set` | **Yes** | No | Activate a boost profile (`game`, `work`, `study`, `call`, `idle` or `GameMode`..`IdleMode`). |
| `boost stop [--json]` | `boost.set` | **Yes** | No | Stop the active boost profile (sets `None`). |
| `power list [--json]` | `power.list` | No | Yes | List Windows power plans and mark the active scheme. |
| `power set <guid\|name> [--json]` | `power.set` | **Yes** | No | Switch active Windows power plan by GUID or display name. |
| `tweaks [list] [--json]` | `tweaks.list` | No | No | List WinGovernor system tweaks and applied/backup state (requires app running). |
| `ram purge [--mode standby\|full] [--json]` | `ram.purge` | **Yes** | No | Purge standby list (`standby`, default) or standby + working sets (`full`). |
| `cpu tame [--threshold 1-95] [--json]` | `cpu.tame` | **Yes** | No | Throttle background CPU hogs above threshold percent (default `--threshold 4`). |
| `mcp [--pipe <name>]` | *(stdio MCP)* | Mixed | Read-only only | Start the stdio MCP server (`wingovernor` v`1.0.0`). |

### Exit Codes

| Exit Code | Meaning |
| --- | --- |
| `0` | Success |
| `1` | Runtime or IPC error (`InternalError`, `Timeout`, protocol error) |
| `2` | Usage or invalid argument error |
| `3` | `ControlDisabled` (opt-in runtime controls disabled) or `ElevationRequired` |
| `4` | `NotRunning` (`WinGovernor.exe` is not running and command does not support offline fallback) |

---

## 4. MCP Server Configuration & Tool Catalog

`WinGovernor.Cli mcp` exposes MCP server `"wingovernor"` (version `"1.0.0"`) over stdio.

### Example Client Configuration (`mcp.json` / Claude Desktop / Cursor)

```json
{
  "mcpServers": {
    "wingovernor": {
      "command": "C:\\Program Files\\WinGovernor\\WinGovernor.Cli.exe",
      "args": ["mcp"]
    }
  }
}
```

When running directly from a source build:

```json
{
  "mcpServers": {
    "wingovernor": {
      "command": "dotnet",
      "args": ["run", "--project", "tools/WinGovernor.Cli/WinGovernor.Cli.csproj", "-c", "Release", "--", "mcp"]
    }
  }
}
```

### Exposed MCP Tools (11 Total)

| Tool Name | Mode | Arguments (Defaults) | Description |
| --- | --- | --- | --- |
| `get_system_status` | Read-only | *(none)* | Overall WinGovernor runtime status, memory/CPU metrics, boost profile, and active power plan. |
| `get_memory_status` | Read-only | *(none)* | Physical, standby cache, in-use, and free memory breakdown. |
| `get_cpu_status` | Read-only | `topCount` (`5`, range `1–50`) | Overall CPU utilization and top process consumers (no executable paths). |
| `list_recent_hangs` | Read-only | `limit` (`10`, range `1–100`) | Recent deduplicated hang episodes (no executable paths). |
| `get_boost_status` | Read-only | *(none)* | Current active boost profile and available profiles. |
| `list_power_plans` | Read-only | *(none)* | Available Windows power plans and active scheme indicator. |
| `list_tweaks` | Read-only | *(none)* | Known WinGovernor system tweaks and applied/backup status (requires app running). |
| `purge_ram` | **Mutating** | `mode` (`"standby"` or `"full"`) | Trigger on-demand RAM purge. Requires opt-in runtime controls enabled. |
| `set_boost_profile` | **Mutating** | `profile` (required: `None` or profile name/alias) | Start or stop a WinGovernor boost profile. Requires opt-in runtime controls enabled. |
| `tame_cpu_hogs` | **Mutating** | `minCpuThreshold` (`4.0`, range `1.0–95.0`) | Throttle background CPU hogs above threshold. Requires opt-in runtime controls enabled. |
| `set_power_plan` | **Mutating** | `plan` (required: GUID or display name) | Switch active Windows power plan. Requires opt-in runtime controls enabled. |

---

## 5. Relationship to `WinGovernor.Diagnostics`

- `tools/WinGovernor.Diagnostics` (`wingovernor-diagnostics`) remains the standalone, minimal, **strictly read-only** diagnostics companion for memory status and hang history, including cross-platform Linux and Apple Silicon macOS memory reporting without requiring `WinGovernor.exe` or IPC.
- `tools/WinGovernor.Cli` (`wingovernor`) is the full Windows unified CLI and 11-tool MCP server connecting to the live `WinGovernor.exe` named-pipe host (with opt-in mutating controls and unprivileged read-only offline fallback).
