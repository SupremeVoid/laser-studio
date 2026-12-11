# Changelog

All notable changes to Laser Studio are documented here.
The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the project uses [Semantic Versioning](https://semver.org/).

## [Unreleased]

## [1.0.1] - 2026-12-11

### Fixed
- On long image jobs the canvas fell behind the machine (about 20 s by the end of a 5-minute grayscale job), so the
  preview was still running after the engraving had finished. Status updates no longer queue up, and the toolpath
  and burned path are drawn from cached images, so redrawing costs the same at 90 % as at 1 %.

### Added
- Built-in profiles *Anodized alu â€“ photo (dithered)* and *Painted metal â€“ photo (dithered)* for the 1.6 W module
  (300 mm/min, 100 %, 0.08 mm, Jarvis dithering).
- Grayscale on coated metal is flagged in the Object tab and in *Preview & check*: the coating is removed all-or-nothing,
  so grayscale comes out uniform and dithering is needed. Images on metal also get a hint to tick *Invert* on dark metal.
- A project file passed on the command line (or dropped onto `LaserStudio.exe`) is opened at start.
- The log notes when the display falls behind the controller (`[Perf]` lines), to diagnose slow PCs.

## [1.0.0] - 2026-12-11

First public release. Laser Studio was checked against a real T1 Pro (connect, homing, framing and a laser-off dry run
whose time estimate matched the machine to within a second). G-code generation, the safety checks and the controller
are covered by about 490 automated tests that run against the built-in simulator.

**Download:** `LaserStudio-1.0.0-win-x64.exe` below â€“ a single self-contained exe for Windows 10/11 x64, no installation.

### Added
- Published under the MIT license.
- Startup splash screen with the icon, version, build commit and "By SupremeVoid" while the main window loads.
- *Object* tab in the right panel with all properties of the selected object (opens automatically when you select
  one); the left panel now only holds the material and the object list, which is taller.
- Undo/redo for every design change (Ctrl+Z, Ctrl+Y / Ctrl+Shift+Z, Edit menu; 100 steps; one step per drag).
- Keyboard editing: arrow keys move the selection (1 mm, Shift 10 mm, Ctrl 0.1 mm), Delete removes it, Ctrl+C/X/V
  copy/cut/paste, Ctrl+D duplicates. Paste also accepts images and SVG text from other apps. New *Edit* menu.
- Free stretching: untick *Lock aspect* (on by default for every object) to stretch images and designs with the canvas
  handles or the W/H fields; while it is on, every handle keeps the proportions. Shift inverts it during a drag.
  *â†º Original aspect* restores the object's own proportions.
- Canvas handles on the selected object: drag the 8 squares to resize (opposite side stays put; aspect follows
  *Lock aspect*, Shift inverts it) and the round knob to rotate (1Â° steps, Shift = 15Â°). Works on rotated objects too;
  parametric shapes are rebuilt at the new size so corner radii stay exact.
- Editable text: *Edit textâ€¦* (or double-click) re-opens the text with all its properties â€“ text, font, cap height,
  bold/italic, filled/outline, alignment, letter spacing, line spacing and multi-line text â€“ with an exact outline
  preview and size. Position, rotation, lock and profile are kept; text settings are saved in project files.
- Parametric shapes by exact measurement (ShapeFactory + shape editor): rectangle/square with sharp, rounded or
  chamfered corners (one radius or one per corner, clamped so corners never overlap), ellipse/circle, regular polygon,
  star, arc/pie and line, with live preview, the radii actually used, and re-editing by double-click.
- Free per-object rotation (any angle, plus Â±90Â° buttons) honoured by the canvas, hit-testing, fitting and the
  G-code generator; images are rotated with a coverage mask so pixels outside the source are never burned.
- Per-object lock and *Include in job*; the material can be locked too.
- Placed material (workpiece): size, thickness, edge margin, rectangle/ellipse and position on the 55 Ã— 55 mm bed,
  set by dialog, dragging, or from the head position (laser off), plus *Frame material* and *Center designs on it*.
- Material containment check computed from the real program (also for dry runs): burns outside the material are drawn
  red, warned about in Checks and the status line, and shown as a red banner in the START dialog; a real run then needs
  an explicit acknowledgement, and a job that misses the material entirely is blocked.
- Project files (`.lsproj`, a ZIP with JSON + assets) bundling objects, profiles, original images/SVGs, material and
  placement: New / Open / Open recent / Save / Save As, unsaved-changes prompts, drag & drop. Atomic, verified saves
  with a `.bak`; defensive loading (size caps, zip-slip protection, repaired or off-bed items disabled until checked).
  Safety settings are never stored in or restored from a project.
- Graphics library tab: built-in starter graphics plus a user folder with categories, search, thumbnails, import,
  add selected object, remove to trash; `.lsproj` files open as templates.
- Profiles can carry a material preset (size, thickness, position) and image adjustments, both validated;
  *Save current as profileâ€¦* captures the selected object and the current material.
- Custom dark window title bar (menu, project name with unsaved marker, minimize/maximize/close) with native
  snapping, resizing and system menu; dialogs use the same chrome.
- Application icon for the exe, taskbar and windows: a bright blue tile that stands out on the dark title bar.
- *Help* menu with the safety notice, the data folder and an *About Laser Studio* dialog showing the version.

### Changed
- The real head position is used as the start of the first move for checks and time estimates.
- The connect sequence selects G54; host commands and jobs may no longer switch the work coordinate system
  (G54.1, G55â€“G59, G10 other than P1, G92).
- The module dialog explains why the laser module cannot be detected and is shown again after opening a project.
- Number fields reject NaN/Infinity; profiles reject non-finite values and undefined enum values.
- The app is a single file, `LaserStudio.exe`; settings and profiles live in a `data` folder next to it.
- Builds and releases run on GitHub Actions: every push and pull request is built and tested, and a push to `main`
  with a new version publishes a release with that version's changelog.

### Fixed
- START dialog no longer shows an empty red card in dry-run mode.
- Controller: own soft resets (Stop, E-STOP, Ctrl-X) resynchronise on the first status report instead of waiting for
  the full boot timeout, and Stop no longer logs a spurious "No reset confirmation" warning.
- Controller: the lost-acknowledgement resync never drops dwell (G4) or unparsable lines and requires a sustained,
  fully idle machine; homing trusts the position only after a confirming status report.
- Simulator: Z words, real GRBL dwell semantics and the delayed reset banner behave like the T1 Pro.
- A rotated object could have been burned unrotated because the job snapshot dropped its rotation (also id and lock).
- Projects that store only a shape description are rebuilt instead of skipped.
- The material is kept in machine (bed) coordinates, so it no longer moves with the work origin (Set origin here,
  G10, the real WCO after connect) and the containment check always matches the physical piece. Project files mark
  the material position as `"coordinates": "machine"`.
- A program that burns before it has moved to an absolute X/Y position is refused (its first burn would start
  wherever the head is at START, not where the preview and the material check assumed).
- Elongated ellipse materials: the edge margin is the true inner offset (the canvas draws the same curve).
- Rounded/chamfered polygons and stars are placed by their shape box, so canvas and burn match the shape preview.
- Project loading: decoded-pixel budget, PNG headers checked before inflating, shared assets decoded once, rebuilt
  shape/SVG outlines counted against the point limit, at most 10,000 objects, shape sizes clamped; the WPF decoder
  rejects oversized images before decoding and scales while decoding. Files from a newer format load with every
  object excluded from the job.
- Item profiles are validated again before the toolpath is generated; generators clamp passes and line interval.
- Closing during a job asks to stop the laser before any unsaved-changes prompt; saving is blocked while a job runs.
- A field still being edited counts as an unsaved change; module and job-origin changes mark the project as changed.
- Double-clicking a row's lock/include control no longer toggles twice and opens another object's editor.
- Material corners can only be captured from a head at rest (Idle).
- Recent projects on disconnected drives are kept at startup (no existence check while loading settings).

## [0.1.0] - 2026-12-10

First working version for the Hanboost T1 / T1 Pro (Grbl_Esp32 1.1h, 55 Ã— 55 mm).

### Added
- USB detection of the CH340 serial bridge and a GRBL link layer that handles the board's reboot-on-open handshake,
  character-counting streaming, status polling, watchdog and realtime commands.
- Built-in GRBL simulator, so everything can be tried without hardware.
- Design workspace: images (dithering, grayscale, threshold), SVG import, text, shapes and raw G-code, with placement on the 55 Ã— 55 mm bed.
- G-code generation for raster, fill (hatch) and line jobs, with a time estimate that models the GRBL planner.
- Material profiles for the 500 mW and 1.6 W modules, a profile editor, and calibration patterns (power Ã— speed grid, line interval, scan offset).
- Safety: laser arming interlock, per-module power cap, bounds and program validation, dry-run default, a red START confirmation with checklist and arming delay,
  Pause / Stop / E-STOP, presence check, material block list, and audit logging.
- Live job progress: head position, burned path, percentage, elapsed and remaining time.
