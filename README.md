# Zimam (زمام) — Broadcast Control & Monitoring Engine

A lightweight, portable, plugin-based broadcast control system built with C# (.NET 10), ASP.NET Core SignalR, and WebView2.

## Key Features
- **Plugin Architecture (`Zimam.Abstractions`):** Drop compiled device `.dll` drivers into `/Plugins` with zero changes to the host.
- **3-Pillar Device Design:** Standardized **Control**, **Monitor** (with alarm levels), and **Management** tabs for every device.
- **Bilingual UI (AR / EN):** Instant RTL/LTR language switching and offline-bundled SignalR assets.
- **OB Van Safety:** Starts in **Safe Mode (Monitor-Only)** by default and records every command to `tx_audit.log`.

## Included Drivers
- **HyperDeck (`Zimam.Driver.HyperDeck`):** TCP `9993` transport control, live timecode/slot telemetry, and FTP clip list/rename/download/upload with progress bar.
- **FOR-A FA-505 (`Zimam.Driver.ForaFA505`):** TCP `50011` 5-channel video/color shading and preset recall.
- **Evertz Quartz Router (`Zimam.Driver.EvertzQuartz`):** TCP `4000` (often `23` — check the frame's port setup).
  - XY panel with source/destination **names**, any router size (16 per bank, up to 1024), multi-level takes, TAKE confirmation showing names.
  - Full tally sync on every (re)connect, multi-level `.U` updates split per level, thread-safe sending.
  - **Router configuration editor** (Management tab): size, level letters and level names; inline name editing; **import names from a WinSetup `.qrs` file**; read names from the router (`.RS`/`.RD`); export as JSON.
  - Names live only in Zimam (`quartz_<DeviceId>.json` next to the exe) — editing them never touches the router, so it is allowed in Safe Mode.
  - Lock / unlock and salvos. Verify the lock syntax against your controller's Quartz protocol revision before using it on air.
  - Test without hardware: `python tools/quartz_sim.py --port 4000 --size 32 --levels V`
