using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace GitCore;

/// <summary>Caller-owned storage for immutable Git objects. Reads must not fetch from a remote.</summary>
/// <remarks>
/// Implementations must support concurrent use if shared across operations, and publish each object atomically.
/// The application controls trust scope, eviction, and recovery. Storage errors must not be reported as misses.
/// </remarks>
public interface IGitSnapshotCache : IGitObjectSource
{
    /// <summary>Stores an object whose type and contents have been verified against its ID.</summary>
    ValueTask StoreAsync(GitObject value, CancellationToken cancellationToken = default);
}

/// <summary>A pinned source and objects available for inspection without implicitly fetching anything.</summary>
public sealed partial class GitRemoteSnapshot : IGitObjectSource
{
    private readonly GitRemoteOptions _options;

    internal GitRemoteSnapshot(
        GitResolvedSource source,
        Repository repository,
        ImmutableHashSet<string> shallowCommitIds,
        GitRemoteOptions options)
    {
        Source = source;
        Objects = repository;
        ShallowIds = shallowCommitIds;
        _options = options;
        Reader = new GitObjectReader(this, maximumTreeDepth: options.MaximumTreeDepth);
    }

    /// <summary>The pinned source. Further acquisitions do not resolve its ref again.</summary>
    public GitResolvedSource Source { get; }

    /// <summary>An offline reader over this snapshot and its optional cache.</summary>
    public GitObjectReader Reader { get; }

    /// <summary>Shallow boundaries reported during acquisition; a root commit instead has no parent IDs.</summary>
    public IReadOnlySet<string> ShallowCommitIds => ShallowIds;

    internal Repository Objects { get; }

    internal ImmutableHashSet<string> ShallowIds { get; }

    /// <inheritdoc/>
    public async ValueTask<GitObjectReadResult<GitObject>> LookupAvailableObjectAsync(
        string objectId,
        CancellationToken cancellationToken = default)
    {
        var result = await Objects.LookupAvailableObjectAsync(objectId, cancellationToken).ConfigureAwait(false);

        if (result.Status is GitObjectLookupStatus.Found || _options.Cache is not { } cache)
            return result;

        GitObjectReadResult<GitObject> cached;

        try
        {
            cached = await cache.LookupAvailableObjectAsync(result.ObjectId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw CacheFailure("The Git snapshot cache could not read an object.", result.ObjectId, exception);
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (cached.Status is not GitObjectLookupStatus.Found)
            return result;

        if (cached.Value is not { } value || value.ObjectId != result.ObjectId || value.Size != value.Data.Length ||
            value.Type is not (PackFile.ObjectType.Commit or PackFile.ObjectType.Tree or PackFile.ObjectType.Blob or PackFile.ObjectType.Tag))
        {
            throw CacheFailure("The Git snapshot cache returned invalid object metadata.", result.ObjectId);
        }

        if (value.Size > _options.MaximumObjectBytes)
        {
            throw new GitResourceLimitException(
                "The cached Git object exceeds the configured size limit.",
                new GitErrorContext(
                    nameof(LookupAvailableObjectAsync),
                    ObjectId: objectId,
                    ConfiguredLimit: _options.MaximumObjectBytes,
                    ObservedValue: value.Size));
        }

        if (GitObjects.ComputeObjectId(value.Type, value.Data.Span) != result.ObjectId)
        {
            throw CacheFailure(
                "The Git snapshot cache returned content that does not match the requested object ID.",
                result.ObjectId);
        }

        return cached;
    }

    private GitRemoteException CacheFailure(string message, string objectId, Exception? inner = null) =>
        new(
            GitRemoteErrorKind.CacheFailure,
            message,
            new GitErrorContext(
                nameof(LookupAvailableObjectAsync),
                RepositoryPath: Source.Request.RepositoryUri.AbsoluteUri,
                ObjectId: objectId),
            inner);
}
