using RVZSharp.Blobs;
using RVZSharp.Interfaces;
using RVZSharp.Models;
using RVZSharp.Tests.Helpers;

namespace RVZSharp.Tests;

/// <summary>
/// End-to-end RvzWriter tests: convert a synthetic disc image (GameCube or Wii, with random
/// data, zero regions, LFG junk, and hash exceptions) to RVZ and decode it back to the exact
/// same bytes.
/// </summary>
public class RvzWriterTests
{
    /// <summary>Compression/packing combinations used by the writer round-trip tests.</summary>
    public static TheoryData<CompressionType, bool> CompressionCases => new()
    {
        { CompressionType.None, false },
        { CompressionType.None, true },
        { CompressionType.Zstd, false },
        { CompressionType.Zstd, true },
        { CompressionType.Bzip2, true },
        { CompressionType.Lzma, true },
        { CompressionType.Lzma2, true }
    };

    /// <summary>Verifies that game cube ISO round trips.</summary>
    [Theory]
    [MemberData(nameof(CompressionCases))]
    public void GameCubeIso_RoundTrips(CompressionType compression, bool packing)
    {
        var iso = BuildGcIso();
        var rvz = Convert(iso, compression, packing);
        Assert.Equal(iso, Decode(rvz));
    }

    /// <summary>Verifies that Wii ISO round trips.</summary>
    [Theory]
    [MemberData(nameof(CompressionCases))]
    public void WiiIso_RoundTrips(CompressionType compression, bool packing)
    {
        var key = Enumerable.Range(0, 16).Select(i => (byte)(i * 3 + 1)).ToArray();
        var iso = TestWiiIsoBuilder.Build(key, 130, TestWiiIsoBuilder.RandomData(130),
            corruptSomeHashes: true);
        var rvz = Convert(iso, compression, packing);
        Assert.Equal(iso, Decode(rvz));
    }

    /// <summary>Verifies that Wii ISO with FST split round trips.</summary>
    [Theory]
    [MemberData(nameof(CompressionCases))]
    public void WiiIso_WithFstSplit_RoundTrips(CompressionType compression, bool packing)
    {
        // A partition with an FST area, so the writer splits it into two data entries.
        var key = Enumerable.Range(0, 16).Select(i => (byte)(i * 3 + 1)).ToArray();
        var iso = TestWiiIsoBuilder.Build(key, 130, TestWiiIsoBuilder.RandomData(130));
        // Point the FST at 0x40: size 0x40 (shifted) → split point after 2 MiB of data.
        WriteBe32(iso, TestWiiIsoBuilder.PartitionOffset + 0x424, 0x40 >> 2);
        WriteBe32(iso, TestWiiIsoBuilder.PartitionOffset + 0x428, 0x40 >> 2);
        var rvz = Convert(iso, compression, packing);
        Assert.Equal(iso, Decode(rvz));
    }

    /// <summary>Verifies that Wii ISO modified hash padding round trips.</summary>
    [Fact]
    public void WiiIso_ModifiedHashPadding_RoundTrips()
    {
        // Flip bytes inside the hash-area padding fields of a sector: the writer must emit
        // full 20-byte hash exceptions with Dolphin's overlapping windows (offsets +0 and
        // +12 for the 32-byte paddings, WIABlob.cpp:1452-1455). A partial trailing hash
        // would desync the fixed 22-byte exception entries.
        var key = Enumerable.Range(0, 16).Select(i => (byte)(i * 3 + 1)).ToArray();
        var iso = TestWiiIsoBuilder.Build(key, 130, TestWiiIsoBuilder.RandomData(130));
        const int dataStart = TestWiiIsoBuilder.PartitionOffset + TestWiiIsoBuilder.DataOffset;
        foreach (var paddingOffset in new[] { 0x26C, 0x320, 0x3E0 }) // padding_0/1/2 of sector 5
        {
            var at = dataStart + 5 * 0x8000 + paddingOffset;
            iso[at] ^= 0xFF;
            iso[at + 0x10] ^= 0xFF;
        }

        var rvz = Convert(iso, CompressionType.Zstd, packing: true);
        Assert.Equal(iso, Decode(rvz));
    }

    /// <summary>Verifies that Wii ISO overlapping update partition is skipped and data retained.</summary>
    [Fact]
    public void WiiIso_OverlappingUpdatePartition_IsSkipped_AndDataRetained()
    {
        // A second, overlapping partition (an update partition) whose offset lies inside the
        // first partition's data. Dolphin skips it (WIABlob.cpp:967-971); the writer must not
        // encode it as a partition and must not lose any disc data.
        var key = Enumerable.Range(0, 16).Select(i => (byte)(i * 3 + 1)).ToArray();
        var iso = TestWiiIsoBuilder.Build(key, 130, TestWiiIsoBuilder.RandomData(130));

        // Replace the partition table with the real {count, table_offset<<2} layout: two
        // entries — the game partition and an update partition at 0x200000 (inside the first
        // partition's data, which spans [0x140000, 0x550000)).
        WriteBe32(iso, 0x40000, 2);
        WriteBe32(iso, 0x40004, 0x8000 >> 2);
        WriteBe32(iso, 0x8000, 0x100000 >> 2);
        WriteBe32(iso, 0x8004, 0);
        WriteBe32(iso, 0x8008, 0x200000 >> 2);
        WriteBe32(iso, 0x800C, 0);

        // Stamp the update partition's ticket + data header (its bytes live inside partition
        // 1's data region; they just need to look like a valid partition).
        WriteBe32(iso, 0x200000, 0x10001u);
        TestWiiIsoBuilder.WriteTicketKey(iso, 0x200000, key);
        WriteBe32(iso, 0x200000 + 0x2B8, 0x40000 >> 2);
        WriteBe32(iso, 0x200000 + 0x2BC, 0x100000 >> 2);

        var rvz = Convert(iso, CompressionType.Zstd, packing: true);
        Assert.Equal(iso, Decode(rvz));

        using var ms = new MemoryStream(rvz);
        using var reader = RvzReader.Open(ms, leaveOpen: true);
        Assert.Single(reader.Partitions); // the update partition was not encoded separately
    }

    /// <summary>Verifies that Wii ISO odd sized partition data tail becomes raw.</summary>
    [Fact]
    public void WiiIso_OddSizedPartitionData_TailBecomesRaw()
    {
        // Partition data whose size is not a multiple of 0x8000: Dolphin encodes the whole
        // sectors and leaves the partial sector to be covered as raw data (WIABlob.cpp:
        // 921-933, 1039-1042) — the partition must not be bailed out entirely.
        var key = Enumerable.Range(0, 16).Select(i => (byte)(i * 3 + 1)).ToArray();
        var iso = TestWiiIsoBuilder.Build(key, 130, TestWiiIsoBuilder.RandomData(130));
        WriteBe32(iso, TestWiiIsoBuilder.PartitionOffset + 0x2BC, (uint)((130L * 0x8000 + 0x400) >> 2));

        var rvz = Convert(iso, CompressionType.Zstd, packing: true);
        Assert.Equal(iso, Decode(rvz));

        using var ms = new MemoryStream(rvz);
        using var reader = RvzReader.Open(ms, leaveOpen: true);
        Assert.Single(reader.Partitions); // encoded as a partition, not raw
    }

    /// <summary>Verifies that disc type unhashed Wii disc is still Wii.</summary>
    [Fact]
    public void DiscType_UnhashedWiiDisc_IsStillWii()
    {
        // disc_type comes from the volume, not from how the data is encoded (Dolphin:
        // WIABlob.cpp:1989-1996): a Wii disc without hashes/encryption is stored raw but is
        // still disc_type 2.
        var key = Enumerable.Range(0, 16).Select(i => (byte)(i * 3 + 1)).ToArray();
        var iso = TestWiiIsoBuilder.Build(key, 130, TestWiiIsoBuilder.RandomData(130));
        iso[0x60] = 1; // no hashes
        iso[0x61] = 1; // not encrypted

        var rvz = Convert(iso, CompressionType.Zstd, packing: true);
        Assert.Equal(iso, Decode(rvz));
        using var ms = new MemoryStream(rvz);
        using var reader = RvzReader.Open(ms, leaveOpen: true);
        Assert.Equal(DiscType.Wii, reader.Disc.DiscType);
    }

    /// <summary>Verifies that disc without magic is rejected.</summary>
    [Fact]
    public void DiscWithoutMagic_IsRejected()
    {
        // Random bytes with no GameCube/Wii disc magic are not a disc image: the writer
        // must refuse to wrap them (the resulting RVZ would decode back to bytes no
        // emulator accepts).
        var iso = new byte[0x200000];
        new Random(42).NextBytes(iso);

        using var ms = new MemoryStream();
        Assert.Throws<RvzFormatException>(() => RvzWriter.Write(
            PlainBlob.Open(new MemoryStream(iso)), ms, new RvzWriteOptions
            {
                Compression = CompressionType.Zstd,
                Packing = true
            }));
        Assert.Equal(0, ms.Length); // nothing was written
    }

    /// <summary>Verifies that all zero input without magic is rejected.</summary>
    [Fact]
    public void AllZeroInput_WithoutMagic_IsRejected()
    {
        var iso = new byte[0x200000];

        using var ms = new MemoryStream();
        Assert.Throws<RvzFormatException>(() => RvzWriter.Write(
            PlainBlob.Open(new MemoryStream(iso)), ms, RvzWriteOptions.Default));
        Assert.Equal(0, ms.Length);
    }

    /// <summary>Verifies that game cube ISO with magic at 0 x 1 c is written as game cube.</summary>
    [Fact]
    public void GameCubeIso_WithMagicAt0x1C_IsWrittenAsGameCube()
    {
        // The GameCube magic lives at 0x1C of the disc header (Dolphin: TryCreateDisc,
        // Volume.cpp), not 0x18 — the writer must classify a genuine GC disc as GameCube.
        var iso = BuildGcIso();
        Array.Clear(iso, 0x18, 4); // only the 0x1C magic is present

        var rvz = Convert(iso, CompressionType.Zstd, packing: true);
        using var ms = new MemoryStream(rvz);
        using var reader = RvzReader.Open(ms, leaveOpen: true);
        Assert.Equal(DiscType.GameCube, reader.Disc.DiscType);
    }

    /// <summary>Verifies that Wii ISO scrubbed zeroes non game partition data.</summary>
    [Fact]
    public void WiiIso_Scrubbed_ZeroesNonGamePartitionData()
    {
        // --scrub (Dolphin: ConvertCommand.cpp:170-197): the data of non-game partitions
        // (update/channel) is zeroed; the game partition and all raw areas stay intact.
        var key = Enumerable.Range(0, 16).Select(i => (byte)(i * 3 + 1)).ToArray();
        var iso = TestWiiIsoBuilder.Build(key, 130, TestWiiIsoBuilder.RandomData(130));

        // Add an update partition (type 0x10) AFTER the game partition's data
        // ([0x140000, 0x550000)): offset 0x600000, data at [0x640000, ...).
        WriteBe32(iso, 0x40000, 2);
        WriteBe32(iso, 0x40004, 0x8000 >> 2);
        WriteBe32(iso, 0x8000, 0x100000 >> 2);
        WriteBe32(iso, 0x8004, 0); // game partition type
        WriteBe32(iso, 0x8008, 0x600000 >> 2);
        WriteBe32(iso, 0x800C, 0x10); // update partition type
        WriteBe32(iso, 0x600000, 0x10001u);
        TestWiiIsoBuilder.WriteTicketKey(iso, 0x600000, key);
        WriteBe32(iso, 0x600000 + 0x2B8, 0x40000 >> 2);
        WriteBe32(iso, 0x600000 + 0x2BC, 0x100000 >> 2);

        const int updateDataStart = 0x600000 + 0x40000; // clamped to the disc end by the scrubber
        using var blob = PlainBlob.Open(new MemoryStream(iso));
        using var scrubbed = ScrubbedBlob.Create(blob);
        Assert.NotNull(scrubbed);
        var expected = new byte[iso.Length];
        iso.AsSpan(0, updateDataStart).CopyTo(expected);
        // [updateDataStart, iso.Length) is zeroed.
        scrubbed.ReadAt(0, expected);

        // The update partition's data reads as zeroes, the game partition's data is intact.
        var probe = new byte[iso.Length];
        scrubbed.ReadAt(0, probe);
        Assert.Equal(expected, probe);
        Assert.All(probe.AsSpan(updateDataStart).ToArray(), b => Assert.Equal(0, b));
        Assert.Equal(iso.AsSpan(0x140000, 0x410000).ToArray(), probe.AsSpan(0x140000, 0x410000).ToArray());

        // And the scrubbed image converts to RVZ and back byte-identically.
        using var ms = new MemoryStream();
        RvzWriter.Write(scrubbed, ms, new RvzWriteOptions
        {
            Compression = CompressionType.Zstd,
            Packing = true
        });
        Assert.Equal(expected, Decode(ms.ToArray()));
    }

    /// <summary>Verifies that Wii ISO first raw entry starts at 0 x 80.</summary>
    [Fact]
    public void WiiIso_FirstRawEntry_StartsAt0x80()
    {
        // Dolphin's raw entries skip the first 0x80 bytes of the disc: they live in the
        // disc struct's disc_header (WIABlob.cpp:902-906), and the reader serves them from
        // the disc struct. Round-trip stays byte-identical.
        var key = Enumerable.Range(0, 16).Select(i => (byte)(i * 3 + 1)).ToArray();
        var iso = TestWiiIsoBuilder.Build(key, 130, TestWiiIsoBuilder.RandomData(130));
        var rvz = Convert(iso, CompressionType.Zstd, packing: true);
        Assert.Equal(iso, Decode(rvz));

        // Check the stored raw table (the reader aligns entries down to 0x8000, so it
        // cannot be used for this assertion).
        var disc = WiaDisc.Parse(rvz.AsSpan(0x48, 0xDC));
        using var section = new MemoryStream(
            rvz.AsSpan((int)disc.RawDataEntriesOffset, (int)disc.RawDataEntriesSize).ToArray());
        using var decompressor = Compression.CompressionCodecFactory.Create(disc.Compression)
            .CreateDecompressor(section, disc.ComprData.AsSpan(0, disc.ComprDataLen),
                disc.RawDataEntriesSize, disc.NumRawDataEntries * 0x18);
        var rawTable = new byte[disc.NumRawDataEntries * 0x18];
        var total = 0;
        while (total < rawTable.Length)
        {
            var read = decompressor.Read(rawTable, total, rawTable.Length - total);
            Assert.True(read > 0);
            total += read;
        }

        Assert.Equal(0x80ul, ReadBe64(rawTable, 0));
    }

    private static ulong ReadBe64(byte[] data, int offset)
    {
        return ((ulong)ReadBe32(data, offset) << 32) | ReadBe32(data, offset + 4);
    }

    private static uint ReadBe32(byte[] data, int offset)
    {
        return (uint)((data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3]);
    }

    /// <summary>Verifies that all zero ISO produces tiny file.</summary>
    [Fact]
    public void AllZeroIso_ProducesTinyFile()
    {
        var iso = new byte[0x200000 * 3];
        iso[0x1C] = 0xC2; // GC DVD magic (0xC2339F3D) so the writer accepts the disc
        iso[0x1D] = 0x33;
        iso[0x1E] = 0x9F;
        iso[0x1F] = 0x3D;
        var rvz = Convert(iso, CompressionType.Zstd, packing: true);
        // The zero chunks become zero groups; only the tables/headers remain.
        Assert.True(rvz.Length < 0x1000, $"expected a tiny RVZ, got {rvz.Length} bytes");
        Assert.Equal(iso, Decode(rvz));
    }

    /// <summary>Verifies that junk only ISO packs with recovered seed.</summary>
    [Fact]
    public void JunkOnlyIso_PacksWithRecoveredSeed()
    {
        var seed = new byte[68];
        new Random(3).NextBytes(seed);
        var iso = new byte[0x200000];
        iso[0x1C] = 0xC2; // GC DVD magic (0xC2339F3D) so the writer accepts the disc
        iso[0x1D] = 0x33;
        iso[0x1E] = 0x9F;
        iso[0x1F] = 0x3D;
        // One junk region at an aligned offset: the encoder's scan visits the end of zero
        // runs and 32 KiB-aligned positions, so a region at an aligned offset (skip 0) is
        // what it can recover here.
        var junk = ReferencePrng.Generate(seed, 0x20000, iso.Length - 0x20000);
        junk.CopyTo(iso, 0x20000);

        var rvz = Convert(iso, CompressionType.Zstd, packing: true);
        Assert.Equal(iso, Decode(rvz));

        // With packing, the junk should be stored as a 68-byte seed + size header.
        using var ms = new MemoryStream(rvz);
        using var reader = RvzReader.Open(ms, leaveOpen: true);
        Assert.True(reader.GroupEntries.Length == 1);
        Assert.True(reader.GroupEntries[0].RvzPackedSize > 0);
    }

    /// <summary>Verifies that chunk size smaller than 2 mi b round trips.</summary>
    [Fact]
    public void ChunkSize_SmallerThan2MiB_RoundTrips()
    {
        var iso = BuildGcIso();
        using var ms = new MemoryStream();
        RvzWriter.Write(PlainBlob.Open(new MemoryStream(iso)), ms, new RvzWriteOptions
        {
            Compression = CompressionType.Zstd,
            ChunkSize = 0x8000
        });
        Assert.Equal(iso, Decode(ms.ToArray()));
    }

    /// <summary>Verifies that Wii ISO small chunks with hash exceptions round trips.</summary>
    [Fact]
    public void WiiIso_SmallChunks_WithHashExceptions_RoundTrips()
    {
        // Small chunks split the 2 MiB regions into several groups; the hash exceptions
        // must be converted to chunk-relative offsets.
        var key = Enumerable.Range(0, 16).Select(i => (byte)(i * 3 + 1)).ToArray();
        var iso = TestWiiIsoBuilder.Build(key, 130, TestWiiIsoBuilder.RandomData(130),
            corruptSomeHashes: true);
        using var ms = new MemoryStream();
        RvzWriter.Write(PlainBlob.Open(new MemoryStream(iso)), ms, new RvzWriteOptions
        {
            Compression = CompressionType.Zstd,
            ChunkSize = 0x10000
        });
        Assert.Equal(iso, Decode(ms.ToArray()));
    }

    /// <summary>Verifies that Wii ISO 6 mi b chunks round trips.</summary>
    [Fact]
    public void WiiIso_6MiBChunks_RoundTrips()
    {
        // Regression: chunks above 2 MiB span whole hash regions and must carry one exception
        // list per region (Dolphin: exception_lists_per_chunk = max(1, chunk_size / 2 MiB)).
        // The writer used to emit a single list per chunk, corrupting multi-region chunks.
        var key = Enumerable.Range(0, 16).Select(i => (byte)(i * 3 + 1)).ToArray();
        var iso = TestWiiIsoBuilder.Build(key, 130, TestWiiIsoBuilder.RandomData(130),
            corruptSomeHashes: true);
        using var ms = new MemoryStream();
        RvzWriter.Write(PlainBlob.Open(new MemoryStream(iso)), ms, new RvzWriteOptions
        {
            Compression = CompressionType.Zstd,
            ChunkSize = 0x600000
        });
        Assert.Equal(iso, Decode(ms.ToArray()));
    }

    /// <summary>Verifies that invalid chunk size throws.</summary>
    [Fact]
    public void InvalidChunkSize_Throws()
    {
        using var ms = new MemoryStream();
        Assert.Throws<ArgumentException>(() => RvzWriter.Write(
            PlainBlob.Open(new MemoryStream(new byte[0x10000])), ms, new RvzWriteOptions
            {
                ChunkSize = 0x30000 // not a power of two
            }));
    }

    /// <summary>Verifies that max threads output is identical to sequential.</summary>
    [Theory]
    [InlineData(CompressionType.Zstd)]
    [InlineData(CompressionType.Lzma2)]
    public void MaxThreads_OutputIsIdenticalToSequential(CompressionType compression)
    {
        // Parallel compression must be byte-identical to sequential: worker results are
        // appended in group order, independent of scheduling (32 KiB chunks produce enough
        // groups to span several batches).
        var iso = BuildGcIso();
        var sequential = ConvertWithThreads(iso, compression, chunkSize: 0x8000, maxThreads: 1);
        var parallel = ConvertWithThreads(iso, compression, chunkSize: 0x8000, maxThreads: 4);
        Assert.Equal(sequential, parallel);
    }

    /// <summary>Verifies that negative max threads throws.</summary>
    [Fact]
    public void NegativeMaxThreads_Throws()
    {
        var iso = BuildGcIso();
        using var ms = new MemoryStream();
        Assert.Throws<ArgumentException>(() => RvzWriter.Write(
            PlainBlob.Open(new MemoryStream(iso)), ms, new RvzWriteOptions { MaxThreads = -1 }));
        Assert.Equal(0, ms.Length);
    }

    private static byte[] ConvertWithThreads(byte[] iso, CompressionType compression,
        int chunkSize, int maxThreads)
    {
        using var ms = new MemoryStream();
        RvzWriter.Write(PlainBlob.Open(new MemoryStream(iso)), ms, new RvzWriteOptions
        {
            Compression = compression,
            ChunkSize = chunkSize,
            MaxThreads = maxThreads
        });
        return ms.ToArray();
    }

    /// <summary>Verifies that chunk size multiple of 2 mi b round trips.</summary>
    [Fact]
    public void ChunkSize_MultipleOf2MiB_RoundTrips()
    {
        // 6 MiB: a multiple of 2 MiB that is not a power of two — valid per Dolphin
        // (DiscUtils.cpp:210-236), previously rejected by the writer and the CLI.
        var iso = new byte[0x600000 * 3 + 0x1234];
        new Random(9).NextBytes(iso);
        iso[0x1C] = 0xC2; // GC DVD magic (0xC2339F3D)
        iso[0x1D] = 0x33;
        iso[0x1E] = 0x9F;
        iso[0x1F] = 0x3D;

        using var ms = new MemoryStream();
        RvzWriter.Write(PlainBlob.Open(new MemoryStream(iso)), ms, new RvzWriteOptions
        {
            Compression = CompressionType.Zstd,
            ChunkSize = 0x600000
        });
        Assert.Equal(iso, Decode(ms.ToArray()));
    }

    /// <summary>Verifies that legacy formats convert to RVZ and decode back.</summary>
    [Fact]
    public void LegacyFormats_ConvertToRvz_AndDecodeBack()
    {
        // GCZ, TGC, NFS, WIA and a small-block CISO all convert to RVZ and decode to the
        // original image bytes. (WBFS is omitted: its fixed 9.4 GiB size would make the test
        // read gigabytes of zero clusters.)
        var iso = BuildGcIso();

        var gcz = TestLegacyBuilders.BuildGcz(iso);
        Assert.Equal(iso, RoundTripViaRvz(gcz));

        var (tgc, tgcIso) = TestLegacyBuilders.BuildTgc();
        Assert.Equal(tgcIso, RoundTripViaRvz(tgc, tgcIso.Length));

        // WIA (from the RVZ builder with a WIA mode) converts to RVZ and back.
        var spec = new RvzSpec
        {
            IsWia = true,
            Compression = CompressionType.None,
            ChunkSize = WiaDisc.GroupSize,
            RawSize = 3 * 0x8000 + 0x1234,
            RawTailSize = 0x9000,
            Seed = 4
        };
        var wia = TestRvzBuilder.Build(spec);
        var wiaIso = TestRvzBuilder.BuildWithIso(spec).Iso;
        Assert.Equal(wiaIso, RoundTripViaRvz(wia, wiaIso.Length));

        // CISO with a small block size keeps the image small.
        var ciso = TestLegacyBuilders.BuildCiso(iso, blockSize: 0x100, presentBlocks: Enumerable.Range(0, 0x4200));
        Assert.Equal(iso, RoundTripViaRvz(ciso, iso.Length));
    }

    /// <summary>Verifies that NFS converts to RVZ and decode back.</summary>
    [Fact]
    public void Nfs_ConvertsToRvz_AndDecodeBack()
    {
        var key = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
        var (nfs, nfsIso) = TestLegacyBuilders.BuildNfs(key, blockCount: 5, ranges: [(0u, 5u)]);

        // NFS only opens when its directory is named "content" (Dolphin's requirement).
        var dir = Path.Combine(Path.GetTempPath(), "rvzsharp-test-content-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "content"));
        Directory.CreateDirectory(Path.Combine(dir, "code"));
        var path = Path.Combine(dir, "content", "hif_000000.nfs");
        File.WriteAllBytes(path, nfs);
        File.WriteAllBytes(Path.Combine(dir, "code", "htk.bin"), key);
        try
        {
            using var file = File.OpenRead(path);
            using var blob = Blob.Open(file, filePath: path, leaveOpen: true);
            using var outStream = new MemoryStream();
            RvzWriter.Write(blob, outStream, RvzWriteOptions.Default);
            var rvz = outStream.ToArray();

            using var rvzStream = new MemoryStream(rvz);
            using var reader = RvzReader.Open(rvzStream, leaveOpen: true);
            var decoded = new byte[blob.Length];
            reader.ReadAt(0, decoded);
            Assert.Equal(nfsIso, decoded);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>Verifies that game cube ISO size with small chunk remainder round trips.</summary>
    [Fact]
    public void GameCubeIso_SizeWithSmallChunkRemainder_RoundTrips()
    {
        // The first raw area is read from sector-aligned offset 0 (growing the read size by
        // 0x80); the raw table's group count must cover that (Dolphin reads by n_groups).
        var iso = BuildGcIso().Take(0x400000 + 0x40).ToArray(); // % chunkSize ∈ (0, 0x80]
        var rvz = Convert(iso, CompressionType.Zstd, packing: true);
        Assert.Equal(iso, Decode(rvz));

        // Regression: the raw table's number_of_groups field must be written (not zero), so
        // Dolphin's reader (which loops i < number_of_groups) serves the raw areas.
        using var ms = new MemoryStream(rvz);
        using var reader = RvzReader.Open(ms, leaveOpen: true);
        Assert.NotEmpty(reader.RawDataEntries);
        Assert.All(reader.RawDataEntries, entry => Assert.True(entry.NumGroups > 0));
    }

    /// <summary>Verifies that group data is streamed instead of retained until the end.</summary>
    [Fact]
    public void GroupData_IsStreamedBeforeInputIsFullyRead()
    {
        // Regression for the 32-bit OOM reports: the writer used to retain every compressed
        // group until the whole disc had been read (a full Wii image needs ~1.5 GB). With
        // streaming, completed batches are already in the output when the last read happens.
        var iso = new byte[0x8000 * 8];
        new Random(7).NextBytes(iso);
        iso[0x1C] = 0xC2; // GC DVD magic (0xC2339F3D)
        iso[0x1D] = 0x33;
        iso[0x1E] = 0x9F;
        iso[0x1F] = 0x3D;

        using var ms = new MemoryStream();
        using var blob = new ObservingBlobReader(PlainBlob.Open(new MemoryStream(iso)), ms);
        RvzWriter.Write(blob, ms, new RvzWriteOptions
        {
            Compression = CompressionType.Zstd,
            ChunkSize = 0x8000,
            MaxThreads = 1
        });

        // Eight 32 KiB groups with one worker flush every two groups: six groups must be in
        // the output before the final read. The old buffering writer wrote only after it.
        Assert.True(blob.LengthAtLastRead > 0x1000,
            $"expected streamed group data before the last read, got {blob.LengthAtLastRead} bytes");
        Assert.Equal(iso, Decode(ms.ToArray()));
    }

    /// <summary>Verifies that an all-zero Wii partition round trips.</summary>
    [Theory]
    [MemberData(nameof(CompressionCases))]
    public void WiiIso_AllZeroPartitionData_RoundTrips(CompressionType compression, bool packing)
    {
        // All-zero decrypted data with matching hashes: the writer stores every chunk as a
        // zero group (stored size 0, no exception lists) and the reader must decode those
        // back to zeroes instead of rejecting the missing lists.
        var key = Enumerable.Range(0, 16).Select(i => (byte)(i * 3 + 1)).ToArray();
        var iso = TestWiiIsoBuilder.Build(key, 130, new byte[130 * 0x7C00]);
        var rvz = Convert(iso, compression, packing);
        Assert.Equal(iso, Decode(rvz));
    }

    /// <summary>Verifies that Wii ISO junk in partition data round trips.</summary>
    [Fact]
    public void WiiIso_JunkInPartitionData_RoundTrips()
    {
        // The partition payload contains real LFG junk, so the writer's packing stage runs
        // on partition data as well as raw data.
        var key = Enumerable.Range(0, 16).Select(i => (byte)(i * 3 + 1)).ToArray();
        var data = TestWiiIsoBuilder.RandomData(130);
        var seed = new byte[68];
        new Random(11).NextBytes(seed);
        var junk = ReferencePrng.Generate(seed, 0x7C00 * 3 + 0x123, 0x100000);
        junk.CopyTo(data, 0x7C00 * 3 + 0x123);
        var iso = TestWiiIsoBuilder.Build(key, 130, data);
        var rvz = Convert(iso, CompressionType.Zstd, packing: true);
        Assert.Equal(iso, Decode(rvz));
    }

    private static byte[] RoundTripViaRvz(byte[] legacyFile, int? bytes = null)
    {
        using var file = new MemoryStream(legacyFile);
        using var blob = Blob.Open(file, filePath: "test", leaveOpen: true);
        using var outStream = new MemoryStream();
        RvzWriter.Write(blob, outStream, RvzWriteOptions.Default);
        var rvz = outStream.ToArray();

        using var rvzStream = new MemoryStream(rvz);
        using var reader = RvzReader.Open(rvzStream, leaveOpen: true);
        var decoded = new byte[bytes ?? blob.Length];
        reader.ReadAt(0, decoded);
        return decoded;
    }

    private static byte[] Convert(byte[] iso, CompressionType compression, bool packing)
    {
        using var ms = new MemoryStream();
        RvzWriter.Write(PlainBlob.Open(new MemoryStream(iso)), ms, new RvzWriteOptions
        {
            Compression = compression,
            Packing = packing
        });
        return ms.ToArray();
    }

    private static byte[] Decode(byte[] rvz)
    {
        using var ms = new MemoryStream(rvz);
        using var reader = RvzReader.Open(ms, leaveOpen: true);
        var iso = new byte[reader.Length];
        reader.ReadAt(0, iso);
        return iso;
    }

    /// <summary>
    /// A GameCube-style ISO: random data with zero regions and LFG junk regions at aligned
    /// and unaligned offsets (junk is generated with the format's offset % 0x8000 skip).
    /// </summary>
    private static byte[] BuildGcIso()
    {
        var iso = new byte[0x200000 * 2 + 0x20000];
        new Random(42).NextBytes(iso);
        iso[0x1C] = 0xC2; // GC DVD magic (0xC2339F3D) so the writer treats it as a GC disc
        iso[0x1D] = 0x33;
        iso[0x1E] = 0x9F;
        iso[0x1F] = 0x3D;

        Array.Clear(iso, 0x100000, 0x40000); // zero region

        var seed = new byte[68];
        new Random(5).NextBytes(seed);
        var junk1 = ReferencePrng.Generate(seed, 0x200000, 0x80000); // aligned junk region
        junk1.CopyTo(iso, 0x200000);
        var junk2 = ReferencePrng.Generate(seed, 0x220000 + 0x1234, 0x30000); // unaligned
        junk2.CopyTo(iso, 0x220000 + 0x1234);
        return iso;
    }

    /// <summary>Wraps a blob reader and records the output length when a read reaches the end.</summary>
    private sealed class ObservingBlobReader(IBlobReader inner, Stream output) : IBlobReader
    {
        public long LengthAtLastRead { get; private set; } = -1;

        public BlobType Type => inner.Type;

        public long Length => inner.Length;

        public int BlockSize => inner.BlockSize;

        public int ReadAt(long position, Span<byte> buffer)
        {
            if (position + buffer.Length >= Length)
            {
                LengthAtLastRead = output.Length;
            }

            return inner.ReadAt(position, buffer);
        }

        public void Dispose()
        {
            inner.Dispose();
        }
    }

    private static void WriteBe32(byte[] data, int offset, uint value)
    {
        data[offset] = (byte)(value >> 24);
        data[offset + 1] = (byte)(value >> 16);
        data[offset + 2] = (byte)(value >> 8);
        data[offset + 3] = (byte)value;
    }
}
