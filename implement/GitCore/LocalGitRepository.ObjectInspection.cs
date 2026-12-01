using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;

namespace GitCore;

public sealed partial class LocalGitRepository
{
    /// <summary>
    /// Reads an object's type and declared logical size without materializing or validating its payload.
    /// If a delta base is unavailable, the result still contains the size declared by the delta.
    /// Does not call the missing-object provider.
    /// </summary>
    public ValueTask<GitObjectReadResult<GitObjectInfo>> LookupObjectInfoAsync(
        string objectId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        var id = NormalizeObjectId(objectId);
        var (info, missingId) = ReadLocalObjectInfo(id, [], 0, cancellationToken);

        return
            ValueTask.FromResult(
                missingId is null && info is not null
                ?
                new GitObjectReadResult<GitObjectInfo>(id, GitObjectLookupStatus.Found, info, null)
                :
                UnavailableObject(id, missingId ?? id, nameof(LookupObjectInfoAsync), info));
    }

    /// <summary>
    /// Reads a commit without looking up its root tree or parents or calling the missing-object provider.
    /// Parent identifiers are returned in stored order, including for shallow commits.
    /// </summary>
    public ValueTask<GitObjectReadResult<GitObjects.CommitObject>> ReadCommitAsync(
        string commitId,
        CancellationToken cancellationToken = default)
    {
        return
            ValueTask.FromResult(
                ReadLocalParsedObject(
                    commitId,
                    PackFile.ObjectType.Commit,
                    GitObjects.ParseCommit,
                    nameof(ReadCommitAsync),
                    cancellationToken));
    }

    /// <summary>
    /// Reads a tree's immediate entries without looking up their targets or calling the missing-object provider.
    /// </summary>
    public ValueTask<GitObjectReadResult<GitTree>> ReadTreeAsync(
        string treeId,
        CancellationToken cancellationToken = default)
    {
        return
            ValueTask.FromResult(
                ReadLocalParsedObject(
                    treeId,
                    PackFile.ObjectType.Tree,
                    GitObjects.ParseTreeWithRawNames,
                    nameof(ReadTreeAsync),
                    cancellationToken));
    }

    /// <summary>
    /// Looks up a non-empty path relative to the given tree using exact Git filename bytes.
    /// Reads only the necessary ancestor trees, never the final target, and returns the
    /// longest matched prefix if an ancestor tree is unavailable. Does not call the missing-object provider.
    /// </summary>
    public ValueTask<GitTreePathResult> LookupTreeEntryAsync(
        string treeId,
        IReadOnlyList<ReadOnlyMemory<byte>> path,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(path);

        if (path.Count == 0)
            throw new ArgumentException("Supply at least one path component.", nameof(path));

        foreach (var component in path)
        {
            if (component.IsEmpty || component.Span.IndexOfAny((byte)0, (byte)'/') >= 0)
            {
                throw new ArgumentException(
                    "Path components must be non-empty and contain neither NUL nor '/'.",
                    nameof(path));
            }
        }

        var currentTreeId = NormalizeObjectId(treeId);
        GitTreeEntry? lastEntry = null;

        for (var index = 0; index < path.Count; index++)
        {
            if (index > _options.MaximumTreeDepth)
            {
                throw new GitResourceLimitException(
                    $"Tree {currentTreeId} exceeds the configured traversal depth of {_options.MaximumTreeDepth}.",
                    CreateErrorContext(
                        nameof(LookupTreeEntryAsync),
                        treeId: currentTreeId,
                        configuredLimit: _options.MaximumTreeDepth,
                        observedValue: index));
            }

            var result =
                ReadLocalParsedObject(
                    currentTreeId,
                    PackFile.ObjectType.Tree,
                    GitObjects.ParseTreeWithRawNames,
                    nameof(LookupTreeEntryAsync),
                    cancellationToken);

            if (result.Value is not { } tree)
            {
                return
                    ValueTask.FromResult(
                        new GitTreePathResult(
                            GitTreePathStatus.Blocked,
                            index,
                            lastEntry,
                            currentTreeId,
                            result.Error));
            }

            var name = path[index].Span;
            GitTreeEntry? matchedEntry = null;

            foreach (var entry in tree.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (entry.NameBytes.AsSpan().SequenceEqual(name))
                {
                    matchedEntry = entry;
                    break;
                }
            }

            if (matchedEntry is null)
                return ValueTask.FromResult(new GitTreePathResult(GitTreePathStatus.NotFound, index, lastEntry));

            lastEntry = matchedEntry;

            if (index + 1 == path.Count)
                break;

            if (!lastEntry.IsTree)
                return ValueTask.FromResult(new GitTreePathResult(GitTreePathStatus.NotFound, index + 1, lastEntry));

            currentTreeId = lastEntry.ObjectId;
        }

        return ValueTask.FromResult(new GitTreePathResult(GitTreePathStatus.Found, path.Count, lastEntry));
    }

    /// <summary>
    /// Reads the commit identifiers Git treats as shallow boundaries from the common Git directory.
    /// Returns an empty set when there is no shallow file; does not look up any commits.
    /// </summary>
    public IReadOnlySet<string> ReadShallowCommitIds()
    {
        ThrowIfDisposed();
        var path = Path.Combine(CommonGitDirectory, "shallow");
        var ids = new HashSet<string>(StringComparer.Ordinal);

        try
        {
            foreach (var line in File.ReadLines(path))
            {
                if (!TryNormalizeObjectId(line, out var id))
                {
                    throw new GitRepositoryException(
                        $"Invalid commit identifier in shallow file {path}.",
                        CreateErrorContext(nameof(ReadShallowCommitIds), storagePath: path));
                }

                ids.Add(id);
            }
        }
        catch (FileNotFoundException)
        {
            return FrozenSet<string>.Empty;
        }

        return ids.ToFrozenSet(StringComparer.Ordinal);
    }

    private GitObjectReadResult<T> ReadLocalParsedObject<T>(
        string objectId,
        PackFile.ObjectType expectedType,
        Func<ReadOnlyMemory<byte>, T> parse,
        string operation,
        CancellationToken cancellationToken)
        where T : class
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        var id = NormalizeObjectId(objectId);
        GitObject? gitObject;

        try
        {
            gitObject = ResolveLocalObject(id, new ResolutionContext(), 0, cancellationToken);
        }
        catch (MissingDeltaBaseException missingBase)
        {
            return UnavailableObject<T>(id, missingBase.ObjectId, operation);
        }

        if (gitObject is null)
            return UnavailableObject<T>(id, id, operation);

        if (gitObject.Type != expectedType)
        {
            throw new GitRepositoryException(
                $"Object {id} is {gitObject.Type}, not {expectedType}.",
                CreateErrorContext(operation, objectId: id, objectType: gitObject.Type));
        }

        try
        {
            return new GitObjectReadResult<T>(id, GitObjectLookupStatus.Found, parse(gitObject.Data), null);
        }
        catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException or
                                          FormatException or ArgumentException or OverflowException)
        {
            throw new GitRepositoryException(
                $"{expectedType} {id} could not be parsed.",
                CreateErrorContext(operation, objectId: id, objectType: expectedType),
                exception);
        }
    }

    private GitObjectReadResult<T> UnavailableObject<T>(
        string requestedId,
        string missingId,
        string operation,
        T? partialValue = null)
        where T : class
    {
        Report(new GitDiagnosticEvent(GitDiagnosticEventKind.MissingObject, RepositoryPath, operation, missingId));

        return
            new GitObjectReadResult<T>(
                requestedId,
                IsPartialClone ? GitObjectLookupStatus.MissingPromised : GitObjectLookupStatus.Missing,
                partialValue,
                new GitObjectNotFoundException(missingId, CreateErrorContext(operation, objectId: missingId)));
    }

    private (GitObjectInfo? Info, string? MissingId) ReadLocalObjectInfo(
        string id,
        HashSet<(PackInfo Pack, long Offset)> visited,
        int depth,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (TryGetCached(id, out var cached))
            return (new GitObjectInfo(cached.Type, cached.Size), null);

        if (!_locations.TryGetValue(id, out var location))
            return (null, id);

        if (location is PackedObjectLocation packed)
            return ReadPackedObjectInfo(packed.Pack, packed.Entry, visited, depth, cancellationToken);

        if (location is not LooseObjectLocation loose)
            throw new InvalidOperationException("Unsupported local object location.");

        try
        {
            using var input = OpenLooseObject(loose);

            if (input is null)
                return (null, id);

            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            var (type, size) = ReadLooseObjectHeader(zlib, cancellationToken);
            return (new GitObjectInfo(type, size), null);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            throw new InvalidPackObjectException(
                $"Loose object {id} at {loose.Path} could not be inspected.",
                CreateErrorContext(nameof(LookupObjectInfoAsync), objectId: id, storagePath: loose.Path),
                exception);
        }
    }

    private (GitObjectInfo Info, string? MissingId) ReadPackedObjectInfo(
        PackInfo pack,
        PackIndex.IndexEntry entry,
        HashSet<(PackInfo Pack, long Offset)> visited,
        int depth,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = (pack, entry.Offset);
        const string Operation = nameof(LookupObjectInfoAsync);

        if (!visited.Add(key))
        {
            throw new InvalidPackObjectException(
                $"Delta cycle detected at pack offset {entry.Offset} in {pack.Path}.",
                PackErrorContext(pack, entry, Operation));
        }

        try
        {
            using var region = OpenPackRegion(pack, entry, Operation);
            var (type, size) = ReadPackObjectHeader(region);

            if (type is not (PackFile.ObjectType.OfsDelta or PackFile.ObjectType.RefDelta))
                return (new GitObjectInfo(type, size), null);

            EnsureDeltaDepth(depth + 1, pack, entry);
            var ofsBase = type is PackFile.ObjectType.OfsDelta ? ReadOfsDeltaBase(region, pack, entry.Offset) : null;
            var refBase = ofsBase is null ? ReadRefDeltaBase(region, cancellationToken) : null;
            long declaredBaseSize;
            long resultSize;

            // These two varints precede the delta instructions and don't require the base object.
            using (var zlib = new ZLibStream(region, CompressionMode.Decompress, leaveOpen: true))
            {
                declaredBaseSize = ReadDeltaHeaderSize(zlib, ref size);
                resultSize = ReadDeltaHeaderSize(zlib, ref size);
            }

            var (baseInfo, missingId) =
                ofsBase is not null
                ?
                ReadPackedObjectInfo(pack, ofsBase, visited, depth + 1, cancellationToken)
                :
                ReadLocalObjectInfo(refBase!, visited, depth + 1, cancellationToken);

            if (baseInfo is not null && baseInfo.Size != declaredBaseSize)
            {
                throw new InvalidDataException(
                    $"Delta declares a {declaredBaseSize}-byte base, found {baseInfo.Size} bytes.");
            }

            return (new GitObjectInfo(baseInfo?.Type, resultSize), missingId);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or OverflowException)
        {
            throw new InvalidPackObjectException(
                $"Packed object {entry.SHA1base16} at offset {entry.Offset} in {pack.Path} could not be inspected.",
                PackErrorContext(pack, entry, Operation),
                exception);
        }
        finally
        {
            visited.Remove(key);
        }
    }

    private static long ReadDeltaHeaderSize(Stream stream, ref long remaining)
    {
        long size = 0;

        for (var shift = 0; shift < 63 && remaining > 0; shift += 7)
        {
            var current = ReadRequiredByte(stream);
            remaining--;
            size |= (long)(current & 0x7F) << shift;

            if ((current & 0x80) is 0)
                return size;
        }

        throw new InvalidDataException("Delta size encoding is truncated or overflows Int64.");
    }
}
