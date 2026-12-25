using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace GitCore;

/// <summary>A selected Git object, retaining its type, ID and mode.</summary>
public abstract record GitSnapshotObject(string ObjectId, string Mode)
{
    /// <summary>A tree and its immediate entries, including any empty subtrees.</summary>
    public sealed record Tree(string ObjectId, string Mode, GitTree Value) : GitSnapshotObject(ObjectId, Mode);

    /// <summary>A regular, executable or symlink blob. Symlink bytes are the stored target, not a dereferenced file.</summary>
    public sealed record Blob(string ObjectId, string Mode, ReadOnlyMemory<byte> Bytes) : GitSnapshotObject(ObjectId, Mode);

    /// <summary>A link to a submodule commit; the target is not read or fetched.</summary>
    public sealed record GitLink(string ObjectId, string Mode) : GitSnapshotObject(ObjectId, Mode);
}

/// <summary>An entry and its raw path relative to the root of a traversal.</summary>
public sealed record GitSnapshotTreeEntry(ImmutableArray<ImmutableArray<byte>> Path, GitTreeEntry Entry);

/// <summary>Controls incremental tree selection. The predicate runs before opening each target.</summary>
public sealed class GitSnapshotSelection
{
    /// <summary>Returns false to exclude an entry, and its descendants if it is a tree.</summary>
    public Func<GitSnapshotTreeEntry, bool>? IncludeEntry { get; init; }
}

public sealed partial class GitRemoteSnapshot
{
    /// <summary>Reads the requested object from available data without fetching from a remote.</summary>
    public ValueTask<GitSnapshotObject> ReadSelectedAsync(CancellationToken cancellationToken = default) =>
        ReadPathAsync(Source.Path.Select(part => part.AsMemory()).ToArray(), Source.Request.Kind, cancellationToken);

    /// <summary>Reads a path in the pinned commit. An empty path returns the root tree.</summary>
    /// <remarks>A missing object is reported as an error, never as an empty file or tree.</remarks>
    public async ValueTask<GitSnapshotObject> ReadPathAsync(
        IReadOnlyList<ReadOnlyMemory<byte>> path,
        GitSourceKind kind = GitSourceKind.Any,
        CancellationToken cancellationToken = default)
    {
        var (id, mode) = await ResolvePathAsync(path, kind, cancellationToken).ConfigureAwait(false);

        if (mode is "40000" or "040000")
        {
            return
                new GitSnapshotObject.Tree(id, mode, await ReadTreeAsync(id, cancellationToken).ConfigureAwait(false));
        }

        if (mode is "160000")
            return new GitSnapshotObject.GitLink(id, mode);

        if (!IsBlobMode(mode))
            throw PathError(GitRemoteErrorKind.UnexpectedKind, "The selected Git entry has an unsupported mode.", id);

        var blob = await ReadBlobAsync(id, cancellationToken).ConfigureAwait(false);
        return new GitSnapshotObject.Blob(id, mode, blob.Data);
    }

    /// <summary>Enumerates metadata incrementally, before reading any blob payloads. Does not follow gitlinks.</summary>
    public IAsyncEnumerable<GitSnapshotTreeEntry> EnumerateTreeAsync(
        string treeId,
        GitSnapshotSelection? selection = null,
        CancellationToken cancellationToken = default) =>
        EnumerateTreeAsync(
            treeId,
            selection,
            ReadTreeAsync,
            _options.MaximumTreeDepth,
            _options.MaximumTreeEntries,
            cancellationToken);

    /// <summary>Copies an available blob to a caller-owned stream without making a second copy of the object data.</summary>
    public async ValueTask CopyBlobToAsync(
        string objectId,
        Stream destination,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var blob = await ReadBlobAsync(objectId, cancellationToken).ConfigureAwait(false);

        for (var remaining = blob.Data; !remaining.IsEmpty;)
        {
            var chunk = remaining[..Math.Min(remaining.Length, 64 * 1024)];
            await destination.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
            remaining = remaining[chunk.Length..];
        }
    }

    internal async ValueTask<(string ObjectId, string Mode)> ResolvePathAsync(
        IReadOnlyList<ReadOnlyMemory<byte>> path,
        GitSourceKind kind,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);

        if (!Enum.IsDefined(kind))
            throw new ArgumentOutOfRangeException(nameof(kind));

        var commit = await Reader.ReadCommitAsync(Source.CommitId, cancellationToken).ConfigureAwait(false);
        var value = commit.Value ?? throw commit.Error ?? Missing(Source.CommitId);

        if (path.Count == 0)
        {
            if (kind is GitSourceKind.Blob)
                throw WrongKind(value.TreeHash, kind);

            return (value.TreeHash, "40000");
        }

        var entry = await Reader.LookupTreeEntryAsync(value.TreeHash, path, cancellationToken).ConfigureAwait(false);

        if (entry.Status is GitTreePathStatus.Blocked)
            throw entry.Error ?? Missing(entry.BlockedTreeId!);

        if (entry.Status is GitTreePathStatus.NotFound)
        {
            if (entry.LastEntry is { IsTree: false } nonTree && entry.MatchedComponents < path.Count)
                throw WrongKind(nonTree.ObjectId, GitSourceKind.Tree);

            throw PathError(
                GitRemoteErrorKind.PathNotFound,
                "The selected path is not in the Git commit.",
                value.TreeHash);
        }

        var match = entry.LastEntry!;

        if (kind is GitSourceKind.Tree && !match.IsTree ||
            kind is GitSourceKind.Blob && !IsBlobMode(match.Mode))
        {
            throw WrongKind(match.ObjectId, kind);
        }

        return (match.ObjectId, match.Mode);
    }

    internal async ValueTask<GitTree> ReadTreeAsync(string id, CancellationToken cancellationToken)
    {
        var result = await Reader.ReadTreeAsync(id, cancellationToken).ConfigureAwait(false);
        return result.Value ?? throw result.Error ?? Missing(id);
    }

    internal async ValueTask<GitObject> ReadBlobAsync(string id, CancellationToken cancellationToken)
    {
        var result = await LookupAvailableObjectAsync(id, cancellationToken).ConfigureAwait(false);
        var value = result.Value ?? throw result.Error ?? Missing(id);
        return value.Type == PackFile.ObjectType.Blob ? value : throw WrongKind(id, GitSourceKind.Blob);
    }

    internal static bool IsBlobMode(string mode) =>
        mode is "120000" ||
        (mode.Length == 6 && mode.StartsWith("100", StringComparison.Ordinal) && mode.All(c => c is >= '0' and <= '7'));

    internal static async IAsyncEnumerable<GitSnapshotTreeEntry> EnumerateTreeAsync(
        string treeId,
        GitSnapshotSelection? selection,
        Func<string, CancellationToken, ValueTask<GitTree>> readTreeAsync,
        int maximumDepth,
        long maximumEntries,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var pending = new Stack<(ImmutableArray<ImmutableArray<byte>> Path, GitTree Tree, int Next)>();
        pending.Push(([], await readTreeAsync(treeId, cancellationToken).ConfigureAwait(false), 0));
        long count = 0;

        while (pending.TryPop(out var subtree))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (subtree.Next >= subtree.Tree.Entries.Length)
                continue;

            pending.Push((subtree.Path, subtree.Tree, subtree.Next + 1));

            var entry = subtree.Tree.Entries[subtree.Next];
            var path = subtree.Path.Add(entry.NameBytes);

            if (++count > maximumEntries)
                throw TreeLimit("tree entries", entry.ObjectId, maximumEntries, count);

            var item = new GitSnapshotTreeEntry(path, entry);

            if (selection?.IncludeEntry?.Invoke(item) is false)
                continue;

            yield return item;

            if (!entry.IsTree)
                continue;

            if (path.Length > maximumDepth)
                throw TreeLimit("tree depth", entry.ObjectId, maximumDepth, path.Length);

            var child = await readTreeAsync(entry.ObjectId, cancellationToken).ConfigureAwait(false);
            pending.Push((path, child, 0));
        }
    }

    private static GitResourceLimitException TreeLimit(string resource, string id, long limit, long observed) =>
        new(
            $"Git snapshot exceeded its limit for {resource}.",
            new GitErrorContext(
                nameof(EnumerateTreeAsync),
                ObjectId: id,
                ConfiguredLimit: limit,
                ObservedValue: observed));

    private GitObjectNotFoundException Missing(string id) =>
        new(id, new GitErrorContext(nameof(ReadPathAsync), ObjectId: id, CommitId: Source.CommitId));

    private GitRemoteException WrongKind(string id, GitSourceKind kind) =>
        PathError(
            GitRemoteErrorKind.UnexpectedKind,
            $"The selected Git object is not a {kind.ToString().ToLowerInvariant()}.",
            id);

    private GitRemoteException PathError(GitRemoteErrorKind kind, string message, string id) =>
        new(
            kind,
            message,
            new GitErrorContext(
                nameof(ReadPathAsync),
                RepositoryPath: Source.Request.RepositoryUri.AbsoluteUri,
                ObjectId: id,
                CommitId: Source.CommitId));
}
