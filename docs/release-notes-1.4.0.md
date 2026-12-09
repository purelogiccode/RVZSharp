# RVZSharp 1.4.0 Release Notes

RVZSharp 1.4.0 is a **distribution release**. The public API stays compatible with 1.0.0.

> **Companion GUI:** [RVZStudio](https://github.com/purelogiccode/RVZStudio) is the desktop
> GUI for RVZSharp, maintained alongside this repository.

## Highlights

- **macOS is Apple Silicon only** — the `osx-x64` Intel bundle is discontinued. macOS
  releases now ship solely as `rvzsharp_v<version>_osx-arm64.dmg`, built on GitHub's
  `macos-15` Apple Silicon runner. Intel Macs can still install the `RVZSharp.Cli` .NET
  tool package (or build from source), but there is no Intel macOS archive.
- **NuGet packages live only on nuget.org** — GitHub Releases no longer attach `.nupkg`
  files. Each release contains the CLI archives and `SHA256SUMS.txt`. The `RVZSharp` and
  `RVZSharp.Cli` packages are published exclusively to nuget.org, and the WinGet manifests
  are submitted directly to `microsoft/winget-pkgs` instead of being bundled with the
  release. The redundant `.nupkg` assets were also removed from the existing 1.3.1 GitHub
  Release.
- **Stable Apple Silicon CI** — macOS CI and release jobs are pinned to `macos-15`
  (arm64). `macos-latest` moved to the macOS 26 arm64 image, which had runner-capacity
  problems that cancelled jobs before they started.
- **Includes the 1.3.1 fixes** — the writer streams compressed groups in bounded batches
  instead of retaining the whole disc (fixes the 32-bit `OutOfMemoryException` reports),
  Wii partition decryption writes directly into its destination buffers, and the library
  no longer declares `Microsoft.NET.ILLink.Tasks` as a NuGet dependency.

## Install

### Library

```bash
dotnet add package RVZSharp --version 1.4.0
```

### CLI

```bash
dotnet tool install -g RVZSharp.Cli --version 1.4.0
rvzsharp --help
```

On Windows, WinGet installs the portable bundle and its .NET 11 runtime dependency:

```powershell
winget install PureLogicCode.RVZSharp
```

### CLI downloads (1.4.0 bundles)

The bundles are **framework-dependent single-file** executables: install the
[.NET 11 Runtime](https://dotnet.microsoft.com/download/dotnet/11.0) first. Windows ships
as `.zip`, Linux as `.tar.gz`, and Apple Silicon macOS as `.dmg`.

| Asset | Platform |
|---|---|
| `rvzsharp_v1.4.0_win-x64.zip` | Windows 10/11, x64 |
| `rvzsharp_v1.4.0_win-arm64.zip` | Windows 11, arm64 |
| `rvzsharp_v1.4.0_linux-x64.tar.gz` | Linux, x64 |
| `rvzsharp_v1.4.0_linux-arm64.tar.gz` | Linux, arm64 |
| `rvzsharp_v1.4.0_osx-arm64.dmg` | macOS, Apple Silicon |

Each archive contains `RVZSharp` (`RVZSharp.exe` on Windows), `LICENSE`, `README.md`,
`WhatsNew.md` and `THIRD-PARTY-NOTICES.md`. Extract Linux bundles with
`tar -xzf rvzsharp_v1.4.0_linux-x64.tar.gz` (or `linux-arm64`), and open the Apple Silicon
`.dmg` to copy `RVZSharp`.

## Verification

- Clean Release build with zero warnings on all four target frameworks.
- **614 library tests** and **106 CLI tests** on each of `net8.0`, `net9.0`, `net10.0`
  and `net11.0`; **301 slow/real-file tests** on each framework.
- Differential matrix against Dolphin's `dolphin-tool` in both directions.
- Package validation against the 1.0.0 baseline; the packed library lists only
  `LZMA-SDK`, `SharpZipLib` and `ZstdSharp.Port` and carries an embedded SPDX 2.2 SBOM.
- DocFX API reference builds with zero warnings; the packed `.NET tool` is installed from
  a local feed and `rvzsharp --help` is smoke-tested.

## NuGet

- **RVZSharp 1.4.0** — `net8.0`, `net9.0`, `net10.0`, `net11.0`; XML docs and embedded PDBs.
- **RVZSharp.Cli 1.4.0** — multi-target .NET tool (`net8.0` through `net11.0`), command
  `rvzsharp`.
