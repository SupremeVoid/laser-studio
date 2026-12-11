# Laser Studio – User guide

A lightweight Windows app that controls the Hanboost T1 Pro (500 mW and 1.6 W modules) directly over USB.
No account and no cloud. It needs no installation and runs from its folder.

> ⚠ **Class 4 laser.** Wear 445 nm safety glasses (OD4+), never leave a running job unattended
> (the machine has **no flame sensor**), and keep an extinguisher within reach.
> The software E-STOP is not a hardware stop. To cut power instantly, unplug the **lower (power) USB-C** cable.

## Running it

Download `LaserStudio-<version>-win-x64.exe` from the [Releases](https://github.com/SupremeVoid/laser-studio/releases/latest) page, put it in a folder of its own and
run it (Windows 10/11, x64). It is self-contained: no installation and no .NET runtime needed.
Settings, profiles, the library, logs and backups are stored in a `data` folder next to the exe. If that folder is not
writable, they go to `%APPDATA%\LaserStudio`.

## The machine

| | |
|---|---|
| Controller | ESP32, Grbl_Esp32 fork, reports `Grbl 1.1h`, machine "THMG L1 MINI V1.3" |
| USB | CH340 (VID 1A86 / PID 7523), 115200 baud. **Opening the port reboots the board.** |
| Work area | 55 × 55 mm, homing on, hard limits on, soft limits **off** |
| Speed / accel | max 1000 mm/min · X 200 mm/s², Y 100 mm/s² |
| Laser | S 0–1000, laser mode `$32=1`, PWM 1 kHz |
| Sensors | tilt / movement protection (~15°), no flame sensor |

These values were read from a T1 Pro with firmware 1.1h; other firmware versions may differ.

## Typical workflow

1. **Connect.** The app lists USB serial ports and recognises the CH340. **Simulator (no hardware)** is always available for trying things out.
   On connect it asks which laser module is fitted, because the machine cannot report it.
2. **Home ($H)** in the *Machine* tab, or jog to your material and use **Set origin here**.
3. **Add a design** with *Image…*, *SVG…*, *Text…*, *Shape…* or *G-code…*. Position it on the 55 × 55 mm bed and pick a **profile**.
4. **① Preview & check.** This generates the G-code, draws the tool path and runs the safety checks:
   - bounds, including the work offset
   - power cap
   - laser left on at the end
   - unsupported commands
   - and more
   Problems appear in the *Checks* tab.
5. **② Frame (laser off).** The head traces the outline of the job so you can check placement.
6. **● START** (the red button). A confirmation dialog shows the module, power, area and time estimate.
   It defaults to **DRY RUN** (laser off). To fire the laser, untick dry run, tick the four safety confirmations, and wait for the 3-second arming delay.
7. While the job runs, the app shows the live head position, the path burned so far, percentage, elapsed and remaining time, and the line count.
   **Pause**, **Stop** (controlled) and **E-STOP** (`Esc`) are always available.
   By default it also asks every 10 minutes whether you are still watching, and pauses on its own if nobody answers.

## Material, shapes, projects and library

- **Material.** The bed (55 × 55 mm) is the whole work area; your workpiece is smaller and the machine cannot detect it.
  Add it in the *Material* section (size, thickness, edge margin, rectangle/ellipse, position), drag it on the canvas,
  or jog the head (laser off) to its corners and use **Corner ↙ = head / Corner ↗ = head** (only while the head is at
  rest). The material position is a bed (machine) position, so it stays put when you set a new work origin.
  **Frame material** traces its
  outline with the laser off. After *Preview & check*, burns outside the material are drawn **red**, the Checks tab
  warns, and the START dialog shows a red banner; a real run then needs the extra tick
  *"I know the job extends beyond the material"*. A job that does not touch the material at all is blocked.
- **Shapes** by exact measurement: rectangle (sharp, rounded or chamfered corners, one radius or one per corner),
  ellipse/circle, polygon, star, arc/pie and line, with any rotation. Double-click a shape to edit it again.
- **Object tab (right):** selecting an object opens its properties there – lock / include in job, placement (X, Y,
  W, H, rotation, mirror, lock aspect), profile and per-object speed/power/passes/mode, image adjustments, and the
  *Edit text…* / *Edit shape…* editors. The left panel keeps only the material and the list of objects.
- **Resize and rotate on the canvas:** select an object and drag a handle. While *Lock aspect* is on (the default)
  every handle keeps the proportions; untick it to stretch, e.g. to distort an image on purpose. Holding Shift inverts
  the setting for that drag. *↺ Original aspect* undoes any stretching. Drag the round knob above the object to rotate
  (1° steps, Shift = 15°). The exact values appear in the **Object** tab and can be typed there.
- **Keyboard:** arrow keys move the selected object (1 mm, Shift 10 mm, Ctrl 0.1 mm); Delete removes it;
  Ctrl+C / Ctrl+X / Ctrl+V copy, cut and paste (also images and SVG text from other programs); Ctrl+D duplicates;
  Ctrl+Z / Ctrl+Y undo and redo (also in the *Edit* menu). While a text field has the focus these keys work in the field.
- **Edit text and shapes:** double-click an object or press *Edit text…* / *Edit shape…*. Text keeps every property
  (font, cap height, bold/italic, filled/outline, alignment, letter and line spacing, several lines) and stays
  editable after saving and reopening the project.
- **Per object:** free rotation (plus ±90°), 🔒 lock (no dragging or editing) and *Include in job* (excluded objects stay
  visible, hatched, and are not engraved).
- **Profiles** can also store the material preset (size, thickness, position) and image adjustments.
  *Save current as profile…* captures the selected object's settings plus the current material.
- **Projects (.lsproj)** bundle objects, profiles, images/SVGs, material and placement: *File → New / Open / Save /
  Save As / Recent* (Ctrl+N/O/S, Ctrl+Shift+S). Safety settings are never stored in a project, and the fitted laser
  module is confirmed after opening one. Drop .lsproj/.svg/.png/.jpg files onto the canvas.
- **Library** tab: built-in graphics plus your own folder (`data/library`, sub-folders = categories); search, insert,
  import, add the selected object, remove (to the library trash). Project files in the library open as templates.
- **Window:** custom dark title bar with the menu (File, Edit, Help), project name (`*` = unsaved) and the usual minimize /
  maximize / close buttons; snapping, resizing, Alt+Space and double-click-to-maximize work as in any Windows app.
  *Help → About* shows the version and the data folder.

## Profiles

- Built-in starting profiles for both modules: wood (fill / dithered image / grayscale photo / line), bamboo, card, paper,
  leather, fabric, PLA, thin-paper cutting, and for the 1.6 W module also anodised aluminium and painted metal (fill and
  dithered photo), dark acrylic and slate.
  The values are Hanboost's official numbers where available, otherwise extrapolated.
  All are marked **untested**: calibrate before you rely on them.
- **Photos on metal** (anodised aluminium, painted metal, the metal cards from the package): the laser removes the coating
  completely or not at all, so power cannot make shades and *Grayscale* comes out uniform. Use a dithering mode – the
  *photo (dithered)* profiles do – where the density of dots makes the shade. On dark metal the engraved spots turn light, so
  tick **Invert** or the photo comes out as a negative. The Object tab and *Preview & check* point this out.
- **Grayscale on wood** works because wood darkens gradually, but only within a narrow power window: above it, every shade
  burns equally dark. Prefer a faster speed with a lower maximum power over a slow speed at 100 %.
- In *Profiles → Calibration* you can generate test patterns:
  - a **power × speed grid**
  - **line interval strips**
  - **scan offset bars** (for bidirectional raster)
- Engrave the pattern on scrap, then save the best values with the **profile creator / editor**.
  Profiles can be imported and exported as JSON.
- Material safety: profiles for PVC/vinyl, faux leather, PTFE, neoprene, HDPE, polycarbonate, foams, galvanised metal,
  fibreglass and carbon fibre are **blocked**. ABS, PCB, MDF, acrylic, glass/mirrors, bare metal and treated wood get a warning.

## Safety design (summary)

- The laser is **disarmed** on connect, disconnect, alarm, reset, E-stop and at job end. Commands that switch the laser on are refused unless armed via the START dialog.
- Per-module power cap. Host-side bounds check, because the machine's soft limits are off. Never auto-unlocks after an alarm.
- Watchdog (no response → feed hold + reset). LaserGuard turns the laser off if the machine is idle with power on. A tilt alarm stops the job.
- Jogging and framing always run with the laser off. Every job and alarm is written to `data/logs/`.

## Building from source

Requires the .NET 9 SDK on Windows.

```powershell
dotnet test tests/LaserStudio.Tests      # runs against the built-in GRBL simulator, never touches hardware
powershell -ExecutionPolicy Bypass -File tools/build.ps1
```

`tools/build.ps1` runs the tests and writes the single self-contained `LaserStudio.exe` to `build/`.
