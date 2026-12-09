using System.Security.Cryptography;
using RVZSharp.Blobs;
using RVZSharp.Interfaces;
using RVZSharp.Compression;
using RVZSharp.IO;
using RVZSharp.Models;
using RVZSharp.Packing;
using RVZSharp.Wii;

namespace RVZSharp;

/// <summary>
/// The shared WIA/RVZ writer core (Dolphin: ConvertToWIAOrRVZ): encodes any decoded disc image
/// (plain ISO or a legacy format via <see cref="IBlobReader"/>) into WIA or RVZ. Wii partition
/// data is stored decrypted with hash exceptions, raw data is stored as-is, and (RVZ only)
/// PRNG junk is packed with a recovered seed. Use <see cref="RvzWriter"/> or
/// <see cref="WiaWriter"/> instead of calling this directly.
/// </summary>
internal static class WiaRvzWriter
{
    private const ulong SectorSize = WiaDisc.SectorSize;
    private const ulong GroupTotalSize = WiaDisc.GroupSize;
    private const ulong DiscHeaderSize = WiaDisc.DiscHeaderSize; // 0x80

    private sealed class AreaEntry
    {
        public required ulong Offset { get; init; }
        public required ulong Size { get; init; }
        public bool IsPartition { get; init; }
        public required Partition Partition { get; init; }
        public int GroupIndex { get; set; }
        public ulong Groups { get; set; }
    }

    /// <summary>
    /// Decorates an <see cref="IBlobReader"/> with progress reporting and cancellation.
    /// All input reads in <see cref="Write"/> flow through <see cref="ReadAt"/>, so wrapping
    /// the input is enough to observe the whole conversion. The reported fraction is based on
    /// the highest image offset reached, so it is monotonic and hits exactly 1.0 only when the
    /// final image byte has been read (header and table re-reads do not advance it).
    /// </summary>
    private sealed class ProgressReader : IBlobReader
    {
        private readonly IBlobReader _inner;
        private readonly IProgress<double>? _progress;
        private readonly CancellationToken _cancellationToken;
        private long _maxOffsetReached;

        public ProgressReader(IBlobReader inner, IProgress<double>? progress,
            CancellationToken cancellationToken)
        {
            _inner = inner;
            _progress = progress;
            _cancellationToken = cancellationToken;
        }

        public BlobType Type => _inner.Type;
        public long Length => _inner.Length;
        public int BlockSize => _inner.BlockSize;

        public int ReadAt(long position, Span<byte> buffer)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var read = _inner.ReadAt(position, buffer);
            if (read > 0)
            {
                var end = position + read;
                if (end > _maxOffsetReached)
                {
                    _maxOffsetReached = end;
                    _progress?.Report(Math.Min(1.0, (double)_maxOffsetReached / Length));
                }
            }

            return read;
        }

        public void Dispose()
        {
            _inner.Dispose();
        }
    }

    /// <summary>
    /// Writes <paramref name="input"/> as a WIA or RVZ file to <paramref name="output"/>.
    /// </summary>
    /// <param name="input">A GameCube or Wii disc image (plain ISO or a legacy container).</param>
    /// <param name="output">Destination stream (not disposed by this method).</param>
    /// <param name="format">Which container to write.</param>
    /// <param name="options">Writer options; <see cref="RvzWriteOptions.Default"/> when null.</param>
    /// <param name="progress">
    /// Optional progress reporter; receives a fraction in [0, 1] of the input bytes processed.
    /// </param>
    /// <param name="cancellationToken">Cancellation is observed between group reads.</param>
    /// <exception cref="ArgumentException">Invalid chunk size or input too small.</exception>
    /// <exception cref="RvzFormatException">
    /// The input is not a GameCube or Wii disc image (no disc header magic at 0x18/0x1C).
    /// </exception>
    /// <exception cref="RvzUnsupportedException">
    /// The compression method is not available for the requested container (PURGE for RVZ,
    /// Zstandard for WIA).
    /// </exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    public static void Write(IBlobReader input, Stream output, WiaRvzFormat format,
        RvzWriteOptions? options = null, IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        options ??= RvzWriteOptions.Default;
        var isWia = format == WiaRvzFormat.Wia;
        // Dolphin's rule (DiscUtils.cpp:210-236): RVZ chunk sizes are at least 32 KiB; below
        // 2 MiB they must be a power of two, at 2 MiB either rule applies, and above 2 MiB they
        // must be a multiple of 2 MiB (e.g. 6 MiB is valid). WIA chunk sizes must be a multiple
        // of 2 MiB.
        var chunkSize = options.ChunkSize;
        var validChunkSize = isWia
            ? chunkSize >= (int)WiaDisc.GroupSize && chunkSize % (int)WiaDisc.GroupSize == 0
            : chunkSize >= 0x8000 &&
              (chunkSize < (int)WiaDisc.GroupSize
                  ? (chunkSize & (chunkSize - 1)) == 0
                  : chunkSize % (int)WiaDisc.GroupSize == 0);
        if (!validChunkSize)
        {
            throw new ArgumentException(
                isWia
                    ? "Chunk size must be a multiple of 2 MiB for WIA."
                    : "Chunk size must be at least 32 KiB: a power of two below 2 MiB, or a multiple of 2 MiB.",
                nameof(options));
        }

        if (options.MaxThreads < 0)
        {
            throw new ArgumentException(
                "MaxThreads must be zero (use the processor count) or a positive number.",
                nameof(options));
        }

        if (!output.CanSeek || output.Position != 0)
        {
            throw new ArgumentException(
                "The WIA/RVZ output stream must be seekable and positioned at 0: the file head "
                + "is written last and describes the whole file.",
                nameof(output));
        }

        if (isWia && options.Compression == CompressionType.Zstd)
        {
            throw new RvzUnsupportedException(
                "Zstandard compression is not supported for WIA files.");
        }

        if (!isWia && options.Compression == CompressionType.Purge)
        {
            // PURGE is a WIA-only method; the RVZ format does not support it.
            throw new RvzUnsupportedException("PURGE compression is not supported for RVZ files.");
        }

        // Capture the container reference BEFORE the ProgressReader wrap below: the wrap
        // would hide the RvzReader type and lose the container-key preference for callers
        // that pass progress or a cancellation token.
        var containerRz = input as RvzReader;

        // Optional scrubbing: zero the non-game Wii partitions (Dolphin: DiscScrubber). The
        // wrapper is a no-op for GameCube discs and Wii images without a game partition.
        if (options.Scrub)
        {
            input = ScrubbedBlob.Create(input) ?? input;
        }

        if (progress is not null || cancellationToken.CanBeCanceled)
        {
            input = new ProgressReader(input, progress, cancellationToken);
        }

        var (encoder, props) = CompressionEncoderFactory.Create(options.Compression, options.CompressionLevel);
        var isoSize = (ulong)input.Length;
        if (isoSize < DiscHeaderSize)
        {
            throw new ArgumentException(
                $"Input is too small to be a disc image ({isoSize} bytes).", nameof(input));
        }

        var discHeader = new byte[DiscHeaderSize];
        input.ReadAt(0, discHeader);

        // The input must actually be a GameCube/Wii disc: a plain ISO carries the disc magic
        // in its header (Wii at 0x18, GameCube at 0x1C), and every legacy container decodes
        // to such bytes. Wrapping anything else would produce a structurally valid RVZ that
        // no emulator can use, so it is rejected here (Dolphin refuses the same way:
        // CreateDisc fails for images without a recognized magic, Volume.cpp TryCreateDisc).
        var discType = WiiVolume.GetDiscType(input);
        if (discType == DiscType.Unknown)
        {
            throw new RvzFormatException(
                "The input is not a GameCube or Wii disc image (no disc header magic at 0x18/0x1C).");
        }

        var isWii = WiiVolume.IsWiiDisc(input) && WiiVolume.HasWiiHashes(input) &&
                    WiiVolume.HasWiiEncryption(input);

        // Build the data areas in disc order (Dolphin: SetUpDataEntriesForWriting).
        var areas = new List<AreaEntry>();
        if (isWii)
        {
            // The input container (RVZ/WIA) stores the authoritative partition keys in its own
            // partition table (wia_part_t.part_key). The ticket on the decoded disc may carry a
            // different key (e.g. re-signed tickets on some No-Intro dumps), so prefer the
            // container keys whenever the input is an RVZ/WIA file, and fall back to the disc
            // ticket key for plain ISO inputs (Dolphin: VolumeWii::GetPartitions ticket key).
            var containerKeys = new Dictionary<long, byte[]>();
            if (containerRz is not null)
            {
                // Register every non-empty segment start (segment 0, or segment 1 when
                // segment 0 is empty): the lookup below uses the partition's data start,
                // which is the first non-empty segment's start.
                foreach (var p in containerRz.Partitions)
                {
                    foreach (var segment in p.Data)
                    {
                        if (segment.NumSectors != 0)
                        {
                            containerKeys[(long)segment.FirstSector * WiaDisc.SectorSize] = p.Key;
                        }
                    }
                }
            }

            ulong lastRawOffset = 0;
            foreach (var partition in WiiVolume.GetPartitions(input))
            {
                // Prefer the container's partition-table key over the disc ticket key.
                var key = containerKeys.TryGetValue(
                    (long)(partition.Offset + partition.DataOffset), out var containerKey)
                    ? containerKey
                    : partition.Key;
                var effective = partition with { Key = key };

                // Partitions overlapping the data already encoded (e.g. update partitions)
                // are skipped, exactly like Dolphin (WIABlob.cpp:967-971). Skipping never
                // advances lastRawOffset, so the skipped region stays covered as raw data.
                if (partition.Offset < lastRawOffset)
                {
                    continue;
                }

                var dataStart = partition.Offset + partition.DataOffset;
                // Clamp to the disc end like Dolphin (WIABlob.cpp:1006-1010); the clamped
                // tail below the sector boundary is left to the raw path.
                var dataEnd = Math.Min(dataStart + partition.DataSize, isoSize);
                var size = dataEnd - dataStart;

                // Genuinely unusable partitions are encoded as raw data (Dolphin's
                // behaviour): continue leaves lastRawOffset unchanged, so the region is
                // covered by a later raw entry. An odd size is NOT a skip reason — Dolphin
                // encodes the whole 0x8000-sector units and leaves the partial sector to
                // be covered as raw data.
                if (size < SectorSize || dataStart % SectorSize != 0)
                {
                    continue;
                }

                AddRawGap(areas, ref lastRawOffset, partition.Offset);
                AddRawGap(areas, ref lastRawOffset, dataStart);

                var fstOffset = WiiVolume.GetFstOffset(input, partition) ?? 0;
                var fstSize = WiiVolume.GetFstSize(input, partition) ?? 0;
                // Hash-aware mapping (Dolphin: PartitionOffsetToRawOffset) so the split point
                // lands where Dolphin puts it on retail (hashed) discs.
                var fstEnd = WiiVolume.PartitionOffsetToRawOffset(
                    fstOffset + fstSize, partition, WiiVolume.HasWiiHashes(input));
                var splitPoint = Math.Min(dataStart + AlignUp(fstEnd - dataStart, GroupTotalSize), dataEnd);

                var size0 = AlignDown(splitPoint - dataStart, SectorSize);
                var size1 = AlignDown(dataEnd - splitPoint, SectorSize);
                switch (size0)
                {
                    case 0 when size1 == 0:
                        // Nothing to encode as partition data; the region stays raw.
                        continue;
                    case > 0:
                        areas.Add(new AreaEntry
                            { Offset = dataStart, Size = size0, IsPartition = true, Partition = effective });
                        break;
                }

                if (size1 > 0)
                {
                    areas.Add(new AreaEntry
                        { Offset = splitPoint, Size = size1, IsPartition = true, Partition = effective });
                }

                // The partition's unaligned tail (and any gap after segment 0) is covered
                // as raw data by the next gap: lastRawOffset is the rounded covered end,
                // not dataEnd (Dolphin derives last_partition_end_offset from the entry
                // sizes, WIABlob.cpp:1039-1042).
                lastRawOffset = Math.Max(lastRawOffset, splitPoint + size1);
            }

            AddRawArea(areas, lastRawOffset, isoSize - lastRawOffset);
        }
        else
        {
            // GameCube discs (and Wii discs without hashes/encryption): one raw area covering
            // everything after the disc header.
            areas.Add(new AreaEntry { Offset = DiscHeaderSize, Size = isoSize - DiscHeaderSize, Partition = default });
        }

        // Assign group indices in disc order (one group per chunk). Raw areas are read from
        // the sector-aligned offset, so their group count must cover the grown read size
        // (e.g. the first raw area starts 0x80 into the disc but is read from offset 0).
        var groupIndex = 0;
        foreach (var area in areas)
        {
            area.GroupIndex = groupIndex;
            var readSize = area.IsPartition
                ? area.Size
                : area.Size + (area.Offset - AlignDown(area.Offset, SectorSize));
            area.Groups = (readSize + (ulong)options.ChunkSize - 1) / (ulong)options.ChunkSize;
            groupIndex += (int)area.Groups;
        }

        // The partition and raw tables are fixed before any group is compressed. The group
        // table is not: its entries carry every group's stored size, so it can only be built
        // after all groups have been compressed. Reserve an upper bound for it after the raw
        // table (Dolphin: headers_size_upper_bound) and stream the group data straight to the
        // output; a full-size disc is never held in memory. This matters on 32-bit processes,
        // where retaining the whole compressed disc (~1.5 GB for a Wii image) exhausts the
        // user address space.
        var partitionTable = BuildPartitionTable(areas);
        var rawTable = BuildRawTable(areas);
        var rawTableStored = CompressTable(encoder, rawTable);
        // WIA group entries are 8 bytes (offset, size); RVZ entries are 12 (offset,
        // size|flag, packed size). The +0x100 covers codec expansion (Dolphin does the same).
        var groupEntrySize = isWia ? 8 : 12;
        var groupTableUpperBound = AlignUp(
            (ulong)groupIndex * (ulong)groupEntrySize + 0x100, 4);
        var partOffset = (ulong)(WiaFileHead.Size + WiaDisc.Size);
        var rawOffset = partOffset + (ulong)partitionTable.Length;
        var groupTableOffset = rawOffset + (ulong)rawTableStored.Length;
        var groupDataStart = AlignUp(groupTableOffset + groupTableUpperBound, 4);

        // Placeholder head and disc struct: both are patched once the final file size and
        // group-table layout are known. The zero fill also puts the stream at the fixed
        // group-data start.
        output.Write(new byte[WiaFileHead.Size + WiaDisc.Size]);
        output.Write(partitionTable);
        output.Write(rawTableStored);
        output.Write(new byte[checked((int)(groupDataStart - (ulong)output.Position))]);

        // Process the areas in disc order: read, decrypt/transform, then pack and compress in
        // parallel batches (the output is byte-identical regardless of the thread count, since
        // results are written in group order).
        var sink = new GroupSink(output, (long)groupDataStart, options, isWia, cancellationToken);
        foreach (var area in areas)
        {
            if (area.IsPartition)
            {
                ProcessPartitionArea(input, area, options, sink);
            }
            else
            {
                ProcessRawArea(input, area, options, sink);
            }
        }

        sink.Flush();
        var groupEntries = sink.GroupEntries;

        // The group table is compressed like the group data. It normally fits in the reserved
        // area; if a codec expands it beyond that bound (possible for PURGE), append it after
        // the group data and point the disc struct at it.
        var groupTableStored = CompressTable(encoder, BuildGroupTable(groupEntries, isWia));
        if ((ulong)groupTableStored.Length <= groupTableUpperBound)
        {
            output.Position = (long)groupTableOffset;
            output.Write(groupTableStored);
        }
        else
        {
            groupTableOffset = (ulong)output.Length;
            output.Position = (long)groupTableOffset;
            output.Write(groupTableStored);
        }

        var rawCount = (uint)areas.Count(a => !a.IsPartition);
        var partitionCount = (uint)areas.Where(a => a.IsPartition)
            .Select(a => a.Partition.Offset).Distinct().Count();
        var discStruct = BuildDiscStruct((uint)discType, options, props, discHeader,
            partitionCount, rawCount, partOffset, rawOffset,
            rawTableStored.Length, groupTableOffset, groupTableStored.Length, groupEntries.Count);
        SHA1.HashData(partitionTable).CopyTo(discStruct, 0xA0);

        // The file head's rvz_file_size is only known after writing everything. The caller
        // owns the output stream, so it is not disposed here.
        var head = BuildFileHead(format, isoSize, discStruct, output.Length);
        output.Position = 0;
        output.Write(head);
        output.Write(discStruct);
    }

    private static void AddRawGap(List<AreaEntry> areas, ref ulong lastRawOffset, ulong offset)
    {
        if (offset > lastRawOffset)
        {
            AddRawArea(areas, lastRawOffset, offset - lastRawOffset);
        }

        lastRawOffset = Math.Max(lastRawOffset, offset);
    }

    private static void AddRawArea(List<AreaEntry> areas, ulong offset, ulong size)
    {
        // Dolphin's AddRawDataEntry skips the first 0x80 bytes of the disc: they live in the
        // disc struct's disc_header (WIABlob.cpp:902-906), and the reader serves them from
        // there. Only the first Wii raw gap (which starts at 0) is affected; the reader's
        // alignment growth (TableParser) maps the entry back to the same bytes.
        const ulong skipSize = WiiVolume.DiscHeaderSize; // 0x80
        var skip = offset < skipSize ? Math.Min(skipSize - offset, size) : 0;
        offset += skip;
        size -= skip;

        if (size == 0)
        {
            return;
        }

        areas.Add(new AreaEntry { Offset = offset, Size = size, Partition = default });
    }

    private static void ProcessRawArea(IBlobReader input, AreaEntry area, RvzWriteOptions options,
        GroupSink sink)
    {
        var chunkSize = (ulong)options.ChunkSize;
        var buffer = new byte[chunkSize];

        // Read from the sector-aligned offset with a grown size, matching the reader's
        // alignment fixup (Dolphin: data_offset = AlignDown(offset, 0x8000)).
        var dataOffset = AlignDown(area.Offset, SectorSize);
        var position = dataOffset;
        var remaining = area.Size + (area.Offset - dataOffset);
        while (remaining > 0)
        {
            var take = (int)Math.Min(chunkSize, remaining);
            if (input.ReadAt((long)position, buffer.AsSpan(0, take)) != take)
            {
                throw new RvzFormatException($"Read failed at 0x{position:X}.");
            }

            sink.Add(buffer.AsSpan(0, take), (long)dataOffset, []);
            position += (ulong)take;
            remaining -= (ulong)take;
            dataOffset += (ulong)take;
        }
    }

    private static void ProcessPartitionArea(IBlobReader input, AreaEntry area,
        RvzWriteOptions options, GroupSink sink)
    {
        var blocksPerChunk = (int)((ulong)options.ChunkSize / SectorSize);
        var chunkPayload = blocksPerChunk * WiiHashCalculator.SectorDataSize;
        using var extractor = new WiiPartitionExtractor(input, area.Partition.Key);
        var totalBlocks = (int)(area.Size / SectorSize);
        var dataOffsetInPartition = 0L;

        // A partition chunk carries one exception list per 2 MiB region it covers (Dolphin:
        // exception_lists_per_chunk = max(1, chunk_size / 2 MiB)), even for a final partial
        // chunk. Valid chunk sizes either divide 2 MiB (small RVZ chunks) or are multiples of
        // it (WIA and large RVZ chunks), so every chunk lies inside one region or spans whole
        // regions — a region is always extracted and hashed as a unit.
        var exceptionListsPerChunk = Math.Max(1, (int)(options.ChunkSize / WiaDisc.GroupSize));
        if (blocksPerChunk <= 64)
        {
            // Chunks tile each 2 MiB region: extract a region once and emit its chunks.
            for (var regionStart = 0; regionStart < totalBlocks; regionStart += 64)
            {
                var regionBlocks = Math.Min(64, totalBlocks - regionStart);
                var (regionData, regionExceptions) = extractor.ExtractRegion(
                    (long)(area.Offset + (ulong)regionStart * SectorSize), regionBlocks);

                for (var chunk = 0; chunk * blocksPerChunk < regionBlocks; chunk++)
                {
                    var chunkBlocks = Math.Min(blocksPerChunk, regionBlocks - chunk * blocksPerChunk);
                    var chunkData = regionData.AsSpan(
                        chunk * chunkPayload, chunkBlocks * WiiHashCalculator.SectorDataSize);

                    // The region's exceptions whose block index falls into this chunk; convert
                    // them to chunk-relative offsets (block_index_in_chunk × 0x400 + position).
                    var chunkExceptions = regionExceptions
                        .Where(e => (e.Offset >> 10) >= chunk * blocksPerChunk &&
                                    (e.Offset >> 10) < chunk * blocksPerChunk + chunkBlocks)
                        .Select(e => new HashExceptionEntry(
                            (ushort)(e.Offset - chunk * blocksPerChunk * WiiHashCalculator.HashBlockSize),
                            e.Hash))
                        .ToList();

                    // An all-zero chunk with no exceptions becomes a zero group: the format's
                    // stored-size-0 special case carries no exception lists at all.
                    sink.Add(chunkData, dataOffsetInPartition,
                        chunkExceptions.Count == 0 && IsAllZero(chunkData)
                            ? []
                            : BuildExceptionListBytes([chunkExceptions]));
                    dataOffsetInPartition += chunkData.Length;
                }
            }
        }
        else
        {
            // Chunks span whole 2 MiB regions; each region contributes one exception list and
            // its stored offsets are already chunk-relative (the chunk starts at a region).
            for (var chunkStart = 0; chunkStart < totalBlocks; chunkStart += blocksPerChunk)
            {
                var chunkBlocks = Math.Min(blocksPerChunk, totalBlocks - chunkStart);
                var chunkData = new byte[chunkBlocks * WiiHashCalculator.SectorDataSize];
                var lists = new List<HashExceptionEntry>[exceptionListsPerChunk];
                for (var i = 0; i < lists.Length; i++)
                {
                    lists[i] = [];
                }

                for (var regionStart = chunkStart; regionStart < chunkStart + chunkBlocks; regionStart += 64)
                {
                    var regionBlocks = Math.Min(64, totalBlocks - regionStart);
                    var (regionData, regionExceptions) = extractor.ExtractRegion(
                        (long)(area.Offset + (ulong)regionStart * SectorSize), regionBlocks);
                    regionData.CopyTo(chunkData, (regionStart - chunkStart) * WiiHashCalculator.SectorDataSize);
                    lists[(regionStart - chunkStart) / 64].AddRange(regionExceptions);
                }

                sink.Add(chunkData, dataOffsetInPartition,
                    lists.All(l => l.Count == 0) && IsAllZero(chunkData)
                        ? []
                        : BuildExceptionListBytes(lists));
                dataOffsetInPartition += chunkData.Length;
            }
        }
    }

    /// <summary>Serializes exception lists: a big-endian u16 count per list, then 22-byte entries.</summary>
    private static byte[] BuildExceptionListBytes(IReadOnlyList<List<HashExceptionEntry>> lists)
    {
        var bytes = new List<byte>(lists.Count * 2);
        foreach (var list in lists)
        {
            bytes.Add((byte)(list.Count >> 8));
            bytes.Add((byte)list.Count);
            foreach (var exception in list)
            {
                bytes.Add((byte)(exception.Offset >> 8));
                bytes.Add((byte)exception.Offset);
                bytes.AddRange(exception.Hash);
            }
        }

        return bytes.ToArray();
    }

    /// <summary>One group's compression input: the payload and its serialized exception lists.</summary>
    private readonly record struct GroupJob(byte[] Payload, long DataOffset, byte[] ExceptionLists);

    /// <summary>One group's compression result, stored in submission order.</summary>
    private readonly record struct GroupResult(byte[] Stored, GroupEntry Entry);

    /// <summary>
    /// Collects group jobs and compresses them in bounded parallel batches, one encoder per
    /// worker (Dolphin: MultithreadedCompressor). Each batch is written to the output in group
    /// order as soon as it is compressed, so the writer never retains the whole disc; the
    /// output bytes do not depend on <see cref="RvzWriteOptions.MaxThreads"/>.
    /// </summary>
    private sealed class GroupSink
    {
        // Upper bound for the queued (uncompressed) payloads. Two groups per worker keeps
        // every worker busy; the byte cap additionally keeps 32 MiB WIA chunks from queueing
        // hundreds of megabytes on 32-bit processes.
        private const long MaxQueuedBytes = 128L * 1024 * 1024;

        private readonly Stream _output;
        private readonly RvzWriteOptions _options;
        private readonly bool _isWia;
        private readonly int _maxThreads;
        private readonly CancellationToken _cancellationToken;
        private readonly List<GroupJob> _batch = [];
        private readonly int _batchCapacity;
        private long _position;

        public GroupSink(Stream output, long groupDataStart, RvzWriteOptions options, bool isWia,
            CancellationToken cancellationToken)
        {
            _output = output;
            _position = groupDataStart;
            _options = options;
            _isWia = isWia;
            _cancellationToken = cancellationToken;
            _maxThreads = options.MaxThreads > 0 ? options.MaxThreads : Environment.ProcessorCount;
            _batchCapacity = Math.Max(1, Math.Min(
                _maxThreads * 2,
                (int)(MaxQueuedBytes / Math.Max(1, options.ChunkSize))));
        }

        public List<GroupEntry> GroupEntries { get; } = [];

        public void Add(ReadOnlySpan<byte> payload, long dataOffset,
            ReadOnlySpan<byte> exceptionLists)
        {
            _batch.Add(new GroupJob(payload.ToArray(), dataOffset, exceptionLists.ToArray()));
            if (_batch.Count >= _batchCapacity)
            {
                Flush();
            }
        }

        public void Flush()
        {
            if (_batch.Count == 0)
            {
                return;
            }

            _cancellationToken.ThrowIfCancellationRequested();
            var count = _batch.Count;
            var results = new GroupResult[count];
            if (_maxThreads <= 1)
            {
                var (encoder, _) = CompressionEncoderFactory.Create(
                    _options.Compression, _options.CompressionLevel);
                for (var i = 0; i < count; i++)
                {
                    results[i] = CompressGroup(_batch[i], _options, encoder, _isWia);
                }
            }
            else
            {
                ParallelExecution.For(0, count,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = _maxThreads,
                        CancellationToken = _cancellationToken
                    },
                    () => CompressionEncoderFactory.Create(
                        _options.Compression, _options.CompressionLevel).Encoder,
                    (i, _, encoder) =>
                    {
                        results[i] = CompressGroup(_batch[i], _options, encoder, _isWia);
                        return encoder;
                    },
                    _ => { });
            }

            _output.Position = _position;
            foreach (var result in results)
            {
                var entry = result.Entry;
                GroupEntries.Add(new GroupEntry((ulong)_position, entry.StoredSize,
                    entry.UsesDiscCompression, entry.RvzPackedSize));
                _output.Write(result.Stored);
                var padding = (4 - result.Stored.Length % 4) % 4;
                if (padding > 0)
                {
                    _output.Write(new byte[padding]);
                }

                _position += result.Stored.Length + padding;
            }

            _batch.Clear();
        }
    }

    private static GroupResult CompressGroup(GroupJob job, RvzWriteOptions options,
        ICompressionEncoder encoder, bool isWia)
    {
        var payload = job.Payload.AsSpan();
        var listBytes = job.ExceptionLists;

        // Pack the payload (junk detection, RVZ only) unless packing is disabled.
        var mainData = new List<byte>(payload.Length);
        uint packedSize = 0;
        if (!isWia && options.Packing)
        {
            RvzPackingEncoder.Pack(payload, job.DataOffset, payload.Length, 1,
                allowJunkReuse: true, options.Compression != CompressionType.None, mainData,
                ref packedSize);
        }
        else
        {
            mainData.AddRange(payload);
        }

        // A chunk whose data is all zeroes (and has no exceptions) becomes a zero group:
        // nothing is stored (a group size of 0 means "all zeroes" in the format).
        if (listBytes.Length == 0 && IsAllZero(payload))
        {
            return new GroupResult([], new GroupEntry(0, 0, false, 0));
        }

        var compressedExceptionLists = (int)options.Compression > (int)CompressionType.Purge;

        byte[] stored;
        bool compressed;
        if (options.Compression == CompressionType.None)
        {
            stored = Concat(Pad4(listBytes), mainData.ToArray());
            compressed = false;
        }
        else
        {
            var toCompress = compressedExceptionLists
                ? Concat(listBytes, mainData.ToArray())
                : mainData.ToArray();
            if (!compressedExceptionLists)
            {
                // The lists are stored uncompressed (NONE) or precede a PURGE stream; PURGE's
                // SHA-1 trailer covers the 4-byte-padded list bytes exactly as stored
                // (Dolphin: pad_exception_lists before AddPrecedingDataOnlyForPurgeHashing).
                encoder.AddPrecedingData(Pad4(listBytes));
            }

            var compressedBytes = encoder.Compress(toCompress);
            if (isWia)
            {
                // WIA groups are always stored with the disc's compression method (the 8-byte
                // group entry cannot flag a NONE group), so the codec output is used even when
                // it is not smaller than the raw data. For PURGE the lists stay in front of the
                // stream (only the payload is compressed); for the other methods the lists were
                // compressed together with the payload above.
                stored = compressedExceptionLists
                    ? compressedBytes
                    : Concat(Pad4(listBytes), compressedBytes);
                compressed = true;
            }
            else
            {
                var uncompressedSize = (ulong)mainData.Count + (compressedExceptionLists
                    ? AlignUp((ulong)listBytes.Length, 4)
                    : 0);
                compressed = (ulong)compressedBytes.Length < uncompressedSize;
                stored = compressed
                    ? compressedBytes
                    : Concat(Pad4(listBytes), mainData.ToArray());
            }
        }

        return new GroupResult(stored, isWia
            ? new GroupEntry(0, (uint)stored.Length, usesDiscCompression: true, rvzPackedSize: 0)
            : new GroupEntry(0, (uint)stored.Length, compressed, packedSize));
    }

    private static byte[] BuildPartitionTable(List<AreaEntry> areas)
    {
        using var output = new MemoryStream();
        var partitions = areas.Where(a => a.IsPartition).ToList();
        for (var i = 0; i < partitions.Count;)
        {
            var partition = partitions[i].Partition;
            var area0 = partitions[i];
            var area1 = i + 1 < partitions.Count && partitions[i + 1].Partition.Offset == partition.Offset
                ? partitions[i + 1]
                : null;

            // wia_part_t: part_key[16], then two wia_part_data_t (first_sector, n_sectors,
            // group_index, n_groups) — segment 0 and segment 1.
            output.Write(partition.Key);

            WriteBe32(output, (uint)(area0.Offset / SectorSize));
            WriteBe32(output, (uint)(area0.Size / SectorSize));
            WriteBe32(output, (uint)area0.GroupIndex);
            WriteBe32(output, (uint)area0.Groups);

            if (area1 != null)
            {
                WriteBe32(output, (uint)(area1.Offset / SectorSize));
                WriteBe32(output, (uint)(area1.Size / SectorSize));
                WriteBe32(output, (uint)area1.GroupIndex);
                WriteBe32(output, (uint)area1.Groups);
            }
            else
            {
                WriteBe32(output, 0);
                WriteBe32(output, 0);
                WriteBe32(output, 0);
                WriteBe32(output, 0);
            }

            i += area1 != null ? 2 : 1;
        }

        return output.ToArray();
    }

    private static byte[] BuildRawTable(List<AreaEntry> areas)
    {
        using var output = new MemoryStream();
        foreach (var area in areas)
        {
            if (area.IsPartition)
            {
                continue;
            }

            WriteBe64(output, area.Offset);
            WriteBe64(output, area.Size);
            WriteBe32(output, (uint)area.GroupIndex);
            // number_of_groups: Dolphin's reader loops i < number_of_groups (WIABlob.cpp:508)
            // and grows the area by offset % 0x8000, so the count must cover the groups this
            // writer actually emitted for the area (area.Groups, the sector-aligned read size).
            WriteBe32(output, (uint)area.Groups);
        }

        return output.ToArray();
    }

    private static byte[] BuildGroupTable(List<GroupEntry> entries, bool isWia)
    {
        using var output = new MemoryStream();
        foreach (var entry in entries)
        {
            WriteBe32(output, (uint)(entry.FileOffset >> 2));
            if (isWia)
            {
                // wia_group_t: data_size has no compression flag and there is no packed size.
                WriteBe32(output, entry.StoredSize);
            }
            else
            {
                WriteBe32(output, entry.StoredSize | (entry.UsesDiscCompression ? 0x80000000u : 0));
                WriteBe32(output, entry.RvzPackedSize);
            }
        }

        return output.ToArray();
    }

    private static byte[] CompressTable(ICompressionEncoder encoder, byte[] table)
    {
        if (encoder is NoneEncoder)
        {
            return table;
        }

        return encoder.Compress(table);
    }

    private static byte[] BuildDiscStruct(uint discType, RvzWriteOptions options, byte[] props,
        byte[] discHeader, uint partitionCount, uint rawCount, ulong partOffset, ulong rawOffset,
        int rawTableSize, ulong groupOffset, int groupTableSize, int groupCount)
    {
        var disc = new byte[WiaDisc.Size];
        WriteBe32(disc, 0x00, discType);
        WriteBe32(disc, 0x04, (uint)options.Compression);
        // The level is an s32 in the format (informative only); write the full value so
        // negative Zstd fast levels survive (Dolphin: swap32(compression_level)).
        WriteBe32(disc, 0x08, unchecked((uint)options.CompressionLevel));
        WriteBe32(disc, 0x0C, (uint)options.ChunkSize);
        discHeader.CopyTo(disc, 0x10);

        WriteBe32(disc, 0x90, partitionCount);
        WriteBe32(disc, 0x94, 0x30);
        WriteBe64(disc, 0x98, partOffset);
        // 0xA0: partition table hash (patched by the caller).
        WriteBe32(disc, 0xB4, rawCount);
        WriteBe64(disc, 0xB8, rawOffset);
        WriteBe32(disc, 0xC0, (uint)rawTableSize);
        WriteBe32(disc, 0xC4, (uint)groupCount);
        WriteBe64(disc, 0xC8, groupOffset);
        WriteBe32(disc, 0xD0, (uint)groupTableSize);
        disc[0xD4] = (byte)props.Length;
        props.CopyTo(disc, 0xD5);
        return disc;
    }

    private static byte[] BuildFileHead(WiaRvzFormat format, ulong isoSize, byte[] discStruct,
        long? fileSize = null)
    {
        var head = new byte[WiaFileHead.Size];
        (format == WiaRvzFormat.Wia ? WiaFileHead.WiaMagic : WiaFileHead.RvzMagic).CopyTo(head);
        WriteBe32(head, 0x04, WiaFileHead.ImplementedVersion);
        WriteBe32(head, 0x08, format == WiaRvzFormat.Wia
            ? WiaFileHead.WiaVersionWriteCompatible
            : WiaFileHead.RvzVersionWriteCompatible);
        WriteBe32(head, 0x0C, WiaDisc.Size);
        SHA1.HashData(discStruct).CopyTo(head, 0x10);
        WriteBe64(head, 0x24, isoSize);
        WriteBe64(head, 0x2C, (ulong)(fileSize ?? 0));
        SHA1.HashData(head.AsSpan(0, 0x34)).CopyTo(head, 0x34);
        return head;
    }

    private static bool IsAllZero(ReadOnlySpan<byte> data)
    {
        foreach (var value in data)
        {
            if (value != 0)
            {
                return false;
            }
        }

        return true;
    }

    private static byte[] Concat(byte[] a, byte[] b)
    {
        var result = new byte[a.Length + b.Length];
        a.CopyTo(result, 0);
        b.CopyTo(result, a.Length);
        return result;
    }

    private static byte[] Pad4(byte[] data)
    {
        var padding = (4 - data.Length % 4) % 4;
        return padding == 0 ? data : Concat(data, new byte[padding]);
    }

    private static ulong AlignUp(ulong value, ulong alignment)
    {
        return (value + alignment - 1) / alignment * alignment;
    }

    private static ulong AlignDown(ulong value, ulong alignment)
    {
        return value / alignment * alignment;
    }

    private static void WriteBe32(Stream stream, uint value)
    {
        stream.WriteByte((byte)(value >> 24));
        stream.WriteByte((byte)(value >> 16));
        stream.WriteByte((byte)(value >> 8));
        stream.WriteByte((byte)value);
    }

    private static void WriteBe64(Stream stream, ulong value)
    {
        WriteBe32(stream, (uint)(value >> 32));
        WriteBe32(stream, (uint)value);
    }

    private static void WriteBe32(byte[] data, int offset, uint value)
    {
        data[offset] = (byte)(value >> 24);
        data[offset + 1] = (byte)(value >> 16);
        data[offset + 2] = (byte)(value >> 8);
        data[offset + 3] = (byte)value;
    }

    private static void WriteBe64(byte[] data, int offset, ulong value)
    {
        WriteBe32(data, offset, (uint)(value >> 32));
        WriteBe32(data, offset + 4, (uint)value);
    }
}
