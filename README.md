# OLED Shield

A lightweight Windows background utility that protects OLED displays from burn-in by gently dimming static screen elements such as taskbars, HUDs, and fixed window regions.

It is designed for both gaming and everyday use, with minimal impact on system performance and responsiveness.

![OLED Shield](docs/OLED_Shield_LQClDXgKgR.png)

## Features

- **Mask-based dimming**: place PNG masks (including non-rectangular shapes with alpha) or built-in geometric shapes over the parts of the screen that stay static.
- **Live Preview editor**: position, resize, and reorder layers on top of a screenshot of your desktop, with zoom/pan and 20-step Undo/Redo.
- **Edge Softness and Edge Falloff**: smooth feathered edges so dimmed regions blend naturally into the picture.
- **Hover Reveal**: independent layers can fade out when the cursor approaches them, so you can still read what is underneath.
- **Per-app profiles**: separate profiles that adapt to different applications and switch automatically based on the active window.
- **Works over borderless fullscreen games**: a native click-through overlay that never takes focus or intercepts input.
- **Global toggle hotkey**: turn dimming on or off from anywhere.
- **Multi-monitor and per-monitor DPI**: choose the target display; the overlay is resized and re-baked automatically.
- **HDR aware** rendering.
- **Screenshot-safe**: optionally excludes the overlay from screenshots, the Snipping Tool, and screen recordings.
- **Tray-first**: starts minimized to the system tray and shows its active/paused state in the tray icon.
- **Near-zero idle cost**: the overlay is baked once on the GPU, so a static overlay uses about 0% CPU/GPU while idle.

## Requirements

- Windows 10 or Windows 11 (x64)
- A GPU with Direct3D 11 support

Release builds are self-contained, so no separate .NET runtime installation is needed.

## Installation

1. Download the latest build from the [Releases](https://github.com/V1olence/OLED-Shield/releases) page.
2. Extract it and run `OLED Shield.exe`.

## Usage

1. Open the settings window and choose the target monitor.
2. Create or select a profile, then open the Live Preview editor.
3. Add layers (PNG masks or built-in shapes), position them over the static elements you want to protect, and adjust opacity, Edge Softness, and Edge Falloff.
4. Save. The overlay is baked and applied immediately.
5. Toggle dimming at any time with the global hotkey or from the tray icon.

Application data (`config.json`, profiles, baked overlays, and masks) is stored in a folder you can open or change from **Application Settings**.

## Building from source

Requirements: Windows, [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
git clone https://github.com/V1olence/OLED-Shield.git
cd OLED-Shield
dotnet build "OLED Shield.slnx" -c Release
dotnet test
```

To produce a single-file, self-contained `win-x64` build:

```powershell
dotnet publish "OLED Shield/OLED Shield.csproj" -c Release
```

## Contributing

Bug reports and feature ideas are welcome via GitHub Issues. Pull requests may require agreeing to a Contributor License Agreement (CLA) before they can be merged, so please open an issue to discuss changes first.

## License

Copyright (C) 2026 V1olence (https://github.com/V1olence)

OLED Shield is free software licensed under the **GNU General Public License v3.0 or later** (GPL-3.0-or-later). See [LICENSE](LICENSE) for the full text. It comes with ABSOLUTELY NO WARRANTY.

Third-party components and their licenses are listed in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).

## Disclaimer

OLED Shield is an independent overlay utility. It does not read game memory, inject into processes, or automate gameplay. As with any overlay, check the rules of the games you play, especially titles with strict anti-cheat systems.
