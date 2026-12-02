# Poolians Assistant (Pool 2D Trajectory Overlay)

[中文](README.md) | **English**

[![License: GPL v3](https://img.shields.io/badge/License-GPLv3-blue.svg)](LICENSE)
[![Releases](https://img.shields.io/github/v/release/bytedot/poolians-SoWhat)](https://github.com/bytedot/poolians-SoWhat/releases)

An external trajectory overlay for **Pool 2D (Poolians)** powered by the game's native physics engine. It reads table state exclusively via `ReadProcessMemory`—no DLL injection, no writing to the game process, and no modification of game files.

## Core Features

- **Native Physics Prediction**: Copies the decrypted `game.dll` read-only into the same virtual address in this 32-bit process and runs the game's fixed-point physics stepper (`1/960` s/step) until all balls stop (~15–25 ms per shot).
- **Full Shot Modeling**: Accurately computes initial velocity and spin for tip offset (English / follow / draw), cue elevation, and automatic obstacle-avoidance cue lifting.
- **Real-Time & Preview Power**: Predicts live shot power from pullback distance while pulling back the cue; falls back to an adjustable preview power before pullback or in stroke-speed mode.
- **Smart Visibility & Fallback**: Renders only when the game is foregrounded, the table is visible, and the cue is active. Automatically falls back to an approximate geometric mode (with status shown at the top) if a game update breaks matching or the target address is occupied.

## Usage

1. Download the latest `PoolOverlay.exe` from [Releases](https://github.com/bytedot/poolians-SoWhat/releases).
2. Double-click to run (either before or after launching the game). The overlay appears automatically when aiming at a table.

### Overlay Legend

| Visual | Meaning |
| --- | --- |
| Solid white line + white circle | Cue ball path to the first object ball; the circle marks cue ball position at impact |
| Solid yellow line + dashed circle | Full path of the first object ball (including cushion rebounds and spin curve) and resting position |
| Dashed blue line + dashed circle | Post-collision cue ball path (including English / follow / draw) and resting position |
| Green circle | Pockets where any ball is predicted to drop (including secondary carom balls) |
| Top status text | Current power: live pullback power while pulling back, otherwise preview power |

### Hotkeys & Tray Menu

- **F8**: Toggle overlay visibility
- **F9 / F10**: Adjust preview power −/+ 5% (default `100%`; `20%–100%` presets also available in the tray menu)
- **System tray menu**: Toggle exact physics simulation, show full paths for other struck balls (enabled by default), choose preview power, or exit
- **Status tooltip**: Hover over the tray icon to check status (waiting for game / locating table / connected, etc.)

> **Power Note**: In pullback mode, pulling back to ~53% (~60% on break) already reaches maximum power (`4.09 m/s`; break `4.59 m/s`), and the overlay updates live to match the exact release outcome. In stroke-speed mode, release speed cannot be known ahead of time, so preview power is used.

## Building from Source

Run `build.bat` (uses Windows' built-in .NET Framework 4 compiler `csc.exe`) to compile the 32-bit `PoolOverlay.exe`.

## Notes & Disclaimer

- `F9` and `F10` are registered as global hotkeys while running and will not be received by other applications.
- If the overlay falls back to approximate mode due to an address conflict, restarting `PoolOverlay.exe` usually resolves it.
- Provided **strictly for educational, research, and personal offline practice purposes**. Using assistant tools in online matches may violate the game's Terms of Service (ToS) or anti-cheat policies and risk account penalties; **you assume all risks and responsibilities**.
- Not affiliated with or endorsed by Poolians / Pool 2D or its developers/publishers. All trademarks and copyrights belong to their respective owners.
- Provided **"AS IS"**, without warranty of any kind (see Sections 15–16 of [LICENSE](LICENSE)).

## Copyright & License

Copyright © 2026 bytedot (bztg.org)

Licensed under the **GNU General Public License v3.0 (GPL-3.0)**. See [LICENSE](LICENSE) for details.
