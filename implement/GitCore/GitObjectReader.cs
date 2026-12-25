using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace GitCore;

/// <summary>Inspects Git objects using caller-supplied sources, without requiring repository state or a filesystem.</summary>
public sealed class GitObjectReader
{
    private readonly IGitObjectSource _source;

    private readonly int _maximumTreeDepth;

    private readonly Func<GitErrorContext, GitErrorContext>? _enrichError;

    /// <summary>Creates a reader. The caller retains ownership of its sources.</summary>
    /// <param name="source">The source of materialized objects.</param>
    /// <param name="infoSource">An optional separate metadata source; otherwise the object source is used if supported.</param>
    /// <param name="maximumTreeDepth">The maximum depth of ancestor trees read during a path lookup, with root depth zero.</param>
    public GitObjectReader(
        IGitObjectSource source,
        IGitObjectInfoSource? infoSource = null,
        int maximumTreeDepth = 1_024)
        : this(source, infoSource, maximumTreeDepth, null)
    {
    }

    internal GitObjectReader(
        IGitObjectSource source,
        IGitObjectInfoSource? infoSource,
        int maximumTreeDepth,
        Func<GitErrorContext, GitErrorContext>? enrichError)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumTreeDepth);
        _source = source;
        ObjectInfoSource = infoSource ?? source as IGitObjectInfoSource;
        _maximumTreeDepth = maximumTreeDepth;
        _enrichError = enrichError;
    }

    /// <summary>Gets the metadata source, or null if metadata-only lookup is unsupported.</summary>
    public IGitObjectInfoSource? ObjectInfoSource { get; }

    /// <summary>Reads metadata only. Throws <see cref="NotSupportedException"/> if no metadata source was supplied.</summary>
    public ValueTask<GitObjectReadResult<GitObjectInfo>> LookupObjectInfoAsync(
        string objectId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return
            (ObjectInfoSource ?? throw new NotSupportedException("No metadata-only Git object source is available."))
            .LookupObjectInfoAsync(GitObjects.NormalizeObjectId(objectId), cancellationToken);
    }

    /// <summary>Reads a commit without looking up its root tree or its ordered parent IDs.</summary>
    public ValueTask<GitObjectReadResult<GitObjects.CommitObject>> ReadCommitAsync(
        string commitId,
        CancellationToken cancellationToken = default)
    {
        return
            ReadParsedObjectAsync(
                GitObjects.NormalizeObjectId(commitId),
                PackFile.ObjectType.Commit,
                GitObjects.ParseCommit,
                nameof(ReadCommitAsync),
                cancellationToken);
    }

    /// <summary>Reads the exact stored commit message without decoding it or opening any referenced objects.</summary>
    public ValueTask<GitObjectReadResult<GitCommitMessage>> ReadCommitMessageAsync(
        string commitId,
        CancellationToken cancellationToken = default)
    {
        return
            ReadParsedObjectAsync(
                GitObjects.NormalizeObjectId(commitId),
                PackFile.ObjectType.Commit,
                data => new GitCommitMessage(GitObjects.GetCommitMessageBytes(data)),
                nameof(ReadCommitMessageAsync),
                cancellationToken);
    }

    /// <summary>Reads a tree's immediate entries without looking up their targets.</summary>
    public ValueTask<GitObjectReadResult<GitTree>> ReadTreeAsync(
        string treeId,
        CancellationToken cancellationToken = default)
    {
        return
            ReadParsedObjectAsync(
                GitObjects.NormalizeObjectId(treeId),
                PackFile.ObjectType.Tree,
                GitObjects.ParseTreeWithRawNames,
                nameof(ReadTreeAsync),
                cancellationToken);
    }

    /// <summary>
    /// Looks up a non-empty path using exact Git filename bytes. Reads only ancestor trees, never the final target.
    /// When a tree is unavailable, returns the longest matched prefix and the tree needed to continue.
    /// </summary>
    public async ValueTask<GitTreePathResult> LookupTreeEntryAsync(
        string treeId,
        IReadOnlyList<ReadOnlyMemory<byte>> path,
        CancellationToken cancellationToken = default)
    {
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

        var currentTreeId = GitObjects.NormalizeObjectId(treeId);
        GitTreeEntry? lastEntry = null;

        for (var index = 0; index < path.Count; index++)
        {
            if (index > _maximumTreeDepth)
            {
                throw new GitResourceLimitException(
                    $"Tree {currentTreeId} exceeds the configured traversal depth of {_maximumTreeDepth}.",
                    Context(
                        new GitErrorContext(
                            nameof(LookupTreeEntryAsync),
                            TreeId: currentTreeId,
                            ConfiguredLimit: _maximumTreeDepth,
                            ObservedValue: index)));
            }

            var result =
                await ReadParsedObjectAsync(
                    currentTreeId,
                    PackFile.ObjectType.Tree,
                    GitObjects.ParseTreeWithRawNames,
                    nameof(LookupTreeEntryAsync),
                    cancellationToken)
                .ConfigureAwait(false);

            if (result.Value is not { } tree)
                return new GitTreePathResult(GitTreePathStatus.Blocked, index, lastEntry, currentTreeId, result.Error);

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
                return new GitTreePathResult(GitTreePathStatus.NotFound, index, lastEntry);

            lastEntry = matchedEntry;

            if (index + 1 == path.Count)
                break;

            if (!lastEntry.IsTree)
                return new GitTreePathResult(GitTreePathStatus.NotFound, index + 1, lastEntry);

            currentTreeId = lastEntry.ObjectId;
        }

        return new GitTreePathResult(GitTreePathStatus.Found, path.Count, lastEntry);
    }

    private async ValueTask<GitObjectReadResult<T>> ReadParsedObjectAsync<T>(
        string objectId,
        PackFile.ObjectType expectedType,
        Func<ReadOnlyMemory<byte>, T> parse,
        string operation,
        CancellationToken cancellationToken)
        where T : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = await _source.LookupAvailableObjectAsync(objectId, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        if (result.Status is not GitObjectLookupStatus.Found)
            return new GitObjectReadResult<T>(objectId, result.Status, null, result.Error);

        var gitObject =
            result.Value
            ?? throw new InvalidOperationException(
                $"Object source reported {objectId} as found without supplying its content.");

        var context = new GitErrorContext(operation, ObjectId: objectId, ObjectType: gitObject.Type);

        if (gitObject.Type != expectedType)
        {
            throw new GitRepositoryException(
                $"Object {objectId} is {gitObject.Type}, not {expectedType}.",
                Context(context));
        }

        try
        {
            return new GitObjectReadResult<T>(objectId, GitObjectLookupStatus.Found, parse(gitObject.Data), null);
        }
        catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException or
                                          FormatException or ArgumentException or OverflowException)
        {
            throw new GitRepositoryException(
                $"{expectedType} {objectId} could not be parsed.",
                Context(context),
                exception);
        }
    }

    private GitErrorContext Context(GitErrorContext context) => _enrichError?.Invoke(context) ?? context;
}
