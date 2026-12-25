using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;

namespace GitCore;

/// <summary>Parses Git pack files and reconstructs deltified objects.</summary>
public static class PackFile
{
    /// <summary>Identifies a Git object type or an on-disk delta representation.</summary>
    public enum ObjectType
    {
        /// <summary>A commit object.</summary>
        Commit = 1,

        /// <summary>A tree object.</summary>
        Tree = 2,

        /// <summary>A blob object.</summary>
        Blob = 3,

        /// <summary>An annotated tag object.</summary>
        Tag = 4,

        /// <summary>A delta that identifies its base by pack offset.</summary>
        OfsDelta = 6,

        /// <summary>A delta that identifies its base by object ID.</summary>
        RefDelta = 7
    }

    /// <summary>Contains the version and entry count from a pack header.</summary>
    /// <param name="Version">The pack format version.</param>
    /// <param name="ObjectCount">The number of entries declared by the header.</param>
    public record PackFileHeader(
        uint Version,
        uint ObjectCount);

    /// <summary>Contains the resolved type, payload and identity of a packed object.</summary>
    /// <param name="Type">The resolved type, not a delta representation.</param>
    /// <param name="Size">The logical payload length in bytes.</param>
    /// <param name="Data">The decompressed and, if necessary, reconstructed payload.</param>
    /// <param name="SHA1base16">The hexadecimal SHA-1 object identifier.</param>
    public record PackObject(
        ObjectType Type,
        long Size,
        ReadOnlyMemory<byte> Data,
        string SHA1base16);

    /// <summary>Reads the header of a pack file.</summary>
    public static PackFileHeader ParsePackFileHeader(ReadOnlyMemory<byte> packFileData)
    {
        if (packFileData.Length < 12)
        {
            throw new ArgumentException("Pack file is too small to contain a valid header");
        }

        var span = packFileData.Span;

        // Verify PACK signature
        if (!span[..4].SequenceEqual("PACK"u8))
        {
            throw new ArgumentException("Invalid pack file signature");
        }

        // Read version (big-endian)
        var version = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(4, 4));

        // Read object count (big-endian)
        var objectCount = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(8, 4));

        return new PackFileHeader(version, objectCount);
    }

    /// <summary>Returns the stored trailing SHA-1 checksum without verifying it.</summary>
    public static ReadOnlyMemory<byte> GetPackFileChecksum(ReadOnlyMemory<byte> packFileData)
    {
        if (packFileData.Length < 20)
        {
            throw new ArgumentException("Pack file is too small to contain a checksum");
        }

        // Last 20 bytes are the SHA-1 checksum
        return packFileData[^20..];
    }

    /// <summary>Checks the stored trailing checksum against the SHA-1 of the preceding bytes.</summary>
    public static bool VerifyPackFileChecksum(ReadOnlyMemory<byte> packFileData)
    {
        if (packFileData.Length < 20)
        {
            return false;
        }

        // Get the stored checksum (last 20 bytes)
        var storedChecksum = packFileData[^20..];

        // Calculate checksum of everything except the last 20 bytes
        var dataToHash = packFileData[..^20];
        var calculatedChecksum = System.Security.Cryptography.SHA1.HashData(dataToHash.Span);

        // Compare checksums
        return storedChecksum.Span.SequenceEqual(calculatedChecksum);
    }

    /// <summary>
    /// Parses all objects directly from a pack file without requiring a pre-generated index.
    /// This is more efficient for in-memory operations where we don't need to generate an index file.
    /// </summary>
    /// <param name="packFileData">The bytes of the pack file including its trailing 20-byte checksum.</param>
    /// <returns>A read-only list of parsed pack objects.</returns>
    public static IReadOnlyList<PackObject> ParseAllObjectsDirectly(ReadOnlyMemory<byte> packFileData)
        => ParseAllObjectsDirectly(packFileData, null, null, int.MaxValue, CancellationToken.None);

    internal static IReadOnlyList<PackObject> ParseAllObjectsDirectly(
        ReadOnlyMemory<byte> packFileData,
        Action<long>? chargeDecodedBytes,
        Action<long>? checkObjectCount,
        int maximumDeltaDepth,
        CancellationToken cancellationToken)
    {
        var header = ParsePackFileHeader(packFileData);

        if (header.Version is not (2 or 3) || packFileData.Length < 32)
            throw new InvalidDataException("Unsupported or incomplete Git pack header.");

        checkObjectCount?.Invoke(header.ObjectCount);

        var source = packFileData[..^20].ToArray();

        if (header.ObjectCount > source.Length - 12)
            throw new InvalidDataException("Git pack object count exceeds the available data.");

        var objects = new PackObject[header.ObjectCount];
        var byOffset = new Dictionary<int, ResolvedPackEntry>();
        var byId = new Dictionary<string, ResolvedPackEntry>(StringComparer.Ordinal);
        var awaitingOffset = new Dictionary<int, List<PendingPackEntry>>();
        var awaitingId = new Dictionary<string, List<PendingPackEntry>>(StringComparer.Ordinal);
        var ready = new Queue<(PendingPackEntry Delta, ResolvedPackEntry Base)>();
        var offset = 12;

        for (var i = 0; i < objects.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var startOffset = offset;
            var currentByte = ReadByte();
            var objectType = (ObjectType)((currentByte >> 4) & 0x7);
            long size = currentByte & 0xF;

            for (var shift = 4; (currentByte & 0x80) != 0; shift += 7)
            {
                currentByte = ReadByte();

                if (shift > 56)
                    throw new InvalidDataException("Git pack object size is out of range.");

                size |= (long)(currentByte & 0x7F) << shift;
            }

            int? baseOffset = null;
            string? baseId = null;

            if (objectType is ObjectType.OfsDelta)
            {
                currentByte = ReadByte();
                long distance = currentByte & 0x7F;

                while ((currentByte & 0x80) != 0)
                {
                    if (distance > startOffset)
                        throw new InvalidDataException("Git pack delta base is out of range.");

                    currentByte = ReadByte();
                    distance = ((distance + 1) << 7) | (uint)(currentByte & 0x7F);
                }

                if (distance == 0 || distance > startOffset - 12)
                    throw new InvalidDataException("Git pack delta base is out of range.");

                baseOffset = startOffset - (int)distance;
            }
            else if (objectType is ObjectType.RefDelta)
            {
                if (source.Length - offset < 20)
                    throw new InvalidDataException("Truncated Git pack delta base ID.");

                baseId = Convert.ToHexStringLower(source.AsSpan(offset, 20));
                offset += 20;
            }
            else if (objectType is not (ObjectType.Commit or ObjectType.Tree or ObjectType.Blob or ObjectType.Tag))
            {
                throw new InvalidDataException("Unknown Git pack object type.");
            }

            chargeDecodedBytes?.Invoke(size);

            if (size > Array.MaxLength)
                throw new InvalidDataException("Git pack object cannot fit in memory.");

            var data = InflateEntry(source, ref offset, (int)size, cancellationToken);
            var entry = new PendingPackEntry(i, startOffset, data);

            if (baseOffset is { } position)
                AddDelta(entry, position, byOffset, awaitingOffset);

            else if (baseId is { } id)
                AddDelta(entry, id, byId, awaitingId);

            else
                Publish(entry, objectType, data, depth: 0);

            while (ready.TryDequeue(out var pair))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var depth = pair.Base.Depth + 1;

                if (depth > maximumDeltaDepth)
                {
                    throw new GitResourceLimitException(
                        "Git pack delta chain is too deep.",
                        new GitErrorContext(
                            nameof(ParseAllObjectsDirectly),
                            ConfiguredLimit: maximumDeltaDepth,
                            ObservedValue: depth));
                }

                var expanded =
                    ApplyDelta(pair.Base.Object.Data.Span, pair.Delta.Data, chargeDecodedBytes, cancellationToken);

                Publish(pair.Delta, pair.Base.Object.Type, expanded, depth);
            }
        }

        if (offset != source.Length || awaitingOffset.Count != 0 || awaitingId.Count != 0)
            throw new InvalidDataException("Git pack has trailing data or unresolved delta bases.");

        return objects;

        byte ReadByte() =>
            offset < source.Length ? source[offset++] : throw new InvalidDataException("Truncated Git pack entry.");

        void Publish(PendingPackEntry entry, ObjectType type, byte[] data, int depth)
        {
            var id = GitObjects.ComputeObjectId(type, data);
            var obj = new PackObject(type, data.Length, data, id);
            objects[entry.Index] = obj;
            var resolved = new ResolvedPackEntry(obj, depth);
            byOffset.Add(entry.Offset, resolved);
            byId.TryAdd(id, resolved);

            if (awaitingOffset.Remove(entry.Offset, out var offsetDeltas))
            {
                foreach (var delta in offsetDeltas)
                    ready.Enqueue((delta, resolved));
            }

            if (awaitingId.Remove(id, out var idDeltas))
            {
                foreach (var delta in idDeltas)
                    ready.Enqueue((delta, resolved));
            }
        }

        void AddDelta<TKey>(
            PendingPackEntry entry,
            TKey key,
            Dictionary<TKey, ResolvedPackEntry> known,
            Dictionary<TKey, List<PendingPackEntry>> awaiting) where TKey : notnull
        {
            if (known.TryGetValue(key, out var resolved))
                ready.Enqueue((entry, resolved));

            else if (awaiting.TryGetValue(key, out var deltas))
                deltas.Add(entry);

            else
                awaiting.Add(key, [entry]);
        }
    }

    private sealed record ResolvedPackEntry(PackObject Object, int Depth);

    private sealed record PendingPackEntry(int Index, int Offset, byte[] Data);

    private static byte[] InflateEntry(byte[] source, ref int offset, int size, CancellationToken cancellationToken)
    {
        var inflater = new ICSharpCode.SharpZipLib.Zip.Compression.Inflater();
        inflater.SetInput(source, offset, source.Length - offset);
        var data = new byte[size];
        var written = 0;

        while (written < size)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = inflater.Inflate(data, written, Math.Min(size - written, 64 * 1024));

            if (count == 0)
                throw new InvalidDataException("Git pack object is shorter than its declared size.");

            written += count;
        }

        if (!inflater.IsFinished && (inflater.Inflate(new byte[1]) != 0 || !inflater.IsFinished))
            throw new InvalidDataException("Git pack object has truncated or excess compressed data.");

        offset += checked((int)inflater.TotalIn);
        return data;
    }

    /// <summary>Reads and reconstructs all objects described by a pack index.</summary>
    public static IReadOnlyList<PackObject> ParseAllObjects(
        ReadOnlyMemory<byte> packFileData,
        IReadOnlyList<PackIndex.IndexEntry> indexEntries)
    {
        var header = ParsePackFileHeader(packFileData);
        var objects = new List<PackObject>();

        var dataWithoutChecksum = packFileData[..^20];

        /*
         * Since Inflater.SetInput only takes arrays, we convert the span to an array once.
         * An earlier version did convert to an array per object, but that is expensive for large pack files.
         * */
        var sourceArray = dataWithoutChecksum.Span.ToArray();

        // Build lookup maps for quick access
        var entriesByOffset = indexEntries.ToDictionary(e => e.Offset, e => e);
        var entriesBySHA1 = indexEntries.ToDictionary(e => e.SHA1base16, e => e);

        // Compute compressed region upper bounds from sorted index offsets,
        // so we can slice compressed data without calling FindCompressedLength.
        var sortedOffsets = indexEntries.Select(e => (int)e.Offset).OrderBy(o => o).ToArray();
        var compressedRegionEnd = new Dictionary<int, int>(sortedOffsets.Length);

        for (var i = 0; i < sortedOffsets.Length; i++)
        {
            compressedRegionEnd[sortedOffsets[i]] =
                (i + 1 < sortedOffsets.Length)
                ?
                sortedOffsets[i + 1]
                :
                sourceArray.Length;
        }

        // First pass: parse regular objects and store them for delta reconstruction
        var objectsByOffset = new Dictionary<long, (ObjectType Type, byte[] Data)>();
        var objectsBySHA1 = new Dictionary<string, (ObjectType Type, byte[] Data)>();

        // Helper to parse an object at a given offset
        (ObjectType Type, byte[] Data) ParseObjectAt(int objOffset)
        {
            if (objectsByOffset.TryGetValue(objOffset, out var cached))
            {
                return cached;
            }

            // sourceArray is captured from the outer scope — no per-call copy
            var pos = objOffset;
            var startPos = pos;

            // Read object type and size from variable-length encoding
            var currentByte = sourceArray[pos++];
            var objectType = (ObjectType)((currentByte >> 4) & 0x7);
            long size = currentByte & 0xF;
            var shift = 4;

            // Continue reading size if MSB is set
            while ((currentByte & 0x80) is not 0)
            {
                currentByte = sourceArray[pos++];
                size |= (long)(currentByte & 0x7F) << shift;
                shift += 7;
            }

            // Handle delta objects
            if (objectType is ObjectType.OfsDelta)
            {
                // Read negative offset
                var negativeOffset = 0L;
                currentByte = sourceArray[pos++];
                negativeOffset = currentByte & 0x7F;

                while ((currentByte & 0x80) is not 0)
                {
                    currentByte = sourceArray[pos++];
                    negativeOffset = ((negativeOffset + 1) << 7) | ((long)currentByte & 0x7F);
                }

                var baseOffset = startPos - negativeOffset;

                // Get base object
                var (baseType, baseData) = ParseObjectAt((int)baseOffset);

                // Decompress delta data using index-derived upper bound
                var maxCompressed = compressedRegionEnd[objOffset] - pos;
                var compressedData = sourceArray.AsSpan().Slice(pos, maxCompressed);
                var deltaData = DecompressZlib(compressedData, (int)size);

                // Apply delta
                var reconstructedData = ApplyDelta(baseData, deltaData);

                // Cache and return
                var result = (baseType, reconstructedData);
                objectsByOffset[objOffset] = result;
                return result;
            }
            else if (objectType is ObjectType.RefDelta)
            {
                // Read base SHA1
                var baseSHA1Bytes = sourceArray.AsSpan().Slice(pos, 20);
                var baseSHA1 = Convert.ToHexStringLower(baseSHA1Bytes);
                pos += 20;

                // Get base object
                if (!objectsBySHA1.TryGetValue(baseSHA1, out var baseObj))
                {
                    // Need to find the base object by SHA1
                    if (!entriesBySHA1.TryGetValue(baseSHA1, out var baseEntry))
                    {
                        throw new InvalidOperationException($"Base object {baseSHA1} not found for RefDelta");
                    }

                    baseObj = ParseObjectAt((int)baseEntry.Offset);
                }

                // Decompress delta data using index-derived upper bound
                var maxCompressed = compressedRegionEnd[objOffset] - pos;
                var compressedData = sourceArray.AsSpan().Slice(pos, maxCompressed);
                var deltaData = DecompressZlib(compressedData, (int)size);

                // Apply delta
                var reconstructedData = ApplyDelta(baseObj.Data, deltaData);

                // Cache and return
                var result = (baseObj.Type, reconstructedData);
                objectsByOffset[objOffset] = result;
                return result;
            }
            else
            {
                // Regular object — use index-derived upper bound instead of FindCompressedLength
                var maxCompressed = compressedRegionEnd[objOffset] - pos;
                var compressedData = sourceArray.AsSpan().Slice(pos, maxCompressed);
                var decompressedData = DecompressZlib(compressedData, (int)size);

                var result = (objectType, decompressedData);
                objectsByOffset[objOffset] = result;
                return result;
            }
        }

        // Parse all objects using the index
        for (var i = 0; i < indexEntries.Count; i++)
        {
            var entry = indexEntries[i];
            var offset = (int)entry.Offset;

            var (objectType, decompressedData) = ParseObjectAt(offset);

            // Store in SHA1 map for RefDelta lookups
            objectsBySHA1[entry.SHA1base16] = (objectType, decompressedData);

            // Create PackObject
            var packObject = new PackObject(objectType, decompressedData.Length, decompressedData, entry.SHA1base16);

            var sha1Hex = GitObjects.ComputeObjectId(objectType, decompressedData);

            if (sha1Hex != entry.SHA1base16)
            {
                throw new InvalidOperationException($"SHA1 mismatch: expected {entry.SHA1base16}, got {sha1Hex}");
            }

            objects.Add(packObject);
        }

        return objects;
    }

    /// <summary>
    /// Parses a single object at the given offset from a pack file, resolving delta chains as needed.
    /// This is used for on-demand (lazy) object loading where only specific objects are needed.
    /// </summary>
    /// <param name="sourceArray">The pack file data (without the trailing 20-byte checksum) as a byte array.</param>
    /// <param name="objOffset">The byte offset of the object within the pack file.</param>
    /// <param name="compressedRegionEnd">
    /// A dictionary mapping object start offsets to the end of their compressed region
    /// (i.e., the start offset of the next object, or end of data for the last object).
    /// </param>
    /// <param name="entriesBySHA1">Index entries keyed by SHA1 hex, for RefDelta resolution.</param>
    /// <param name="objectsByOffset">Cache of already-parsed objects keyed by offset.</param>
    /// <returns>The object type and decompressed data.</returns>
    internal static (ObjectType Type, byte[] Data) ParseObjectAtOffset(
        byte[] sourceArray,
        int objOffset,
        Dictionary<int, int> compressedRegionEnd,
        Dictionary<string, PackIndex.IndexEntry> entriesBySHA1,
        Dictionary<long, (ObjectType Type, byte[] Data)> objectsByOffset)
    {
        if (objectsByOffset.TryGetValue(objOffset, out var cached))
        {
            return cached;
        }

        var pos = objOffset;
        var startPos = pos;

        // Read object type and size from variable-length encoding
        var currentByte = sourceArray[pos++];
        var objectType = (ObjectType)((currentByte >> 4) & 0x7);
        long size = currentByte & 0xF;
        var shift = 4;

        while ((currentByte & 0x80) is not 0)
        {
            currentByte = sourceArray[pos++];
            size |= (long)(currentByte & 0x7F) << shift;
            shift += 7;
        }

        if (objectType is ObjectType.OfsDelta)
        {
            var negativeOffset = 0L;
            currentByte = sourceArray[pos++];
            negativeOffset = currentByte & 0x7F;

            while ((currentByte & 0x80) is not 0)
            {
                currentByte = sourceArray[pos++];
                negativeOffset = ((negativeOffset + 1) << 7) | ((long)currentByte & 0x7F);
            }

            var baseOffset = startPos - negativeOffset;

            var (baseType, baseData) =
                ParseObjectAtOffset(
                    sourceArray,
                    (int)baseOffset,
                    compressedRegionEnd,
                    entriesBySHA1,
                    objectsByOffset);

            var maxCompressed = compressedRegionEnd[objOffset] - pos;
            var compressedData = sourceArray.AsSpan().Slice(pos, maxCompressed);
            var deltaData = DecompressZlib(compressedData, (int)size);
            var reconstructedData = ApplyDelta(baseData, deltaData);

            var result = (baseType, reconstructedData);
            objectsByOffset[objOffset] = result;
            return result;
        }
        else if (objectType is ObjectType.RefDelta)
        {
            var baseSHA1Bytes = sourceArray.AsSpan().Slice(pos, 20);
            var baseSHA1 = Convert.ToHexStringLower(baseSHA1Bytes);
            pos += 20;

            (ObjectType Type, byte[] Data) baseObj;

            if (!entriesBySHA1.TryGetValue(baseSHA1, out var baseEntry))
            {
                throw new InvalidOperationException($"Base object {baseSHA1} not found for RefDelta");
            }

            baseObj =
                ParseObjectAtOffset(
                    sourceArray,
                    (int)baseEntry.Offset,
                    compressedRegionEnd,
                    entriesBySHA1,
                    objectsByOffset);

            var maxCompressed = compressedRegionEnd[objOffset] - pos;
            var compressedData = sourceArray.AsSpan().Slice(pos, maxCompressed);
            var deltaData = DecompressZlib(compressedData, (int)size);
            var reconstructedData = ApplyDelta(baseObj.Data, deltaData);

            var result = (baseObj.Type, reconstructedData);
            objectsByOffset[objOffset] = result;
            return result;
        }
        else
        {
            var maxCompressed = compressedRegionEnd[objOffset] - pos;
            var compressedData = sourceArray.AsSpan().Slice(pos, maxCompressed);
            var decompressedData = DecompressZlib(compressedData, (int)size);

            var result = (objectType, decompressedData);
            objectsByOffset[objOffset] = result;
            return result;
        }
    }

    internal static int FindCompressedLength(byte[] data, int startOffset, int expectedDecompressedSize)
    {
        // Use SharpZipLib's Inflater which tracks bytes consumed via TotalIn property

        var inflater =
            new ICSharpCode.SharpZipLib.Zip.Compression.Inflater(
                noHeader: false); // false = expect zlib header

        try
        {
            // Provide all available data to the inflater
            inflater.SetInput(data, index: startOffset, count: data.Length - startOffset);

            // Decompress to a buffer - use a slightly larger buffer to ensure the inflater
            // reads the entire compressed stream and sets IsFinished
            var outputBuffer = new byte[expectedDecompressedSize + 1];

            var decompressedBytes = inflater.Inflate(outputBuffer);

            if (decompressedBytes != expectedDecompressedSize)
            {
                throw new InvalidOperationException(
                    $"Decompression produced {decompressedBytes} bytes but expected " +
                    $"{expectedDecompressedSize} bytes at offset {startOffset}");
            }

            // TotalIn tells us exactly how many bytes were consumed from the input
            // This should now be accurate since the inflater has finished the stream
            return (int)inflater.TotalIn;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Could not decompress object at offset {startOffset}: {ex.Message}",
                ex);
        }
        finally
        {
            inflater.Reset();
        }
    }

    /// <summary>Inflates zlib data into a buffer of the supplied expected size.</summary>
    public static byte[] DecompressZlib(ReadOnlySpan<byte> compressedData, int expectedSize)
    {
        using var inputStream = new System.IO.MemoryStream(compressedData.ToArray());
        using var zlibStream = new ZLibStream(inputStream, CompressionMode.Decompress);

        var result = new byte[expectedSize];
        zlibStream.ReadExactly(result);

        return result;
    }

    /// <summary>Indexes resolved pack objects by hexadecimal SHA-1 identifier.</summary>
    public static IReadOnlyDictionary<string, PackObject> GetObjectsBySHA1(IReadOnlyList<PackObject> objects)
    {
        return objects.ToDictionary(obj => obj.SHA1base16, obj => obj);
    }

    /// <summary>
    /// Applies delta instructions to reconstruct an object from a base object.
    /// </summary>
    /// <param name="baseData">The base object data</param>
    /// <param name="deltaData">The delta instructions</param>
    /// <returns>The reconstructed object data</returns>
    public static byte[] ApplyDelta(ReadOnlySpan<byte> baseData, ReadOnlySpan<byte> deltaData)
        => ApplyDelta(baseData, deltaData, null, CancellationToken.None);

    private static byte[] ApplyDelta(
        ReadOnlySpan<byte> baseData,
        ReadOnlySpan<byte> deltaData,
        Action<long>? chargeDecodedBytes,
        CancellationToken cancellationToken)
    {
        var offset = 0;

        // Read base object size (variable-length encoding)
        var baseSize = ReadDeltaSize(deltaData, ref offset);

        if (baseSize != baseData.Length)
        {
            throw new InvalidOperationException($"Base size mismatch: expected {baseSize}, got {baseData.Length}");
        }

        // Read result object size (variable-length encoding)
        var resultSize = ReadDeltaSize(deltaData, ref offset);
        chargeDecodedBytes?.Invoke(resultSize);

        // Build the result
        var result = new byte[resultSize];
        var resultOffset = 0;

        while (offset < deltaData.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var cmd = deltaData[offset++];

            if ((cmd & 0x80) is not 0)
            {
                // Copy command
                var copyOffset = 0;
                var copySize = 0;

                // Read offset (up to 4 bytes)
                if ((cmd & 0x01) is not 0)
                    copyOffset = deltaData[offset++];

                if ((cmd & 0x02) is not 0)
                    copyOffset |= deltaData[offset++] << 8;

                if ((cmd & 0x04) is not 0)
                    copyOffset |= deltaData[offset++] << 16;

                if ((cmd & 0x08) is not 0)
                    copyOffset |= deltaData[offset++] << 24;

                // Read size (up to 3 bytes)
                if ((cmd & 0x10) is not 0)
                    copySize = deltaData[offset++];

                if ((cmd & 0x20) is not 0)
                    copySize |= deltaData[offset++] << 8;

                if ((cmd & 0x40) is not 0)
                    copySize |= deltaData[offset++] << 16;

                // Size 0 means 0x10000
                if (copySize is 0)
                    copySize = 0x10000;

                // Copy from base
                baseData.Slice(copyOffset, copySize).CopyTo(result.AsSpan(resultOffset, copySize));
                resultOffset += copySize;
            }
            else if (cmd is not 0)
            {
                // Insert command - cmd bytes follow
                var insertSize = cmd;
                deltaData.Slice(offset, insertSize).CopyTo(result.AsSpan(resultOffset, insertSize));
                offset += insertSize;
                resultOffset += insertSize;
            }
            else
            {
                throw new InvalidOperationException("Invalid delta instruction: zero byte");
            }
        }

        if (resultOffset != resultSize)
        {
            throw new InvalidOperationException(
                $"Delta reconstruction size mismatch: expected {resultSize}, got {resultOffset}");
        }

        return result;
    }

    private static int ReadDeltaSize(ReadOnlySpan<byte> data, ref int offset)
    {
        var size = 0;
        var shift = 0;
        byte b;

        do
        {
            if (offset >= data.Length || shift >= 32)
                throw new InvalidDataException("Invalid Git delta size.");

            b = data[offset++];

            if (shift == 28 && (b & 0x78) != 0)
                throw new InvalidDataException("Git delta size exceeds the supported range.");

            size |= (b & 0x7F) << shift;
            shift += 7;
        }
        while ((b & 0x80) is not 0);

        return size;
    }
}
