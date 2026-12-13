# Overseer Storage Benchmark 1.0

The engine backs TestLab > Storage > Storage Benchmark. Programmatic callers use TestLabViewModel.StartStorageBenchmarkAsync
with a selection from StorageBenchmarkService.InspectVolumeAsync. Set Workload
to one workload or leave it null for the full suite. Mode selects Read,
Write, or Both. The existing TestCoordinator holds one slot through the
entire run, including cleanup. LastStorageAttempt can contain partial
results, while LastCompletedStorageBenchmark retains the last completed
result in memory for the current app session.

## Methodology

| Profile | Default file | Default passes | Warmup | Measure |
| --- | --- | --- | --- | --- |
| Quick | 512 MiB | 1 | 0 s | 2 s |
| Standard | 1 GiB | 3 | 1 s | 5 s |

Both accept 512 MiB, 1 GiB, or 4 GiB and 1, 3, or 5 passes. Each direction
and pass launches one measured process. A full suite runs workloads in
the order below, with read passes before write passes when doing both.

| Workload | DiskSpd flags |
| --- | --- |
| Sequential 1 MiB Q8T1 | -b1048576 -s1048576 -o8 |
| Sequential 1 MiB Q1T1 | -b1048576 -s1048576 -o1 |
| Random 4 KiB Q32T1 | -b4096 -r4096 -o32 |
| Random 4 KiB Q1T1 | -b4096 -r4096 -o1 |

Common flags are -Rxml -L -Su -n -t1 -C0, plus the selected -W and -d
durations. Read uses -w0, and write uses -w100 -Z1M. All use one worker,
unbuffered I/O and no write-through. Device-side caches can participate.
A timed write can overwrite the test region many times. Total write
traffic can exceed the file size. The selected dataset is written and
flushed once before measurements, including for Read mode.

The parser verifies reported version, target, workload shape, file size,
flags, duration and directional counters. MB/s is bytes divided by
measured seconds and 1,000,000. IOPS uses operations divided by measured
seconds. The median is taken separately across valid passes for each metric.
Unavailable metrics remain null. Failed passes abort the remaining workloads.
Completed stages count successful passes, so the displayed fraction is based
on completed work. These settings define Overseer's methodology.

## File safety, cancellation and recovery

- Only explicit local drive-letter selections backed by writable NTFS or
  ReFS with persistent ACLs are eligible. The original volume GUID is
  verified during selection and before and after each measured pass. File
  and block sizes must align to the logical sector size.
- A new private, randomly named directory and regular file are created on the
  selected volume. Locked handles, canonical paths, single-link checks,
  file IDs and size checks guard each pass. The app reserves at least 256 MiB
  of free space in addition to the selected dataset. Setup uses a 1 MiB write
  buffer and does not allocate the dataset in RAM.
- The digest-verified helper starts suspended in a kill-on-close job;
  output capture is bounded. Stop cancels future work, terminates the owned
  job, and keeps the coordinator busy through cleanup. After termination,
  the runner waits up to five seconds for exit and output. A termination it
  cannot confirm becomes an error. The same coordinator is used by header
  and tray Stop, window close, and session-end or shutdown handlers. If exit
  cannot be confirmed, deletion is deferred to recovery. Windows session
  ending waits up to three seconds for cancellation and cleanup. It does not
  hold up a forced exit indefinitely.
- The local recovery journal holds volume, directory, and file IDs. On a new
  run the engine examines stale records for the selected volume and skips
  leased journals. Recovery validates the volume, protected private directory
  ACL and owner, expected identities, and regular file attributes before
  deleting by handle. It never recursively deletes. A record without a valid
  identity, a locked file, or a directory with unexpected contents is left in
  place. There is no recovery scan or benchmark polling while idle.

## Drive telemetry

The benchmark reuses the app's SmartctlService. It records SMART and
temperature before and after measurement only when there is one
direct-attached SATA, ATA, NVMe, or SAS disk and one report with the
same serial. The ending sample revalidates volume and disk identity.
Longer runs can also sample the same SMART endpoint between passes, with a
two-second budget. Peak temperature is the maximum across observed samples, not
a guaranteed physical peak. Spanned
volumes, virtual disks, USB bridges, and ambiguous serials have no attached
telemetry in this version. Normal sensor sampling and min/max histories
continue. Scheduled SMART scans are deferred during a storage run.

## Build and validation

The shared code is compiled by Overseer and the Phase 2 diagnostic.
From the diagnostic project directory, build Release and run:

    $poc = '.\bin\Release\net8.0-windows\Overseer.StorageBenchmarkPoc.dll'
    dotnet $poc engine-self-test
    dotnet $poc engine-self-test X:
    dotnet $poc process-self-test X:

Without a volume, the tests use fixtures and in-memory scheduling only.
With an explicit volume, the engine self-test uses a disposable 1 MiB file
and tests Windows cleanup and identity rejection. The process self-test
uses the local Phase 2 binary in its diagnostic-only mode and prepares one
disposable 16 MiB file. It runs two constrained read processes to verify
timeout and cancellation. No live write workload is part of these checks.

The Windows package includes the approved source-built helper, its three
retail VC++ runtime DLLs, and the MIT notices under ThirdParty\DiskSpd.
Overseer resolves and verifies the executable independently of the working
directory. The original Microsoft archive binary is rejected. See
[source-build review](SOURCE-BUILD.md).

DiskSpd 2.3 XML provides byte/operation counts and elapsed measurement time
per target, plus optional average read/write latency in milliseconds. See
the [pinned XML writer](https://github.com/microsoft/diskspd/blob/v2.3/XmlResultParser/XmlResultParser.cpp).
Only rows with all requested passes validated display a score. A missing
direction or incomplete row has no score. Completed runs are not a drive
health verdict, and scores are not directly comparable to CrystalDiskMark.

## Phase 5 QA

### Changes

- Failed passes retain the workload, direction, pass number, native Windows
  code, and DiskSpd exit code when available. Results show localized advice;
  the application log retains the underlying diagnostic detail.
- Cleanup defers deletion when helper termination cannot be confirmed.
  Normal Stop waits for cleanup; Windows shutdown uses a bounded wait and
  identity-checked recovery. Duplicate close prompts are suppressed.
- The themed TestLab dropdowns use WPF's named popup part. The storage
  selector aligns with the other controls. CPU Benchmark 1.0 scoring is
  unchanged.
- The Windows release rejects missing or incorrect benchmark assets.
  It includes the exact DiskSpd source build, the MIT license and notice,
  and three signed retail x64 CRT DLLs from [Microsoft REDIST](https://learn.microsoft.com/en-us/visualstudio/releases/2026/redistribution).
  It does not ship the app PDB or the C# helper source files.

### Verification

| Area | Observed result |
| --- | --- |
| Automated engine and file safety | XML structure, read/write attribution, decimal MB/s, IOPS, latency, profile and version matching, median, cancellation and launch exclusion; raw/invalid selectors, volume and file identity, lock and interrupted recovery cases. Windows fixtures used only owned disposable files on D:. |
| D: Acer SSD SA100, SATA / NTFS | All eight Quick Read/Write workloads passed. Stop during a separate read removed the temporary file and left no new DiskSpd process. A Standard sequential read also completed all three passes and passed the median check. |
| C: WD_BLACK SN750 SE, NVMe system volume / NTFS | Quick sequential read passed. Cleanup removed the temporary file and left no new helper process. |
| External SSD | User reported a successful run after an initial error. The initial cause is unknown; it was not independently reproduced. |
| TestLab UI | Offscreen EN/ES at the minimum layout, with 100%, 125%, 150%, and 200% scaling; no horizontal scrollbar, persistent action, localized error/result bindings, unit switching, drive refresh, CPU score and stress Stop. |
| Desktop regression | Published Temps, Disk Health, System Info, TestLab and Sidebar constructed offscreen without binding errors. Live data refresh, system refresh, reset, and idle close were exercised. This is not a tray restore or in-game FPS test. |
| Package | Self-contained portable ZIP (81,693,649 bytes) and unsigned Inno Setup candidate (61,057,447 bytes). The helper ran with System32 as working directory and was observed loading all three CRT DLLs from its local folder. Build-time missing-helper and bad-hash checks rejected their inputs. |

The Quick Both SATA run took 18.0 s and used 1.05 s of CPU time in the
engine harness. Private bytes were 10.59 MiB idle and 18.42 MiB at peak
during that run. Peak DiskSpd process commit across its passes was
19.45 MiB. These are local observations, not whole-app RAM figures. The
harness saw no new DiskSpd process while idle. Tested file sizes were
512 MiB and 1 GiB. The 256 MiB reserve is a free-space requirement, not
an additional file. No standalone whole-app or SMART overhead figure
was measured.

### SATA Repeatability Finding

A 1 GiB sequential Q1T1 comparison first showed 421.53 MB/s in Quick
and a 17.41 MB/s Standard median. On the **same** owned 1 GiB file,
keeping queue depth, worker count, block size and cache flags fixed,
both timings ran fast and later slow:

| Warm-up / measurement | MB/s in run order |
| --- | ---: |
| 1 s / 5 s | 441.66 |
| 0 s / 2 s | 467.14 |
| 1 s / 2 s | 458.23 |
| 0 s / 5 s | 161.48 |
| 1 s / 5 s | 19.50 |
| 0 s / 2 s | 18.87 |

DiskSpd bytes, operation counts and elapsed time verify the rates.
Q1 latency rose from about 2.2 ms to over 51 ms as throughput dropped.
This demonstrates variability across repeated passes on the same setup,
not a fixed Standard-only slowdown or a unit conversion error. The cause
was not isolated. Do not change timings, discard slow results, or infer
a hardware fault from this observation. Recheck on another idle system
and another SATA drive before making performance claims.

### Release Decision

- **Release blocker:** run a clean Windows x64 installation without an
  existing development CRT. Verify portable launch, installer launch,
  upgrade/uninstall, and a real TestLab run from the installed app. The
  local package was built and exercised through the harness, not installed
  on a clean machine. The QA installer is unsigned.
- **Important, non-blocking to local QA:** HDD, independent USB and ReFS,
  live device loss and Windows shutdown, physical DPI transitions, clipboard
  paste, active-game FPS, live network changes, and interactive tray coverage.
  CrystalDiskMark comparison was not performed. Do not infer failed drive
  health from an outlying pass.
- **Future:** collect repeatability baselines across more drives and
  enclosures once the release candidate passes clean-machine QA.
