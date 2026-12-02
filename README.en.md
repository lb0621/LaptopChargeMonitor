# Laptop Charge Monitor · ChargeMonitor

<p align="center">
  <img src="docs/images/app-icon.png" width="96" alt="ChargeMonitor icon">
</p>

<p align="center">
  <b>A tiny Windows tray tool that shows how much power your laptop is really drawing from the charger.</b><br>
  Battery power is measured by the driver. Adapter input is an estimate — and it is calibratable.
</p>

<p align="center">
  <img alt="platform" src="https://img.shields.io/badge/platform-Windows%2010%20%2F%2011-0078D4?logo=windows&logoColor=white">
  <img alt="dotnet" src="https://img.shields.io/badge/.NET-8.0-512BD4?logo=dotnet&logoColor=white">
  <img alt="wpf" src="https://img.shields.io/badge/UI-WPF-2F6FEB">
  <img alt="download" src="https://img.shields.io/badge/download-65%20MB%20%2F%20450%20KB-4FD1A5">
  <a href="https://github.com/lb0621/LaptopChargeMonitor/actions/workflows/ci.yml"><img alt="build" src="https://github.com/lb0621/LaptopChargeMonitor/actions/workflows/ci.yml/badge.svg"></a>
  <img alt="license" src="https://img.shields.io/badge/license-MIT-3DA639">
</p>

<p align="center">
  <a href="https://github.com/lb0621/LaptopChargeMonitor/releases/latest"><b>⬇ Download the latest build — no installer, unzip and run</b></a><br>
  Portable 65 MB (no .NET needed) · Lite 0.3 MB (needs .NET 8 Desktop Runtime)
</p>

<p align="center">
  <b>English</b> · <a href="README.md">简体中文</a>
</p>

---

## Table of contents

- [Why this exists](#why-this-exists)
- [Features](#features)
- [Screenshots](#screenshots)
- [Architecture](#architecture)
- [Download and install](#download-and-install)
- [Build and run](#build-and-run)
- [Usage](#usage)
  - [Main window](#main-window)
  - [Mini bar](#mini-bar)
  - [Recording and export](#recording-and-export)
  - [Two ways to calibrate](#two-ways-to-calibrate)
- [Test machine and calibration log](#test-machine-and-calibration-log)
- [Accuracy and limitations](#accuracy-and-limitations)
- [Command-line switches](#command-line-switches)
- [Settings and data](#settings-and-data)
- [Project layout](#project-layout)
- [Roadmap](#roadmap)
- [FAQ](#faq)
- [Looking for a better estimation method](#looking-for-a-better-estimation-method)
- [Contributing](#contributing)
- [License](#license)

---

## Why this exists

The only electrical values a laptop exposes are on the **battery side**: voltage, current, charge/discharge power. What the charger actually delivers is nowhere to be found — `GetSystemPowerStatus` gives you a 0–255 percentage, `IOCTL_BATTERY_QUERY_STATUS` describes the battery, and per-port USB-C wattage is locked inside vendor drivers or the EC.

So in practice:

- You cannot tell whether a 65 W charger is enough without plugging in a hardware power meter.
- After swapping a cable, a charger, or starting a heavy build, you have no idea whether the machine silently drains the battery.
- Most tools show "battery power", which sits near 0 W at float charge and makes the whole laptop look like it draws three watts.

This tool **measures what can be measured and estimates the rest, then lets you calibrate the estimate**:

| Value | Source | Nature |
|---|---|---|
| Battery voltage / current / power | Battery class driver IOCTL, native `Rate` | Measured |
| Charge level / full capacity / health | Battery class driver | Measured |
| CPU package power | PDH performance counter (RAPL) | Measured |
| Screen brightness | DDC/CI → WMI fallback | Measured (unavailable on some machines) |
| **Adapter input power** | `baseline + k_cpu·CPU + k_bl·brightness + k_chg·charge` | **Estimated, calibratable** |

Two calibration routes are provided: a four-parameter least-squares fit against a charger with a wattage display, or a fully cable-free self-calibration from battery discharge power. Typical error after calibration is **1–2 W**.

## Features

| Feature | Notes |
|---|---|
| **Adapter input power** | Main card, with percentage of the rated adapter wattage |
| **Battery charge/discharge power** | Taken from the driver's native `Rate`, not derived from `P = U × I`, so it stays meaningful at float charge |
| **Power / electrical view toggle** | Power view for trends, electrical view for battery voltage and current |
| **Live trend chart** | **Fixed 60-second** rolling window; the X axis never stretches with the data. Adapter (amber) and battery (red charging / green discharging) curves, each toggleable |
| **Mini bar** | Docks to the bottom-right corner of the taskbar when the main window is hidden. Four layouts, can be disabled entirely, draggable |
| **Tray number icon** | Current wattage rendered inside the icon; reddish while charging, greenish while discharging |
| **Recording and CSV export** | Start/stop recording, export to CSV named after the recorded time range |
| **Two calibration modes** | ① charger calibration (4-parameter regression) ② battery self-calibration (no hardware needed) |
| **Built-in load generator** | Pins the CPU at 0/30/60/85% so readings settle before sampling |
| **Light on resources** | Software rendering, single instance, tray-resident; a few tens of MB resident, negligible CPU |

## Screenshots

**Main window** — three cards plus a trend chart; the top row switches view, opens mini bar settings, changes the refresh interval, records, exports and calibrates.

![Main window](docs/images/main.png)

**Mini bar** — appears when the main window is minimised or closed to tray, docked to the bottom-right corner by default, and draggable. All four layouts preview live in the settings window.

| Dual (default) | Single |
|---|---|
| adapter input + battery power<br>![Dual](docs/images/bar-dual.png) | one number only, smallest footprint<br>![Single](docs/images/bar-single.png) |
| **Triple** | **Stacked** |
| power + voltage + current<br>![Triple](docs/images/bar-triple.png) | input on top, battery power and charge below<br>![Stacked](docs/images/bar-stacked.png) |

![Mini bar settings](docs/images/minibar-settings.png)

**Tray icon** — digits are drawn with GDI, so there is no font dependency; a multi-size ICO (16–256 px) is generated at build time.

<p>
  <img src="docs/images/icon-charging.png" width="32" alt="charging"> charging &nbsp;&nbsp;
  <img src="docs/images/icon-discharging.png" width="32" alt="discharging"> on battery &nbsp;&nbsp;
  <img src="docs/images/icon-idle.png" width="32" alt="idle"> idle / no adapter
</p>

**Calibration** — charger fitting on the left, battery self-calibration on the right; both share the same coefficient model.

*Charger calibration — four coefficients regressed from a charger with a wattage display*

![Charger calibration](docs/images/calibration-adapter.png)

*Battery self-calibration — unplug the adapter and let the app run two load steps*

![Battery self-calibration](docs/images/calibration-battery.png)

## Architecture

Four projects with one-way dependencies. The UI only consumes an immutable `PowerSnapshot`, every P/Invoke lives in the Interop layer, and the estimation logic sits in Sources — which is why the calibration solvers can be regression-tested headlessly.

![Layered architecture](docs/images/architecture.svg)

| Project | Target | Responsibility | Key types |
|---|---|---|---|
| `ChargeMonitor.App` | `net8.0-windows` (WPF) | Windows, tray, mini bar, calibration wizards, screenshot and self-test entry points | `MainWindow`, `MiniBarWindow`, `CalibrationWindow`, `TrayService` |
| `ChargeMonitor.Sources` | `net8.0-windows` | Sampling, estimation, smoothing, load generation | `PowerPipeline`, `BatterySource`, `CpuPowerSource`, `CpuLoadGenerator` |
| `ChargeMonitor.Core` | `net8.0-windows` | Data model, sampling scheduler, one-hour history buffer, settings, export, calibration solvers | `PowerSnapshot`, `SamplingScheduler`, `CalibrationSolver` |
| `ChargeMonitor.Interop` | `net8.0-windows` | P/Invoke wrappers, GDI tray rendering, window chrome | `BatteryDevice`, `PdhCounter`, `TrayIcon`, `BrightnessSensor` |

### How raw signals become a reading

![Data flow](docs/images/dataflow.svg)

The estimation formula (every coefficient can be replaced by a calibrated one):

```
P_in = baseline + k_cpu · P_cpu + k_bl · brightness% + k_chg · P_charge
```

A few engineering details that were forced by real data:

- **Separate slow smoothing for the charge term** (α = 0.18). Near the end of the CV phase the battery flips between 0 W and a dozen watts; smoothing the total would make the reading jitter, so the total only gets light smoothing (α = 0.5).
- **AC status debounce over two frames.** Some machines briefly report `ACLineStatus = 0` under load, which breaks the trend line and flashes "no adapter". The state only flips after two consecutive agreeing samples.
- **2.5 s CPU warm-up.** The first PDH rate sample carries a startup spike (53 W measured here). During warm-up the pipeline returns `null` and the UI says "reading CPU power…" instead of showing a number that is obviously too low.
- **Gap filling.** Up to three missing samples are linearly interpolated so the curve does not tear.
- **Fixed 60-second trend window.** Samples are trimmed by timestamp, not by count. After sleep or hibernate the clock jumps several minutes; stale points are dropped and the chart restarts. Keeping them stretches the X axis past 1000 s and squashes the last minute into a flat line.
- **Software rendering.** This machine exposes multiple display adapters, and WPF hardware rendering costs hundreds of MB extra for a window made of static text and one polyline — `RenderMode.SoftwareOnly` is cheaper.

### How calibration works

**Route A · Charger calibration** (`CalibrationSolver.Solve`)

Each captured point is an equation `y = b + k_cpu·c + k_bl·l + k_chg·q`; four unknowns are solved with a weakly-regularised least squares (Tikhonov, `FrozenSigma = 1e-3`). Degrees of freedom are released by sample count so a thin dataset cannot blow up the slope:

| Samples | Free parameters | Effect |
|---|---|---|
| 1 | `baseline` only | Absorbs the overall offset, slope stays at default |
| 2 | `baseline` + `k_cpu` | Idle and loaded points are enough for a slope |
| ≥ 3 | all four | Points with brightness and charging variation are used |

The fit reports an **RMS residual**; above 1.5 W the UI warns that the load was not stable and asks you to redo it.

**Route B · Battery self-calibration** (`CalibrationSolver.FitDc`)

No hardware required: unplug the adapter, and the app runs an idle step and a mid-load step on its own, regressing against the battery discharge `Rate` as ground truth:

```
P_dc = b_dc + k_dc · P_cpu
```

The DC model is then converted to the adapter side with `P_usbc = P_dc / η` (η defaults to 0.90, with `η_chg = 0.95` for the charge path). The CPU spread between the two steps must be ≥ 4 W or the slope is rejected — on this machine the 85% step actually makes the battery discharge because the adapter is already saturated, so the app aborts with `BatteryWatts < -1.5` and asks for a lower step.

> Built-in solver self-tests: `--dctest` feeds samples generated from a known 9.5 W / 1.02 model and recovers 9.34 W / 1.028 (RMS 0.38 W) with η ≈ 0.910; `--caltest` recovers all four coefficients from five points with RMS 0.04.

## Download and install

Skip the build: grab a prebuilt exe from [**Releases**](https://github.com/lb0621/LaptopChargeMonitor/releases/latest). Both packages run exactly the same app — they only differ in how the .NET runtime is delivered.

| Package | Size | .NET runtime needed | Who it is for |
|---|---|---|---|
| **Recommended · portable**<br>`ChargeMonitor-v1.0.1-win-x64-portable.zip` | ~65 MB | **No** | Almost everyone. Unzip, double-click, done — copy it to another PC and it still runs |
| Lite<br>`ChargeMonitor-v1.0.1-win-x64-lite.zip` | ~0.24 MB<br>(450 KB unzipped) | [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) | Machines that already have the runtime (mostly developers) |

> Both unzip to the **same** `ChargeMonitor.exe` — same features, same settings file, same data format. You can switch between them at any time.

The `dist/ChargeMonitor.exe` in this repo is the same **lite** build, shipped unzipped so you can click it directly.

### Install

1. Unzip into a **fixed folder**, e.g. `D:\Tools\ChargeMonitor\`. Avoid `C:\Program Files` (the app needs no admin rights, and living there triggers a UAC prompt on every launch) and never run it straight from inside the zip (it extracts to a temp folder and your settings are lost).
2. Double-click `ChargeMonitor.exe`.
3. The first launch may trigger *"Windows protected your PC"* — click **More info → Run anyway**. The exe is not code-signed, which is expected, not a virus.
4. The main window opens and the app stays in the tray. **Closing the window only hides it**; quit from the tray menu.

### Start with Windows (optional)

Press `Win + R`, type `shell:startup`, then drop a **shortcut** to `ChargeMonitor.exe` into that folder. Do not put the exe itself there.

### Uninstall

1. Quit from the tray menu;
2. Delete the folder you unzipped;
3. Delete `%LOCALAPPDATA%\ChargeMonitor` — settings, calibration coefficients and history live there, so leaving it means your config survives a reinstall.

## Build and run

### Requirements

- Windows 10 1809+ / Windows 11, x64
- Development: [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (8.0.400+)
- Runtime: **.NET 8 Desktop Runtime**. The single-file build below is framework-dependent; pass `--self-contained true` for a ~70 MB fully portable build.

### Run without building

A prebuilt lite binary ships with the repo: [`dist/ChargeMonitor.exe`](dist/ChargeMonitor.exe). It needs **.NET 8 Desktop Runtime**. For a machine without the runtime, use the portable package above.

### Build

There is no `.sln` — build the app project, the three libraries come along automatically:

```bash
git clone https://github.com/lb0621/LaptopChargeMonitor.git
cd laptop-charge-monitor

dotnet build src/ChargeMonitor.App/ChargeMonitor.App.csproj -c Release
```

> If you get `'dotnet' is not recognized`, the SDK is not on PATH — add `%LOCALAPPDATA%\Microsoft\dotnet` to PATH or call `dotnet.exe` from that folder directly.

### Run

```bash
dotnet run --project src/ChargeMonitor.App/ChargeMonitor.App.csproj
```

Or launch the build output directly:

```
src/ChargeMonitor.App/bin/Release/net8.0-windows/ChargeMonitor.exe
```

### Publish a single file

**Lite** (needs .NET 8 Desktop Runtime on the target machine, ~450 KB):

```bash
dotnet publish src/ChargeMonitor.App/ChargeMonitor.App.csproj \
  -c Release -r win-x64 --self-contained false \
  -p:PublishSingleFile=true -o dist
```

**Portable** (runtime bundled, ~65 MB, runs on any x64 Windows):

```bash
dotnet publish src/ChargeMonitor.App/ChargeMonitor.App.csproj \
  -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true -o dist-portable
```

`IncludeNativeLibrariesForSelfExtract` is not optional: WPF ships native DLLs that must be embedded, otherwise the "single file" build leaves a pile of DLLs next to the exe.

Neither needs an installer or admin rights. If publishing silently leaves the old file in place, a running instance still holds `dist/*.exe` — close it and retry.

[`scripts/publish.ps1`](scripts/publish.ps1) folds the three steps — kill the old process, clear old output, publish — into one command for day-to-day iteration:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\publish.ps1
```

## Usage

### Main window

- **Power / Electrical** — switches the card set. In the electrical view the current is derived from power and voltage, and the card subtitle says so.
- **Mini bar** — opens the settings window: enable/disable, pick a layout, preview instantly.
- **Refresh 1 s** — cycles 0.5 / 1 / 2 / 5 / 10 s. Shorter intervals give a finer curve at a slightly higher CPU cost.
- **Record / Export** — see below.
- **Calibrate** — opens the calibration wizard.
- Closing the window **hides it to the tray**. Quit from the tray menu.

Every button explains itself on hover, so you do not have to click it to find out:

![Tooltip](docs/images/tooltip.png)

### Mini bar

- Shows up when the main window is minimised or closed to tray; can be turned off entirely.
- Docks to the bottom-right corner of the taskbar by default, draggable, position is remembered.
- Content depends on the layout: dual (input + battery), single (input only), triple (input + voltage + current), stacked (input on top, battery power and charge below).
- Dual and above always carry the `W` unit so they cannot be confused with percentages.

### Recording and export

1. Press **Record** — the button shows the sample count and elapsed time.
2. Press again to stop.
3. Press **Export** and pick a location; the filename is generated from the time range:

```
充放电记录_20261202-120606_20261202-120610.csv
```

UTF-8 CSV with timestamp, adapter input power, battery power, voltage, current, charge level, CPU watts and a note column.

### Two ways to calibrate

**A. Charger calibration (recommended; needs a charger or meter with a wattage display)**

1. Set the screen brightness to what you normally use and **leave it alone** — on machines where brightness is unreadable it folds into the baseline, so changing it changes the baseline.
2. Open the calibration window with the charger plugged in.
3. Pick a load step (idle / 30% / 60%), press **Stable load**, and wait until the badge says the reading is ready (the app pins the CPU at that step and waits for the trend to flatten, with an 18 s fallback).
4. Type the wattage shown on the charger into the box and press **Capture**. **Repeat for 3–5 steps**; the wider the spread the better.
5. Press **Solve and apply**. The footer shows the new coefficients and the RMS residual.

**B. Battery self-calibration (no hardware, ~50 s)**

1. **Unplug the adapter** and close browsers, chat apps and anything else that keeps the CPU busy.
2. Switch to the **Battery self-calibration** tab and press **Start**.
3. The app runs an idle step then a mid-load step, roughly 50 s total — leave the machine alone.
4. Review the fitted baseline, CPU coefficient and error, then press **Solve and apply**.
5. For adapter-side readings, plug the charger back in and capture one point; the app uses it to back-solve the link efficiency η.

**Is this calibration trustworthy?**

- A CPU coefficient between **0.9 and 1.15** is normal. Far outside that range means the steps were too close or the load drifted during sampling.
- RMS residual **< 1 W** is good, 1–1.5 W acceptable, > 1.5 W should be redone.
- A baseline above 20 W means something is drawing power that the CPU counter does not cover (dGPU, external monitor); raise the baseline or use charger calibration instead.

## Test machine and calibration log

Every number in this README comes from a real machine — this one.

| Item | Measurement |
|---|---|
| Model | Lenovo ThinkBook 16 G4+ IAP (MTM 21CY) |
| CPU / battery | i5-12500H / L21M4PD8, 63.8 Wh full charge, 90% health |
| Charger with display | Cuktech 10 Ultra, used as the calibration ground truth |
| Idle step | CPU 9.1 W → battery discharge 17.8 W (14 samples) |
| Mid-load step (55%) | CPU 37.3 W → battery discharge 47.5 W (14 samples) |
| Self-calibration fit | DC baseline 8.2 W, CPU coefficient ×1.06, residual ≤ 0.6 W |
| Converted to adapter side (η = 0.90) | baseline 9.1 W, CPU coefficient 1.18 |
| Uncalibrated defaults | baseline 8.0 W, CPU 1.06, brightness 0.045 W/%, charge 1.09 |

Machine-specific traps, recorded for anyone with the same model:

- **Brightness is unreadable on all three routes** — dxva2, DDC/CI VCP 0x10 and WMI all fail, so `k_bl` drops out of the fit and panel power folds into the baseline. Changing brightness therefore changes the baseline.
- **The system power meter reads a constant 0.** `\Power Meter(_Total)\Power` is useless here; the battery discharge `Rate` is the only trustworthy ground truth.
- **The 85% load step back-feeds the battery.** Once the adapter saturates, battery watts go negative; the app aborts and asks for the 60% step instead.
- **Float-charge reading.** With the battery at 0.0 W and the CPU at 13.2 W, the estimated adapter input is about 21.6 W, which lines up with the charger's display.

None of these coefficients transfer to another machine — **recalibrate**, especially the baseline, which tracks the panel, RAM, SSD and fan count.

## Accuracy and limitations

This project **does not pretend to be a power meter**. Everything below is measured behaviour, listed so nobody is surprised:

| Item | Reality |
|---|---|
| Adapter input power | Estimated. ±15–25% uncalibrated; typically ±1–2 W after charger calibration |
| Battery power | Native driver `Rate`, error < 1 W. Some machines only report a `P = U × I` derivation — the note column says so |
| Per-port USB power | **Not physically readable** (no shunt on USB-A, UCSI not exposed to user mode, vendor drivers unsigned). The feature was removed; the probing code remains behind `--usbdiag` |
| Screen brightness | All three routes (dxva2 / DDC-CI VCP 0x10 / WMI) fail on some machines; the brightness term then stays 0 and panel power folds into the baseline |
| System power meter | `\Power Meter(_Total)\Power` reads a constant 0 on many thin-and-lights and cannot be used as ground truth |
| Transient spikes | Sampling runs at 0.5–10 s, so millisecond spikes are invisible. Use hardware for that |

The app needs **no administrator rights**, installs no driver, writes no registry keys, and makes no network calls. Everything lives in `%LOCALAPPDATA%\ChargeMonitor\`.

## Command-line switches

Available in release builds too; output goes to a `shots/` folder next to the executable:

| Switch | Purpose |
|---|---|
| `--diag` | Enumerate battery devices and capability bits → `diag.txt` |
| `--selftest` | 14 samples plus a CSV export, exercising all three data paths |
| `--probe` | Brightness availability and cost, plus the estimation breakdown |
| `--caltest` | Calibration solver regression test (synthetic known coefficients) |
| `--dctest` | Battery self-calibration solver test and η back-calculation |
| `--loadtest` | Load generator check: 6 s idle → 26 s at 60% |
| `--usbdiag` | USB topology and per-port power readability diagnostics |
| `--makeicon` | Regenerate `app.ico` (16–256 px) |
| `--shot*` | Developer screenshot helpers (`--shotdelay=N` waits N seconds first, useful for a full 60-second trend), safe to ignore |

## Settings and data

```
%LOCALAPPDATA%\ChargeMonitor\
├── settings.json      # refresh interval, mini bar toggle and layout, rated wattage, baseline
└── calibration.json   # coefficients, sample counts, RMS residual, timestamp
```

Both are plain JSON; delete them to reset. Writes go through a temp file plus replace, so a power loss cannot corrupt them.

## Project layout

```
laptop_charge_monitor/
├── src/
│   ├── ChargeMonitor.App/           # WPF presentation layer
│   │   ├── MainWindow.xaml(.cs)     # cards, trend chart, record and export
│   │   ├── MiniBarWindow.xaml(.cs)  # mini bar: four layouts, corner docking
│   │   ├── MiniBarSettingsWindow.*  # layout picker with live preview
│   │   ├── CalibrationWindow.*      # both calibration wizards
│   │   ├── TrayService.cs           # tray menu and state machine
│   │   ├── AppIconArt.cs            # vector icon → multi-size ICO
│   │   └── Themes/Dark.xaml         # dark theme and control styles
│   ├── ChargeMonitor.Sources/       # sampling and estimation
│   │   ├── PowerPipeline.cs         # core: four signals → one snapshot
│   │   ├── BatterySource.cs         # battery sampling and state detection
│   │   ├── CpuPowerSource.cs        # PDH package power with warm-up
│   │   ├── CpuLoadGenerator.cs      # stepped CPU load generator
│   │   └── CapabilityProbe.cs       # hardware capability probing
│   ├── ChargeMonitor.Core/          # domain model (no third-party deps)
│   │   ├── Models/PowerSnapshot.cs
│   │   ├── Sampling/SamplingScheduler.cs
│   │   ├── History/HistoryBuffer.cs
│   │   └── Services/                # settings, export, calibration solvers
│   └── ChargeMonitor.Interop/       # native interop
│       ├── NativeMethods.cs         # every P/Invoke declaration
│       ├── BatteryDevice.cs         # battery IOCTL wrapper
│       ├── PdhCounter.cs            # performance counters
│       ├── TrayIcon.cs              # GDI tray icon rendering
│       ├── BrightnessSensor.cs      # three-route brightness fallback
│       └── WindowChrome.cs          # borderless window hit testing
├── docs/images/                     # README screenshots and diagrams
├── scripts/publish.ps1              # one-shot build and publish into dist/
└── dist/ChargeMonitor.exe           # prebuilt single-file release binary
```

## Roadmap

- [x] Adapter input estimation with four-parameter calibration
- [x] Battery self-calibration without extra hardware
- [x] Four mini bar layouts, independent toggle, corner docking
- [x] CSV recording and time-ranged filenames
- [x] Tray number icon, single instance, low-overhead rendering
- [ ] Settings page: rated wattage, brightness-step compensation, run at startup
- [ ] Capability page: which readings work on this machine and which are blocked
- [ ] Trend zoom plus range statistics (average / peak / integrated energy)
- [ ] Chinese / English UI switching

## FAQ

**Why does the reading differ from my charger by a few watts?**
The adapter figure is an estimate. Run a charger calibration once and the error usually drops to 1–2 W. The charger's own display has ±2% accuracy and some latency, so do not compare decimal places.

**Why does the adapter card sometimes show "—"?**
CPU counter warm-up (first 2.5 s), running on battery, or an unavailable PDH counter. The caption under the card tells you which.

**Why do the tray icon and main window differ by 0.1–0.2 W?**
The tray rounds to an integer while the main window keeps one decimal, and the two can be one sampling tick apart.

**Why does the chart start empty after sleep?**
The window is a fixed 60 seconds. After wake-up the old samples fall outside it and are dropped — better than drawing a fake line spanning a two-hour sleep and flattening the last minute.

**Does it need admin rights or network access?**
Neither. No driver, no registry writes, no outbound requests.

**Does it work on a desktop?**
It starts, but with no battery every battery reading is unavailable and only CPU power remains — not very useful.

**Antivirus flags the exe.**
Single-file self-extracting binaries often trip heuristics. Publish without `PublishSingleFile`, or build from source.

## Looking for a better estimation method

The weakest link in this project is the adapter input estimate. There is no official interface, so it is modelled as `baseline + k_cpu·CPU + k_bl·brightness + k_chg·charge` and fitted from two to four capture points. It works, but it is not elegant.

**If you know a better way, please open an issue or a PR** — a hint, a register name, or one machine's measurement data genuinely helps.

Dead ends already verified, so you do not have to repeat them:

- **Per-port USB power**: no shunt on USB-A; UCSI does not expose wattage to user mode; vendor drivers are unsigned or cloud-gated.
- **System power meter**: `\Power Meter(_Total)\Power` is a constant 0 on this machine, and there is no RAPL PSys equivalent.
- **PD negotiation results**: what USB-C actually negotiated is not exposed to user mode.
- **Brightness**: dxva2 / DDC-CI / WMI all fail here.

Ideas not yet tried:

- **Long-window energy accounting**: compare the integral of estimated adapter energy against battery ΔWh over ten minutes to expose systematic bias.
- **C-State / P-State modelling** instead of a single package-power coefficient — fairer on hybrid chips like the i5-12500H.
- **Platform budget cross-checks** from ACPI `_PSS` / `PPC` or EC limits, used as an upper bound.
- **Non-linear or learned models** trained on (CPU, brightness, charge power, charger ground truth).
- **Asking the charger directly**: some PD chargers expose live output; any private-protocol lead is welcome.

The bar is simple: on the same machine, against a charger with a display, **steady-state error consistently within ±1 W without asking the user to fill in a pile of parameters**.

## Contributing

Issues and pull requests are welcome. Before sending changes, run the self-tests to confirm the data paths still work:

```bash
dotnet run --project src/ChargeMonitor.App/ChargeMonitor.App.csproj -- --selftest
dotnet run --project src/ChargeMonitor.App/ChargeMonitor.App.csproj -- --caltest
dotnet run --project src/ChargeMonitor.App/ChargeMonitor.App.csproj -- --dctest
```

When reporting machine-specific issues, the `--diag`, `--probe` and `--usbdiag` outputs are the most useful (none of them contain personal data).

Style: comments explain *why*, not *what*; hardware-related magic numbers must state the machine and measurement they came from.

## License

[MIT](LICENSE) © 2026

## Disclaimer

A personal learning tool. Readings are indicative only and **must not be used for metering, billing or safety-critical decisions**. Because it depends on undocumented system interfaces, behaviour varies across machines and driver versions. Use at your own risk.
