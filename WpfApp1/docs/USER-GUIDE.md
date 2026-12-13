# Overseer User Guide

## Main Views

### Temps

The live-monitoring view shows CPU, GPU, RAM, and drive temperatures. CPU and GPU cards include temperature, utilization, power where available, session minimum/maximum values, and one-second history charts. RAM shows installed, used, and available memory with utilization history. Drive cards show each available drive temperature and history.

Temperature states are shared by the monitoring and presentation layers:

- **Normal**: operating within the normal threshold.
- **High**: elevated temperature.
- **Critical**: temperature has crossed the critical threshold.
- **Unavailable**: no sensor value is available; this is neutral, not a warning.

### Disk Health

Each drive begins as a compact summary. Use its expand button for detailed health data. When `smartctl` is available and the drive supports it, Overseer presents identity metadata and ATA or NVMe SMART attributes in a compact table. The ATA table identifies each attribute as `Old_age` or `Pre-fail` when reported. These labels describe the attribute type, not whether it has failed.

If the detailed SMART table is unavailable, Overseer shows the Windows reliability counters the drive and its connection expose, such as power-on hours, cycles, and read or write errors. Missing counters are omitted. These are partial data, not a SMART health assessment; some USB enclosures expose neither source.

### System Info

System Info combines static Windows data with hardware metadata. It includes CPU, installed memory, GPU, motherboard, BIOS, operating system, battery, graphics/display, audio, and active network details.

Network addresses are masked by default. Hover over an IPv4 address, IPv6 address, or MAC address to reveal a selectable value that can be copied. Use **Tools > Refresh System Information** after connecting or removing displays, adapters, or other hardware.

### TestLab

- **CPU > Benchmark** measures single- and multi-thread throughput and reports
  Overseer CPU Benchmark 1.0 scores. Compare results from the same score
  version and a Release build, with similar power settings and background load.
- **CPU > Stress Test** applies sustained CPU load without scoring it. Watch
  temperatures and stop when needed. Automatic thermal stopping requires an
  available CPU temperature sensor.
- **Storage > Storage Benchmark** measures sequential 1 MiB (Q8T1 and Q1T1)
  and random 4 KiB (Q32T1 and Q1T1) throughput in decimal MB/s. Quick uses
  512 MiB and one run by default. Standard uses 1 GiB and three runs. The
  size, run count, and Read/Write/Both mode are configurable.

Only one TestLab operation can run at a time. The header's **Stop Test**
remains available when navigating. Results can be copied or exported.

For storage, explicitly select a writable local NTFS or ReFS drive letter.
Overseer creates and removes its own temporary file on that volume and
requires the selected file size plus 256 MiB free. Even Read mode first
writes and flushes the test file. Timed writes repeatedly use that file,
so total bytes written can exceed its size. Save work and keep external
drives connected until the run or cancellation finishes.

Compare storage results with the same profile, settings, and connection.
An external drive's result includes its cable, enclosure, and host port.
These results are not directly interchangeable with CrystalDiskMark and
do not establish drive health. SMART data may be unavailable over USB.

## Menus and Shortcuts

| Command | Result |
| --- | --- |
| `Ctrl+S` | Export monitoring data as TXT or CSV. |
| `Ctrl+Shift+S` | Export a screenshot. |
| `Ctrl+Shift+C` | Copy the current tab. |
| `Ctrl+Alt+C` | Copy all tabs. |
| `F5` | Reset live statistics and chart history. |
| **Tools > Refresh System Information** | Re-read static system, display, and network information. |
| **Tools > Open Log** | Open the Overseer application log. |
| **View > Always On Top** | Keep the main window over other windows. |
| **View > Minimize to tray** | Keep Overseer running from the notification area when minimized. |

Temperature units and language are selected from **View**. English is the default language and the chosen language persists.

## Sidebar Mode

Open Sidebar Mode from **View > Sidebar Mode**. Opening either entry control reuses one shared sidebar window.

The sidebar can display FPS, CPU, GPU, RAM, drives, and network activity. Use the header `...` menu to show or hide modules and show or hide range rows. The drive card `...` menu selects the drive used by the card. Settings persist across launches.

Use the footer controls to:

- Adjust background opacity from 40% to 100%.
- Dock to the top, bottom, left, or right edge of the current monitor.
- Toggle click-through mode. The overlay body forwards pointer input to the underlying application while the header controls remain usable.

Top and bottom docking use a horizontal compact layout. Left and right docking use a vertical layout. Sidebar placement is stored per monitor and falls back safely when a monitor is no longer connected.

### FPS

FPS uses the bundled PresentMon executable only when the FPS module is visible. It automatically follows an active 3D application, retains a short valid sample during brief frame-data gaps, and resets with `F5`. If no compatible application is active, the card displays `—` and a clear unavailable message.

## Alerts

Alert sound is available from the Tools menu and is enabled by default. Overseer uses cooldowns and re-arm thresholds to avoid repeated chimes from short temperature bursts. Critical defaults are CPU 95 C, GPU 90 C, and storage 70 C; drive health events can also trigger alerts.
