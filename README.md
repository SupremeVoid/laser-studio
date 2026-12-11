<p align="center"><img src="assets/icon.svg" width="96" alt="Laser Studio icon"></p>

<h1 align="center">Laser Studio</h1>

<p align="center">A lightweight, free Windows app for the <b>Hanboost T1 / T1 Pro</b> laser engraver (500 mW and 1.6 W modules).<br>
USB, no account, no cloud, no install.</p>

![Laser Studio: rounded frame and compass rose placed on a basswood coaster](docs/images/design.png)

## Features

- **Connects over USB on its own.** It recognises the CH340 port and handles the board's reboot-on-open handshake. A built-in **simulator** lets you try everything without hardware.
- **Design on the real 55 × 55 mm bed:**
  - images (dithering, grayscale), SVG import, editable text and G-code
  - shapes by exact measurement: rounded or chamfered corners, polygons, stars, arcs
  - resize and rotate with handles on the canvas, or type exact values in the *Object* tab
  - undo/redo, copy/paste, arrow-key nudging, per-object lock and an *include in job* switch
- **Place your material.** The machine can't see the workpiece, so you set it yourself: typed in, dragged, or taken from corners you jog the head to. Anything that would burn **outside the material** is shown in red, warned about, and needs an extra confirmation.
- **Profiles for both modules.** They hold the laser settings, image settings and a material preset. Calibration test patterns help you find good values.
- **Project files (`.lsproj`)** bundle graphics, profiles, material and placement. A **graphics library** with built-in artwork is included.
- **Safety first:** dry run by default, a red **START** with a checklist and arming delay, a power cap per module, bounds and program checks, Pause / Stop / **E-STOP** (Esc), watchdog and presence check.
- **Live progress:** head position, burned path, percentage, elapsed and remaining time.

<p align="center"><img src="docs/images/dry-run.gif" width="720" alt="Dry run in the simulator with live progress"></p>

![Warning when the engraving leaves the material](docs/images/material-warning.png)

## Download

Get `LaserStudio-<version>-win-x64.exe` from the **[Releases](https://github.com/SupremeVoid/laster-studio/releases/latest)** page, put it in a folder of its own and run it
(Windows 10/11 x64). It is a single self-contained file: no installation, no .NET runtime needed. Settings, profiles
and the library are kept in a `data` folder next to the exe.

> ⚠ **Class 4 laser.** Wear 445 nm safety glasses (OD4+), never leave a running job unattended (the machine has no flame sensor),
> and keep an extinguisher within reach. To cut power instantly, unplug the lower (power) USB-C cable.

Read the **[user guide](docs/USER_GUIDE.md)** for the workflow, profiles and safety design. What changed: **[CHANGELOG.md](CHANGELOG.md)**.

## Build from source

Requires Windows and the [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0).

```powershell
dotnet test tests/LaserStudio.Tests                        # simulator only, never touches hardware
powershell -ExecutionPolicy Bypass -File tools/build.ps1   # tests + build/LaserStudio.exe
```

| Folder | Contents |
|---|---|
| `src/LaserStudio.Core` | G-code generation, GRBL controller and simulator, profiles, project files, safety checks (no UI) |
| `src/LaserStudio.App` | WPF desktop app |
| `tests/LaserStudio.Tests` | xUnit tests (run against the simulator) |
| `assets/` | App icon (SVG source; `tools/make-icon.ps1` renders the `.ico`) |
| `docs/` | User guide and README images |
| `tools/` | Build and release scripts |

## Releases

Every push and pull request is built and tested by GitHub Actions ([`.github/workflows/build.yml`](.github/workflows/build.yml)).
A push or merge to `main` publishes a GitHub release when the version in `Directory.Build.props` has none yet; the
release text is that version's section of the changelog. To release:

```powershell
powershell -ExecutionPolicy Bypass -File tools/release.ps1 -Version 1.1.0   # version + changelog, tests, commit
git push
```

## License

[MIT](LICENSE) © 2026 SupremeVoid. Laser Studio is not affiliated with Hanboost. Use it at your own risk: you are
responsible for operating your laser safely.
