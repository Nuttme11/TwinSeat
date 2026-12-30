# TwinSeat/02 — Design Specification

**Status:** Approved  
**Date:** 2026-12-30  
**Target Host:** Windows 11 Pro + NVIDIA GeForce RTX 3070 (8 GB VRAM)  
**Target Client:** Windows 10 laptop + Moonlight (via Tailscale)  
**Stack:** C# / .NET 10 (`self-contained win-x64 .exe`) + WebView2 UI

---

## 1. Understanding Summary

- **What:** A free, self-hosted Windows utility (`TwinSeat.exe`) with a system tray icon and pixel-brutalist configuration UI.
- **Why:** Allow the user to connect remotely from a Windows 10 laptop via **Moonlight** over **Tailscale** and simultaneously work/play on the host PC without hijacking the local user's cursor, window focus, or audio.
- **Files vs Apps:** User files (`Desktop`, `Documents`, `Downloads`, `SteamLibrary`) live on one shared disk (zero hunting/copying). Browsers, Steam, Discord, and other apps launch isolated with separate profiles.
- **Network & Video:** Tailscale / LAN only, **1080p 60 FPS** via NVENC on RTX 3070.
- **Anticheat:** Bare-metal Windows 11 Pro (no Hyper-V VM).
- **Non-goals:**
  - No patching of `termsrv.dll` or Windows system binaries.
  - No custom kernel virtual display/capture drivers (reuses portable Sunshine).
  - No public internet port forwarding.
  - No HDR or 3+ simultaneous seats in MVP.

## 2. Explicit Assumptions

1. Strictly **2 seats**: Seat 1 (local physical monitor + existing **Apollo** on `:47989`) and Seat 2 (Child Session + portable **Sunshine** on `:48989+`).
2. Development and unit testing run on the Windows 10 laptop (.NET 10 SDK `10.0.401`); integration/anticheat testing runs on the Windows 11 Pro host PC.
3. **Steam** cannot run two online instances on one account simultaneously (Valve server restriction). Supported free workflows: 1 online + 1 offline, or 2 accounts via Family Sharing sharing one `SteamLibrary`.
4. **Anticheats:** Native Child Session avoids VM detection, though the strictest kernel anticheats (e.g., Vanguard / FACEIT) may still require per-game testing on the host PC (and native launch outside any sandbox).
5. **RTX 3070 (8 GB VRAM):** Two heavy modern games at once are primarily VRAM-bound; the app exposes live VRAM/GPU/NVENC telemetry and a warning above 85% VRAM.
6. No passwords/credentials stored in `config.json`; pairing uses native Moonlight/Sunshine keys and ACL-restricted Named Pipe.

## 3. Architecture & Components

Layered solution (`TwinSeat.sln`) compiled into a single self-contained `TwinSeat.exe` supporting two runtime modes: `--host` (Session 1 tray/controller) and `--seat` (Child Session runner).

```mermaid
flowchart LR
    Laptop["Laptop (Win 10)\nMoonlight"] -->|"Tailscale :48989"| ChildSun["Sunshine (Seat 2)\nports 48984-49010"]
    subgraph HostPC["Host PC (Win 11 Pro + RTX 3070)"]
        subgraph S1["Session 1 (Main PC)"]
            MainUser["Local User\n+ Apollo :47989"]
            HostAgent["TwinSeat.exe --host\n(Tray + WebView2 UI)"]
        end
        subgraph S2["Child Session (Seat 2)"]
            SeatAgent["TwinSeat.exe --seat"]
            ChildSun
            Apps["Isolated App Profiles\n(Shared Disk Files)"]
        end
        HostAgent -->|"WTSEnableChildSessions\n+ loopback RDP (60 FPS)"| S2
        HostAgent <-->|"Named Pipe\n(\\\\.\\pipe\\TwinSeatControl)"| SeatAgent
    end
```

### Modules
1. **`TwinSeat.Core`** (`net10.0`) — `AppConfig`, `ThemeConfig`, JSON persistence, port allocator, restart backoff state machine, structured logging, interfaces (`ISessionManager`, `IStreamingHostManager`, `IAppIsolationProvider`, `ITelemetryProvider`, `IRegistryTweakService`).
2. **`TwinSeat.Win32`** (`net10.0-windows`) — `wtsapi32.dll` P/Invoke (`WTSEnableChildSessions`, session enumeration), `DWMFRAMEINTERVAL` tweak with backup & 1-click rollback, loopback RDP host wrapper keeping Seat 2 compositor alive at 60 FPS, Tailscale IP detection, Windows Firewall rule helpers.
3. **`TwinSeat.Streaming`** (`net10.0`) — portable Sunshine layout manager, conflict-free config generation (`origin_web_ui_allowed = lan`, port block `48984–49010`, NVENC, virtual `audio_sink`), process lifecycle & health monitoring.
4. **`TwinSeat.Profiles`** (`net10.0`) — `CliProfileIsolationProvider` implementing `IAppIsolationProvider` (Chrome/Edge/Brave `--user-data-dir`, Firefox `-P TwinSeat -no-remote`, Discord/custom CLI profiles, Steam modes sharing `SteamLibrary`, native direct launch for anticheat games) and `.lnk` shortcut generator for `Desktop\Seat2-Apps`. Extensible for a future `SandboxieIsolationProvider`.
5. **`TwinSeat.App`** (`net10.0-windows`) — WinForms system tray + frameless/accent-framed **WebView2** host rendering the approved pixel-brutalist UI (with JS ↔ C# bridge via `WebMessageReceived` / `PostWebMessageAsJson`). Background canvas pauses when minimized to tray (~0% GPU/CPU).
6. **`TwinSeat.Tests`** (`net10.0`, xUnit) — unit tests for config validation, port allocation, Sunshine config generation, profile argument builders, shortcut specs, and restart backoff logic.

## 4. Data Flow & Daily Operation

1. **First-Run Wizard:** Verifies Win 11 Pro (`Child Sessions`), RTX 3070 / iGPU status, Tailscale IP, free ports (`48989–49010`, no conflict with Apollo `:47989`), creates `%LOCALAPPDATA%\TwinSeat\`, backs up `DWMFRAMEINTERVAL`, configures Sunshine Seat 2, creates `Desktop\Seat2-Apps` shortcuts, and optionally registers `--host` autostart.
2. **One-Click Moonlight Connect:** `--host` starts on login, brings up the Child Session via hidden un-minimized loopback RDP, launches `--seat` + portable Sunshine (`:48989`) in standby (~0% GPU load while idle). User adds `<Tailscale-IP>:48989` once in Moonlight and connects in 1 click anytime.
3. **IPC:** Host ↔ Seat communicate via ACL-restricted Named Pipe (`\\.\pipe\TwinSeatControl`) for heartbeats, restart commands, and Seat 2 GPU/audio adapter diagnostics.

## 5. Error Handling, Edge Cases & Security

- **Port collision:** Automatically probes and shifts to the next free port block and updates UI copyable address.
- **Crash recovery:** Watchdog performs up to 3 restarts with exponential backoff, then notifies via tray toast with manual restart action.
- **Sleep / resume:** Re-validates Tailscale interface, Child Session, and Sunshine liveness on `PowerModeChanged`.
- **Registry rollback:** Original `DWMFRAMEINTERVAL` value (or absence marker) backed up to `%LOCALAPPDATA%\TwinSeat\dwm-backup.json`; 1-click rollback in sidebar and tray.
- **iGPU warning:** Flags if Child Session binds to integrated graphics instead of RTX 3070.
- **VRAM limit:** Soft warning in UI & tray above 85% VRAM (6.8 / 8.0 GB).
- **Security:** Firewall rules restricted to LAN + Tailscale subnets; Named Pipe ACL restricted to the current Windows user SID.

## 6. Approved UI Specification (`TwinSeat/02` Pixel Edition)

Reference prototype saved at [ui-prototype/index.html](../ui-prototype/index.html).

- **Style:** Deep obsidian `#111313`, hairline structural grid, subtle CRT scanlines, sharp `0px` cards with corner notch brackets, customizable accent (default Acid Lime `#B5FF7C`), `{ ACTION }` bracketed CTAs, 5×7 pixel SVG wordmark `TWINSEAT/02`, segmented 16-block GPU/VRAM/NVENC meters.
- **Background:** Procedural crisp-pixel `<canvas>` with checkerboard dither, twinkling tiles, rotating pixel-art Earth, orbiting accent-tinted satellite, and horizontal data packets — paused automatically when minimized to tray.
- **Animations:** Stepped `steps()` transitions, decode/scramble reveal on tab headers, running `PIPE` bridge, blinking status cursor.
- **Tabs:** `[01] OVERVIEW`, `[02] PROFILES`, `[03] NETWORK`, `[04] WIZARD`, `[05] SETTINGS` + floating System Tray popup.
- **Personalization (`[05] SETTINGS`):** Live **RU/EN** switch, 6 accent swatches + custom color picker, outer accent frame toggle, background dimmer (`0–85%`), glass blur (`0–16px`) & card opacity (`42–98%`), pixel block size (`4/6/9px`), toggles for Globe / Grid / CRT Scanlines / Animations, 1-click Reset.

## 7. Decision Log

| ID | Decision | Alternatives Considered | Rationale |
|----|----------|-------------------------|-----------|
| D1 | Bare-metal Win 11 Pro (no VM) | Hyper-V GPU-P | Required for games with anticheats |
| D2 | No `termsrv.dll` patching | RDP Wrapper / binary patch | Stability across Windows updates, safety |
| D3 | C# / .NET 10, `self-contained win-x64 .exe` | Python / PowerShell scripts | Native WTS/WinAPI access, single-file deploy |
| D4 | Tailscale + LAN only, separate ports `48984–49010` | Public port forwarding | Security + zero conflict with Apollo `:47989` |
| D5 | Option 1: Child Session + portable Sunshine + `IAppIsolationProvider` | 2nd Windows user; immediate Sandboxie | Shared files live with zero sync lag; extensible to Sandboxie later |
| D6 | Standby Seat 2 started by `--host` autostart | On-demand via main Apollo | True 1-click Moonlight connect without disturbing Seat 1 |
| D7 | Backed-up `DWMFRAMEINTERVAL` + user-SID Named Pipe ACL | Manual reg edits / open pipe | Safe rollback & local privilege hygiene |
| D8 | Pixel-brutalist UI with live Canvas/Glass/i18n | Standard Fluent UI | Approved directly from user's uploaded style reference |
| D9 | WinForms Tray + WebView2 UI bridge (paused when hidden) | Pure WPF `WriteableBitmap` | 1:1 fidelity with approved HTML/Canvas/Glass UI, zero idle GPU cost |
| D10 | GitHub Releases auto-update + SHA-256 verification + Actions CI | Manual exe copying / Velopack | Free, zero extra infra; push tag `v*` → release auto-builds & apps auto-notify/update |

## 8. GitHub Releases Auto-Update

- **CI Pipeline (`.github/workflows/release.yml`):** Push tag `v*` → `dotnet test` → publish single-file `win-x64` `TwinSeat.exe` → generate `SHA256SUMS.txt` → publish GitHub Release with both assets.
- **In-App Updater (`TwinSeat.Core.Updates`):** Queries `https://api.github.com/repos/{owner}/{repo}/releases/latest`, compares SemVer, downloads release asset to `%LOCALAPPDATA%\TwinSeat\updates\`, verifies **SHA-256** checksum before swap, and executes a detached self-swap script (backs up previous binary to `.bak`, replaces `TwinSeat.exe`, relaunches).
- **UI Surfacing:** Update badge in top bar, `Check Updates` button in `[05] SETTINGS`, and tray menu entry. Repo slug (`owner/repo`) is configured in `config.json` / Settings so the user just plugs in their GitHub repo once.

## 9. Testing Strategy

1. **Automated Unit Tests (`xUnit` on laptop):** Config serialization & migration, port block finder, Sunshine config generator, CLI profile args & `.lnk` builder, restart backoff state machine, DWM backup/restore state logic.
2. **Host PC Smoke Checklist (Win 11 Pro + RTX 3070):**
   - Child Session startup without flickering or hijacking Seat 1 / Apollo.
   - Connect from Win 10 laptop via Moonlight over Tailscale at `1080p 60 FPS`.
   - Simultaneous mouse/keyboard/gamepad input and separated audio.
   - Verify shared files + isolated Chrome/Firefox/Steam instances.
   - Test target anticheat games and record VRAM/GPU usage.
