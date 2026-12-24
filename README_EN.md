# Poolians Assistant (Pool 2D Trajectory Overlay)

[中文](README.md) | **English**

[![License: GPL v3](https://img.shields.io/badge/License-GPLv3-blue.svg)](LICENSE)
[![Releases](https://img.shields.io/github/v/release/bytedot/poolians-SoWhat)](https://github.com/bytedot/poolians-SoWhat/releases)

An external trajectory overlay for **Pool 2D (Poolians)** powered by the game's native physics engine (currently **v4.1.0**). It reads table state exclusively via `ReadProcessMemory`—no DLL injection, no writing to the game process, and no modification of game files. Solo-practice auto-shot interacts solely via standard simulated mouse input.

## Core Features

- **Native Physics Prediction**: Automatically locates the decrypted `game.dll` table module (both disk-loaded and memory-loaded) and struct layout, copies it read-only into the same virtual address in this 32-bit process, and runs the game's fixed-point physics stepper (`1/960` s/step, supporting both standalone and inlined physics blocks) until all balls stop (~15–25 ms per shot). Automatically rebuilds the physics world after a new rack and binds directly to native `msvcrt.dll` for fast, thread-safe parallel simulation.
- **Target-Ball Auto-Shot (v4.0.0, Solo Practice Tables Only)**: Press `F6` to click a target ball; a multi-threaded native-physics planner evaluates 2,000–9,000 aim/power candidates (scoring tolerance window, shot simplicity, scratch avoidance, 8-ball safety, next-ball position, and perturbation robustness). Press `F7` to auto-aim, pull back, and re-verify against the live cue state before release.
- **Full Shot Modeling**: Accurately computes initial velocity and spin for tip offset (English / follow / draw), cue elevation, and automatic obstacle-avoidance cue lifting.
- **Real-Time & Preview Power**: Predicts live shot power from pullback distance while pulling back the cue; falls back to an adjustable preview power before pullback or in stroke-speed mode.
- **Smart Visibility & Fallback**: Renders only when the game is foregrounded, the table is visible, and the cue is active. Automatically falls back to an approximate geometric mode (with status shown at the top; target-ball auto-shot is disabled in fallback mode) if a game update breaks matching or the target address is occupied.

## Usage

1. Download the latest `PoolOverlay.exe` from [Releases](https://github.com/bytedot/poolians-SoWhat/releases).
2. Double-click to run (either before or after launching the game). The overlay appears automatically when aiming at a table.

### Target-Ball Auto-Shot (F6 / F7, Solo Practice Only)

1. Press **F6** (or use the tray menu) to enter selection mode—object balls on the table are circled. **Left-click** the ball you want to pot (press **F6** again or **right-click** to cancel).
2. The planner searches for the optimal route (typically 0.3–3 seconds), draws the full predicted trajectory, and shows the shot type (direct / bank / kick / secondary kiss) and power % at the top. Press **F6** to pick a different ball if desired.
3. Press **F7** to execute the shot (~0.2 s, or ~1 s if aiming was locked by clicking/scrolling). Before releasing, the program reads the live cue state (direction, elevation, lift, pullback distance) and re-simulates to confirm the pot, refining nearby or aborting if anything mismatches.
4. Real mouse input is temporarily intercepted during the stroke to prevent accidental release; **move the mouse or press any mouse button to cancel safely** (the cue is pushed back before releasing the left button so it will not misfire).

> **Scope & Limitations**:
> - **Enabled strictly on solo practice tables** (self vs. self, local players, or practice bots; excludes online multiplayer and coin/betting bots). Fails closed whenever the table type cannot be verified.
> - Requires **pullback-distance power mode** (not supported in stroke-speed mode).
> - Uses your current spin (tip offset) and elevation settings; does not automatically add spin or enforce ball-group rules.
> - Prompts you to choose another ball if no pottable route exists for the selected ball.

### Overlay Legend

| Visual | Meaning |
| --- | --- |
| Solid white line + white circle | Cue ball path to the first object ball; the circle marks cue ball position at impact |
| Solid yellow line + dashed circle | Full path of the first object ball (including cushion rebounds and spin curve) and resting position |
| Dashed blue line + dashed circle | Post-collision cue ball path (including English / follow / draw) and resting position |
| Green circle | Pockets where any ball is predicted to drop (including secondary carom balls), or hovered/selected target ball in selection mode |
| Top status text | Current power (live pullback or preview), or planned shot type, power %, and auto-shot status |

### Hotkeys & Tray Menu

- **F6**: Enter / cancel target-ball selection mode (solo practice tables only)
- **F7**: Execute planned auto-shot
- **F8**: Toggle overlay visibility
- **F9 / F10**: Adjust preview power −/+ 5% (default `100%`; `20%–100%` presets also available in the tray menu)
- **System tray menu**: Toggle exact physics simulation, show full paths for other struck balls (enabled by default), choose preview power, ball selection (`F6`), execute planned shot (`F7`), or exit
- **Status tooltip**: Hover over the tray icon to check status (waiting for game / locating table / connected, etc.)

> **Power Note**: In pullback mode, pulling back to ~53% (~60% on break) already reaches maximum power (`4.09 m/s`; break `4.59 m/s`), and the overlay updates live to match the exact release outcome. In stroke-speed mode, release speed cannot be known ahead of time, so preview power is used.

## Changelog

- **v4.1.0 (2026-12-23)**: Adapted to the 2026-12-23 game update—scans private memory for memory-loaded `game.dll`, supports address-derived pointer-list decoding, auto-probes shifted table struct offsets, and executes the inlined physics step block via a local-copy trampoline. Features and usage remain identical to v4.0.0.
- **v4.0.0 (2026-12-15)**: Added solo-practice **Target-Ball Auto-Shot** (`F6` route search + `F7` verified mouse-simulated stroke), multi-threaded native physics batch simulation with direct `msvcrt.dll` CRT binding, automatic physics engine rebuild after re-racking, and compatibility verified with the 2026-12-11 game update.

See [Releases](https://github.com/bytedot/poolians-SoWhat/releases) for full release notes.

## Building from Source

Run `build.bat` (uses Windows' built-in .NET Framework 4 compiler `csc.exe` with `/platform:x86 /unsafe+` to compile `PoolOverlay.cs` and `AutoShot.cs`) to build the 32-bit `PoolOverlay.exe`.

## Notes & Disclaimer

- `F6–F10` are registered as global hotkeys while running and will not be received by other applications. If `F6` or `F7` is already taken by another app, a tray notification warns you and you can trigger them from the tray menu instead.
- If the overlay falls back to approximate mode due to an address conflict, restarting `PoolOverlay.exe` usually resolves it. Because the game frequently strengthens protections (packing, RTTI removal, encryption, memory-loaded modules), future game updates may require re-adaptation.
- Provided **strictly for educational, research, and personal offline practice purposes**. Using assistant tools in online matches may violate the game's Terms of Service (ToS) or anti-cheat policies and risk account penalties; **you assume all risks and responsibilities**.
- Not affiliated with or endorsed by Poolians / Pool 2D or its developers/publishers. All trademarks and copyrights belong to their respective owners.
- Provided **"AS IS"**, without warranty of any kind (see Sections 15–16 of [LICENSE](LICENSE)).

## Copyright & License

Copyright © 2026 bytedot (bztg.org)

Licensed under the **GNU General Public License v3.0 (GPL-3.0)**. See [LICENSE](LICENSE) for details.
