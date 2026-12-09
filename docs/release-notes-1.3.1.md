# RVZSharp 1.3.1 Release Notes

RVZSharp 1.3.1 is a **memory and packaging patch**. The public API stays compatible with
1.0.0.

> **Companion GUI:** [RVZStudio](https://github.com/purelogiccode/RVZStudio) is the desktop
> GUI for RVZSharp, maintained alongside this repository.

## Highlights

- **32-bit OOM fixed** — `RvzWriter` and `WiaWriter` used to retain every compressed group
  until the whole disc had been read. A full Wii image needs roughly 1.5 GB of compressed
  group data, which exhausts the ~2 GB user address space of a 32-bit process and produced
  the reported `OutOfMemoryException` failures. Compressed batches are now written straight
  to the (seekable) output in disc order. The group table is placed in a reserved area
  (Dolphin's `headers_size_upper_bound` approach) and the file head/disc struct are patched
  at the end; if a codec expands the table past the reserve, it is appended after the group
  data. Queued batch payloads are capped at 128 MiB, independent of the thread count.
- **Lower partition allocations** — Wii partition sectors are decrypted directly into their
  destination buffers, removing two per-sector copies (~4 MiB per 2 MiB region).
- **Packaging fixed** — `Microsoft.NET.ILLink.Tasks` is no longer declared as a dependency of
  the `RVZSharp` NuGet package. The package was leaking that build-only package to consumers
  on every target framework; the .NET SDK supplies the matching linker pack itself.
- **Dependencies** — Meziantou.Analyzer 3.0.346, Microsoft.NET.Test.Sdk 18.13.0,
  xunit.runner.visualstudio 4.0.2, Serilog 4.4.2, Serilog.Sinks.Console 6.1.2,
  Serilog.Sinks.File 8.0.0 and Microsoft.SourceLink.GitHub 11.0.101.
- **WinGet URL** — manifests point `LicenseUrl` at the raw LICENSE file to avoid transient
  GitHub blob 503s during validation.
- **Docs and tooling** — README has a NuGet badge for the CLI, the writer memory guidance is
  current, and shared ReSharper settings are committed.

## Install

### Library

```bash
dotnet add package RVZSharp --version 1.3.1
```

### CLI

```bash
dotnet tool install -g RVZSharp.Cli --version 1.3.1
rvzsharp --help
```

On Windows, WinGet installs the portable bundle and its .NET 11 runtime dependency:

```powershell
winget install PureLogicCode.RVZSharp
```

### CLI downloads (1.3.1 bundles)

The bundles are **framework-dependent single-file** executables: install the
[.NET 11 Runtime](https://dotnet.microsoft.com/download/dotnet/11.0) first. Linux ships
as `.tar.gz`, Apple Silicon macOS as `.dmg`, and Windows/macOS Intel as `.zip`.

| Asset | Platform |
|---|---|
| `rvzsharp_v1.3.1_win-x64.zip` | Windows 10/11, x64 |
| `rvzsharp_v1.3.1_win-arm64.zip` | Windows 11, arm64 |
| `rvzsharp_v1.3.1_linux-x64.tar.gz` | Linux, x64 |
| `rvzsharp_v1.3.1_linux-arm64.tar.gz` | Linux, arm64 |
| `rvzsharp_v1.3.1_osx-x64.zip` | macOS, Intel |
| `rvzsharp_v1.3.1_osx-arm64.dmg` | macOS, Apple Silicon |

Each archive contains `RVZSharp` (`RVZSharp.exe` on Windows), `LICENSE`, `README.md`,
`WhatsNew.md` and `THIRD-PARTY-NOTICES.md`. Extract Linux bundles with
`tar -xzf rvzsharp_v1.3.1_linux-x64.tar.gz` (or `linux-arm64`), and open the Apple Silicon
`.dmg` to copy `RVZSharp`.

## Verification

- Clean Release build with zero warnings on all four target frameworks.
- **614 library tests** and **106 CLI tests** on each of `net8.0`, `net9.0`, `net10.0`
  and `net11.0`; **301 slow/real-file tests** on each framework.
- Differential matrix against Dolphin's `dolphin-tool` in both directions (the streaming
  layout decodes byte-exactly in Dolphin).
- Package validation against the 1.0.0 baseline, with the packed library no longer listing
  `Microsoft.NET.ILLink.Tasks` as a dependency, and an embedded SPDX 2.2 SBOM.
- DocFX API reference builds with zero warnings; the packed `.NET tool` is installed from a
  local feed and `rvzsharp --help` is smoke-tested.

## NuGet

- **RVZSharp 1.3.1** — `net8.0`, `net9.0`, `net10.0`, `net11.0`; XML docs and embedded PDBs.
- **RVZSharp.Cli 1.3.1** — multi-target .NET tool (`net8.0` through `net11.0`), command
  `rvzsharp`.
