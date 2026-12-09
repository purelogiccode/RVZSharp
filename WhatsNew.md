# What's new in RVZSharp

Release highlights, newest first. The full announcements are in
[`docs/release-notes-1.4.0.md`](docs/release-notes-1.4.0.md),
[`docs/release-notes-1.3.1.md`](docs/release-notes-1.3.1.md),
[`docs/release-notes-1.3.0.md`](docs/release-notes-1.3.0.md),
[`docs/release-notes-1.2.0.md`](docs/release-notes-1.2.0.md),
[`docs/release-notes-1.1.1.md`](docs/release-notes-1.1.1.md),
[`docs/release-notes-1.1.0.md`](docs/release-notes-1.1.0.md) and
[`docs/release-notes-1.0.0.md`](docs/release-notes-1.0.0.md).

## 1.4.0 (2026-12-09)

A distribution release. The public API stays compatible with 1.0.0.

- **macOS Apple Silicon only** - macOS releases now ship solely as
  `rvzsharp_v<version>_osx-arm64.dmg`; the Intel macOS bundle is discontinued. Intel Macs
  can use the `RVZSharp.Cli` .NET tool package.
- **NuGet only on nuget.org** - GitHub Releases no longer attach `.nupkg` files; they
  contain the CLI archives and `SHA256SUMS.txt`; WinGet manifests are submitted directly.
  The redundant `.nupkg` assets were also removed from the 1.3.1 GitHub Release.
- **Stable Apple Silicon CI** - macOS CI and release jobs are pinned to `macos-15`
  (arm64), avoiding the macOS 26 `macos-latest` runner-capacity cancellations.
- **Includes the 1.3.1 fixes** - streamed writer batches (32-bit OOM fix), in-place Wii
  sector decryption, and no `ILLink.Tasks` NuGet dependency.
- **Tests** - **614 library tests** and **106 CLI tests** per framework, plus the slow and
  Dolphin differential suites.

## 1.3.1 (2026-12-09)

A memory and packaging patch. The public API stays compatible with 1.0.0.

- **32-bit OOM fixed** - `RvzWriter`/`WiaWriter` stream compressed groups to the output in
  bounded batches instead of retaining the whole disc (~1.5 GB for a full Wii image), so
  conversions complete in a 32-bit process. The group table is written into a reserved area
  and the head is patched at the end; Wii partition decryption writes directly into its
  destination buffers.
- **Packaging** - `Microsoft.NET.ILLink.Tasks` is no longer a dependency of the `RVZSharp`
  package; the SDK supplies the matching linker pack per target framework.
- **Dependencies** - Meziantou.Analyzer 3.0.346, Microsoft.NET.Test.Sdk 18.13.0,
  xunit.runner.visualstudio 4.0.2, Serilog 4.4.2, Serilog.Sinks.Console 6.1.2,
  Serilog.Sinks.File 8.0.0 and Microsoft.SourceLink.GitHub 11.0.101; the WinGet manifest
  uses the raw LICENSE URL to avoid transient GitHub blob 503s.
- **Tests** - **614 library tests** and **106 CLI tests** per framework, plus the slow and
  Dolphin differential suites; a regression test asserts group data is streamed before the
  input is fully read.

## 1.3.0 (2026-11-27)

A distribution and compatibility release. The public API stays compatible with 1.0.0.

- **.NET 8 through .NET 11** - library, CLI and tests target `net8.0`/`net9.0`/`net10.0`/
  `net11.0` with C# 15; benchmarks target `net11.0`.
- **Two NuGet packages** - `RVZSharp` (library) and the new multi-target `RVZSharp.Cli`
  .NET tool package (`rvzsharp` command).
- **WinGet** - Windows CLI releases are published as `PureLogicCode.RVZSharp`.
- **Release archives** - Linux bundles are `.tar.gz`, Apple Silicon macOS bundles are
  `.dmg`, and Windows/macOS Intel bundles remain `.zip`.
- **Quoted paths fixed** - literal surrounding quotes are stripped from CLI arguments and
  file-open errors include the path.
- **Dependencies** - coverlet.collector 10.1.1, Meziantou.Analyzer 3.0.342,
  Microsoft.NET.Test.Sdk 18.12.0 (CVE-2026-105544 fix), Microsoft.SourceLink.GitHub
  10.0.404 and ZstdSharp.Port 0.9.1.
- **Tests** - **613 library tests** and **106 CLI tests** per framework, plus **301 slow
  tests** per framework.

## 1.2.0 (2026-11-06)

A security, robustness and tooling release. The public API stays compatible with 1.0.0.

- **Dolphin-compatible convert defaults** - `-f` defaults to RVZ, `-b` to 128 KiB for
  GCZ/RVZ and 2 MiB for WIA/CISO/WBFS, `-c` to Zstandard for RVZ and LZMA2 for WIA, and
  `-l` to 5. A plain `rvzsharp convert -i game.iso -o game.rvz` now works.
- **Hostile-input hardening** - bounded WIA disc structs, TGC FST/DOL and unsigned 32-bit
  extraction sizes, GCZ block tables, NFS continuation files, FST depth/path budgets,
  section/multipart stream arithmetic, raw-data overflow checks, and PRNG/PURGE argument
  validation. The CLI also bounds recursive extraction depth.
- **Diagnostics** - every warning/error/fatal log is forwarded to the bug-report API;
  expected failures stay at Information; bug reports always keep the required
  Environment/Error/Exception sections within the 4,000-character limit; unhandled and
  unobserved exceptions are captured and flushed; log setup survives an unwritable temp
  directory.
- **CI and docs** - CodeQL `security-extended`, dependency review, cross-platform CI,
  DocFX API reference under `/api/`, SECURITY/contributing documentation, and wiki + Pages
  side menus.
- **Tests and bundles** - **613 library tests** per framework, **97 CLI tests**; six
  framework-dependent single-file bundles (`win-x64`, `win-arm64`, `linux-x64`,
  `linux-arm64`, `osx-x64`, `osx-arm64`) with `LICENSE`, `README.md`, `WhatsNew.md` and
  `THIRD-PARTY-NOTICES.md`.

## 1.1.1 (2026-10-11)

A correctness and packaging patch. The public API stays compatible with 1.0.0 (checked at
pack time against the published package via `PackageValidationBaselineVersion`).

- **Zstd encoder memory** — chunks are compressed one-shot (Dolphin's `ZSTD_compress`),
  so level 22 no longer reserves ~128 MiB per parallel worker; the output is unchanged
  standard Zstandard (a level-22 file decodes byte-identically in `dolphin-tool`).
- **NuGet packaging** — no empty `.snupkg` (the assemblies carry embedded PDBs); only
  the `.nupkg` ships.
- **Differential testing** — the slow suite cross-checks every RVZ codec against the
  real `dolphin-tool` in both directions (the repo-root `DolphinTool.exe` is used by
  default). **610 library tests** per framework, 57 CLI tests, 276 real-file tests.

## 1.1.0 (2026-10-09)

A feature and correctness release. The public API stays compatible with 1.0.0 (checked at
pack time against the published package via `PackageValidationBaselineVersion`).

### Formats & verification

- **Legacy writers** — `CisoWriter`, `WbfsWriter` and `TgcWriter` complete the container
  matrix and are exposed as `convert -f ciso|wbfs|tgc`; all-zero blocks/clusters are stored
  absent, so scrubbed images shrink.
- **Wii verification** — `DiscVerifier` walks every partition's h0/h1/h2/h3 hash tree plus
  the TMD/H3 tables and reports per-partition issues (`verify --partitions`).
- **Retail ticket keys** — partition keys are now decrypted from the ticket with the Wii
  common key (Dolphin: `TicketReader::GetTitleKey`), so `verify --partitions`, `extract`
  and RVZ writing work on real encrypted discs; RVZ/WIA inputs prefer the container's
  authoritative partition key. `WiiVolume.GetTitleKey(ticket)` exposes the decryption.
- **Extract fixes** — `tmd.bin`/`cert.bin`/`h3.bin` are read at their partition-relative
  offsets (they previously used the wrong base), `h3.bin` is skipped for hashless discs,
  and partition headers are printed by `extract --list`.
- **WBFS fixes** — `hd_sector_count` is relative to the stream position, and the disc
  header copy is written at offset `0x200` for tools that identify discs without decoding.
- **Zero-group decode** — RVZ/WIA partition chunks that are entirely zeroes (padding,
  emptied areas) are stored as zero-size groups with no exception lists; the reader
  decodes them back to zeroes instead of rejecting the missing lists.
- **FST hardening** — corrupt file-system tables fail with a format error instead of an
  internal exception.

### CLI

- `--json` for `convert` and `verify`, `-` stdin/stdout piping, and
  `rvzsharp completions bash|zsh|fish|powershell`. Logs and progress go to stderr, so
  stdout stays machine-readable (including `convert -f iso --json`).
- `convert --verify` honors Ctrl+C (exit code 130) during hashing and verification, and
  writer progress is monotonic, reaching exactly 1.0 when the last byte is read.
- **Extract path safety** — `-s` paths and image file names can no longer escape the
  output folder (absolute paths stay under `-o`, `..` is rejected, hostile names fail
  with a format error); `decode -h` prints usage (exit 0), help runs skip the telemetry
  wait/update prompt, and Ctrl+C is observed while spooling stdin in every command.

### Performance & robustness

- Thread-safe `ReadAt` with a 16 MiB LRU decoded-unit cache, binary-search area lookup and
  ArrayPool group reads; parallel group compression and parallel RVZ/WIA full-image decode
  (`--threads`, byte-identical output for any thread count); parser caps plus a
  mutation/fuzz robustness suite; Native AOT/trimming validated.
- `IBlobReader.Length`, the async API (`CopyToAsync`/`ReadFullyAsync`/`WriteAsync`), split
  plain ISO (`game.part0.iso`), `BlobStream`, `DiscInfo`, `Scrub` and path overloads.
- Parallel decode/encode failures now surface the original exception
  (e.g. `RvzFormatException`) instead of `AggregateException`.

### Tooling & packaging

- GitHub Actions CI (fast tests on `net8.0`/`net9.0`/`net10.0` with coverage, pack with API
  validation + embedded SPDX 2.2 SBOM, smoke-tested CLI artifact) and Dependabot.
- **Release automation** — pushing a `v<version>` tag builds per-platform CLI bundles
  for six runtimes (`win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-x64`,
  `osx-arm64`), packs the NuGet package, creates the GitHub Release (notes from
  `docs/release-notes-<version>.md`) and pushes stable versions to nuget.org; `docs/` is
  mirrored to the repository wiki and deployed to GitHub Pages (side menu in both).
- **Lean CLI bundles** — `rvzsharp_v<version>_<rid>.zip` ships the `RVZSharp` executable
  (`RVZSharp.exe` on Windows) as a framework-dependent single-file binary (the .NET 10
  runtime is not embedded and is installed once on the target machine) plus `LICENSE`,
  `README.md`, `WhatsNew.md` and `THIRD-PARTY-NOTICES.md`.
- **609 library tests** on each target framework plus **57 CLI tests** and 276 real-file slow tests (90 RVZ games).

## 1.0.0 (2026-08-15)

First stable release: byte-exact RVZ/WIA decoding and encoding, GCZ writing, legacy decoders
(GCZ, CISO/WBI, WBFS incl. split files, TGC, NFS, plain ISO), Dolphin-compatible CLI and a
fully documented library API. See
[`docs/release-notes-1.0.0.md`](docs/release-notes-1.0.0.md) for the full announcement.
