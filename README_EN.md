# Pool 2D - Poolians Trajectory Assistant v2 (Native Game Physics Prediction)

[中文](README.md) | **English**

[![License: GPL v3](https://img.shields.io/badge/License-GPLv3-blue.svg)](LICENSE)

Download `PoolOverlay.exe` from [Releases](https://github.com/bytedot/Poolians-Assistant/releases) and double-click to run (it can be launched either before or after starting the game). Once you enter a table and the cue stick appears for aiming, the overlay displays automatically:

| Visual | Meaning |
| --- | --- |
| Solid white line + white circle | Cue ball path to the first object ball; the white circle marks the cue ball position at impact |
| Solid yellow line + dashed circle | Full trajectory of the first object ball (including cushion rebounds and spin-induced curve) and its resting position |
| Dashed blue line + dashed circle | Full post-collision cue ball path (including English / follow / draw effects) and its resting position |
| Green circle | Pockets where any ball will drop (including carom / secondary balls knocked in) |
| Top status text | Current preview shot power |

- **F8**: Show / hide overlay; **F9 / F10**: Decrease / increase preview power by 5% (20%–100% presets are also available in the system tray menu)
- **System tray menu**: Toggle exact native physics simulation, show full trajectories for secondary struck balls, set preview power, and exit
- Automatically hides when the game is not in the foreground, while balls are moving, or when no cue stick is active

## How Precision Works
- Predictions directly invoke the **game's own physics code**: this 32-bit process makes a read-only copy of the decrypted `game.dll` from the game process into the same virtual address inside its own address space, and runs the game's fixed-point physics stepper (`1/960` s per step) from the live fixed-point table snapshot until all balls come to rest.
- Tip offset (English / spin) and cue elevation angle are converted into initial cue ball linear and angular velocities using the exact same formulas and clamping limits as the game's shot builder.
- **Verification**: Replayed against 4 recorded real shots (center ball, side spin, draw, and elevated cue). Final resting coordinates of all 16 balls matched the game **bit-for-bit (0 error)**, with identical pocketed balls; a full simulation takes roughly 15–25 ms.

## The Only Unknown: Shot Power
In-game shot power is determined by the cue stroke velocity at the moment of release (max `4.09 m/s`, break shot `4.59 m/s`) and cannot be known beforehand. Therefore, the overlay displays the outcome for the selected **preview power**; the closer your actual stroke matches the preview power, the more accurate the prediction.

## Safety & Limitations
- Uses `ReadProcessMemory` exclusively—no DLL injection, no writing to the game process, and no modification of any game files.
- Physics function offsets target the current game version. If a game update breaks signature matching, the overlay automatically falls back to an approximate geometric mode (the reason is displayed at the top).
- If the address range required by the game module happens to be occupied in this process, it also falls back to approximate mode (restarting `PoolOverlay.exe` usually resolves this).
- `F9` and `F10` are registered as global hotkeys while running, so other applications will not receive those keys during that time.
- Intended only for practice / solo tables; using assistant tools in online matches may violate the game's rules.

## Building from Source
Run `build.bat` (uses Windows' built-in .NET Framework 4 compiler `csc.exe`) to compile the 32-bit `PoolOverlay.exe`.

## Disclaimer
- This project is provided **strictly for educational, research, and personal offline practice purposes**. It must not be used to gain an unfair advantage in competitive play, for commercial purposes, or in any manner that violates applicable laws or regulations.
- Using this tool in online or multiplayer matches may violate the game's Terms of Service (ToS) or anti-cheat policies and may result in account suspension or other penalties. **You assume full responsibility and all risks associated with using this software**; the author disclaims any direct or indirect liability.
- This project is not affiliated with, endorsed by, or associated with Poolians / Pool 2D or its developers/publishers. All game names, module names, trademarks, and copyrights belong to their respective owners.
- This software is provided **"AS IS"**, without warranty of any kind, express or implied (see Sections 15–16 of [LICENSE](LICENSE)).

## Copyright & License
Copyright © 2026 bytedot (bztg.org)

This project is licensed under the **GNU General Public License v3.0 (GPL-3.0)**. You are free to use, study, modify, and redistribute this software under the terms of the GPL-3.0, provided that any modified or derivative works are also licensed under GPL-3.0 and retain the original copyright and license notices. See the [LICENSE](LICENSE) file for the full text.
