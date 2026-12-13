# Overseer Storage Benchmark Proof of Concept

This console diagnostic lives alongside Overseer. The TestLab Storage page and
the application installer do not load or distribute this diagnostic. It requires
x64 Windows 10 version 1803 or later and the .NET 8 SDK for local builds.

See [the source-build and licensing audit](SOURCE-BUILD.md) for the planned
independently compiled helper. The binary preparation below reproduces the
original local diagnostic only.

See [the Phase 3 engine documentation](STORAGE-ENGINE.md) for the shared runner,
production benchmark profiles, recovery model, and automated checks.

## Prepare and run

1. Obtain the ZIP from the [official Microsoft DiskSpd v2.3 release][release]
   and read the EULA included with it.
2. From this directory, prepare the local copy and build:

   ```powershell
   .\Prepare-DiskSpd.ps1 -Archive 'C:\path\to\DiskSpd.ZIP'
   dotnet build -c Release
   ```

3. Use the explicit drive letter you want to inspect. The examples use X: as
   a placeholder. Only the probe writes bulk data (a single 16 MiB setup file).

   ```powershell
   $poc = '.\bin\Release\net8.0-windows\Overseer.StorageBenchmarkPoc.dll'
   dotnet $poc self-test
   dotnet $poc volume X:
   dotnet $poc profiles
   dotnet $poc probe X:
   dotnet $poc validate-profiles X:
   ```

The build launches no tests and downloads no tools. The preparation script
checks Microsoft's [published ZIP digest][assets] and the executable's pinned
SHA-256. It extracts only `amd64/diskspd.exe` and `EULA` into ignored local
artifacts. The runner checks the executable hash again using an open file
handle, then starts it by its absolute, resolved path.

## Version and distribution

The selected official build is DiskSpd **2.3.0 amd64**, release tag **v2.3**.
The executable is 525,704 bytes (about 513 KiB), or approximately 206 KiB
compressed in the upstream ZIP. The EULA adds 7,723 bytes uncompressed.
There is no production installer size increase.

The [source tree's MIT license][license] requires its copyright and permission
notice to accompany copies or substantial portions. The official binary ZIP
also includes a separate EULA whose scope clause restricts publishing copies
and transferring the software. This proof of concept uses a local copy of that
binary. For production, resolve binary redistribution with Microsoft or
review the licensing and notices for an independently built distribution
before changing packaging.

## Workload methodology

Common flags are `-Rxml -L -Su -n -t1 -W0 -d2 -C0`. These request XML,
latency, unbuffered I/O, no affinity pinning, one worker per target, zero
warmup, a two-second measurement, and zero cooldown. DiskSpd 2.3's `-o`
specifies outstanding requests per target per worker. Q1 runs synchronously
under this configuration. `-Su` bypasses the OS file cache. The device's own
cache may still participate. The planned writes use `-w100 -Z1M` with a
random-data source buffer and no write-through. The read setting is
`-w0`.

| Configuration | Profile-specific flags |
|---|---|
| Sequential 1 MiB Q8T1 | `-b1048576 -s1048576 -o8` |
| Sequential 1 MiB Q1T1 | `-b1048576 -s1048576 -o1` |
| Random 4 KiB Q32T1 | `-b4096 -r4096 -o32` |
| Random 4 KiB Q1T1 | `-b4096 -r4096 -o1` |

Only Sequential 1 MiB Q1T1 Read can execute a measured workload. All eight
read/write combinations were validated via DiskSpd's `-Rpxml` on an empty
disposable target. That mode echoes its normalized profile without running
I/O. None of these commands exposes raw flags, DiskSpd file creation, custom
target paths, DiskSpd profiles supplied by the user, or write measurements.
See Microsoft's [flag documentation][flags] and [XML result documentation][results].

## Volume, file, and process safety

- Select an explicit drive-letter mount. Windows reports its volume GUID,
  filesystem, logical sector size, caller-available free space, and read-only
  and ACL flags. The letter must resolve to the same volume root by handle.
  Only writable NTFS or ReFS roots are eligible. Network shares, folder-only
  mounts, SUBST directories, removable volumes without ACLs, and raw devices
  are excluded from execution.
- A volume may map to multiple Windows disk numbers. The diagnostic queries
  [volume disk extents][extents] and reports the model and bus for each
  returned number when available. A single disk number can also represent a
  virtual or aggregated device. One disk can host several volumes. Permissions
  and driver limitations can leave metadata unavailable. SMART remains
  unassigned until a reliable Windows-to-smartctl device match exists. The
  existing Disk Health model-name matching is insufficient for that assignment.
- Setup requires room for the file plus a 256 MiB reserve. The app atomically
  creates a new GUID-named directory with a protected ACL for the current
  Windows user. Under that directory it creates one regular file with
  CreateNew, fills it with non-sparse random bytes, and flushes it to disk.
  Setup time is outside the DiskSpd measurement. The volume GUID prevents a
  drive-letter change from redirecting I/O.
- The app holds the directory and the file open without sharing delete access.
  It rechecks the final handle paths, object attributes, link count, and file
  length before every launch. Cleanup checks the file ID before marking that
  file for deletion and removes the owned directory by handle only if empty.
  Existing files and directory contents are never enumerated for deletion.
  This assumes a trusted current Windows user, administrator, and filesystem.
- The child joins a Windows Job Object at process creation and starts
  suspended. The Job Object uses kill-on-close, including if the parent crashes.
  Asynchronous bounded pipes capture stdout and stderr. Cancellation and
  timeout terminate the job and allow up to five seconds for exit and pipe
  drain. The runner records the exit code when observable, stderr, and the
  reason for stopping. If a driver stalls or another handle blocks cleanup, the
  diagnostic reports the leftover path. An abrupt parent kill can leave a
  test file because no cleanup code ran. The diagnostic prints its path before
  starting and never sweeps matching directory names. A production recovery
  journal would need to bind the path to the volume and file/directory IDs;
  otherwise leftover cleanup requires manual verification.

## Validation and results

The Release build and parser checks passed. The fixture keeps the parsed
fields from a v2.3 result and replaces the local path with a placeholder.
Throughput is calculated from bytes divided by the actual time recorded in
XML. MB/s uses 1,000,000 bytes; MiB/s uses 1,048,576 bytes.

On local NTFS volume D:, Windows reported disk 0, Acer SSD SA100 1920GB,
SATA, with SMART unassigned. The probe captured in the fixture passed the exact flags
`-Rxml -L -Su -n -t1 -W0 -d2 -C0 -b1048576 -o1 -s1048576 -w0`
and a verified file path. DiskSpd returned exit code 0 and no stderr.

| Measured time | Read bytes | Read operations | MB/s | MiB/s | IOPS | Mean read latency | Benchmark bytes written |
|---|---:|---:|---:|---:|---:|---:|---:|
| 2.00 s | 1,041,235,968 | 993 | 520.62 | 496.50 | 496.50 | 2.008 ms | 0 |

The child took 2.06 seconds end to end and had 3,411,968 bytes (3.25 MiB)
of peak process commit, as reported by Windows Job Object accounting.
That excludes .NET, setup allocations, and device cache. The small file is
read repeatedly, and trial throughput varied substantially. These are
integration measurements and should not be used as a drive score.

A separate isolated check terminated active child processes on cancellation and
timeout (both returned exit code 1), verified the test directory was removed,
and confirmed file cleanup refused an incorrect identity. Live ReFS,
removable-device, spanned-volume, and forced-parent-death checks remain open.

## Proposed production split

- `VolumeDiscovery` reports benchmarkable volumes and disk metadata.
- `BenchmarkFile` owns a verified test file lease and defines teardown.
- `DiskSpdRunner` supervises the pinned helper, cancellation, and timeout.
- `Workload` and `DiskSpdXml` own typed profiles and measured results.
- A future `StorageBenchmarkService` would orchestrate these components off the
  WPF dispatcher behind TestLab's shared test coordinator. It would own
  admission, progress, and result handling before any public launch control
  is connected.

[release]: https://github.com/microsoft/diskspd/releases/tag/v2.3
[assets]: https://github.com/microsoft/diskspd/releases/expanded_assets/v2.3
[license]: https://github.com/microsoft/diskspd/blob/v2.3/LICENSE
[flags]: https://github.com/microsoft/diskspd/wiki/Command-line-and-parameters
[results]: https://github.com/microsoft/diskspd/wiki/Analyzing-test-results
[extents]: https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ni-winioctl-ioctl_volume_get_volume_disk_extents
