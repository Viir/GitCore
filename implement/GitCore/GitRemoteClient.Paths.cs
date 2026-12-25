using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace GitCore;

public sealed partial class GitRemoteClient
{
    /// <summary>Resolves and acquires the selected source within a single transfer and decoding budget.</summary>
    public async Task<GitRemoteSnapshot> LoadSourceAsync(
        GitSourceRequest request,
        GitSnapshotSelection? selection = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var operation = CreateOperation(request.RepositoryUri);
        var source = await ResolveAsync(request, operation, cancellationToken).ConfigureAwait(false);
        var snapshot = await OpenSnapshotAsync(source, operation, cancellationToken).ConfigureAwait(false);

        return
            await FetchPathAsync(
                snapshot,
                source.Path.Select(part => part.AsMemory()).ToArray(),
                request.Kind,
                selection,
                operation,
                cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Acquires the pinned source's selected object and, for trees, its selected descendant objects.</summary>
    /// <remarks>Gitlinks remain entries and never cause a fetch. Inspect the returned snapshot to read the result.</remarks>
    public Task<GitRemoteSnapshot> FetchSelectionAsync(
        GitRemoteSnapshot snapshot,
        GitSnapshotSelection? selection = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        return
            FetchPathAsync(
                snapshot,
                snapshot.Source.Path.Select(part => part.AsMemory()).ToArray(),
                snapshot.Source.Request.Kind,
                selection,
                cancellationToken);
    }

    /// <summary>Acquires another path from the same commit, without resolving any refs.</summary>
    public Task<GitRemoteSnapshot> FetchPathAsync(
        GitRemoteSnapshot snapshot,
        IReadOnlyList<ReadOnlyMemory<byte>> path,
        GitSourceKind kind = GitSourceKind.Any,
        GitSnapshotSelection? selection = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(path);

        return
            FetchPathAsync(
                snapshot,
                path,
                kind,
                selection,
                CreateOperation(snapshot.Source.Request.RepositoryUri),
                cancellationToken);
    }

    private async Task<GitRemoteSnapshot> FetchPathAsync(
        GitRemoteSnapshot snapshot,
        IReadOnlyList<ReadOnlyMemory<byte>> path,
        GitSourceKind kind,
        GitSnapshotSelection? selection,
        RemoteOperation operation,
        CancellationToken cancellationToken)
    {
        var recoveries = new HashSet<string>(StringComparer.Ordinal);
        (string id, string mode) selected;

        while (true)
        {
            try
            {
                selected = await snapshot.ResolvePathAsync(path, kind, cancellationToken).ConfigureAwait(false);
                break;
            }
            catch (GitObjectNotFoundException exception) when (recoveries.Add(exception.ObjectId))
            {
                snapshot =
                    await operation.AcquireObjectsAsync(snapshot, [exception.ObjectId], cancellationToken).ConfigureAwait(
                        false);
            }
        }

        var blobs = new HashSet<string>(StringComparer.Ordinal);

        if (selected.mode is "40000" or "040000")
        {
            await foreach (var item in GitRemoteSnapshot.EnumerateTreeAsync(
                selected.id,
                selection,
                ReadTreeAsync,
                _options.MaximumTreeDepth,
                _options.MaximumTreeEntries,
                cancellationToken).ConfigureAwait(false))
            {
                if (!item.Entry.IsTree && !item.Entry.IsGitLink)
                    RequireBlob(item.Entry.ObjectId, item.Entry.Mode);
            }
        }
        else if (selected.mode != "160000")
        {
            RequireBlob(selected.id, selected.mode);
        }

        snapshot = await operation.AcquireObjectsAsync(snapshot, blobs, cancellationToken).ConfigureAwait(false);
        operation.Report(GitRemotePhase.Completed);
        return snapshot;

        void RequireBlob(string id, string mode)
        {
            if (!GitRemoteSnapshot.IsBlobMode(mode))
            {
                throw operation.Error(
                    GitRemoteErrorKind.UnexpectedKind,
                    "The selected Git entry has an unsupported mode.",
                    objectId: id);
            }

            if (blobs.Add(id))
                operation.CheckLimit(_options.MaximumObjects, blobs.Count, "selected blob count");
        }

        async ValueTask<GitTree> ReadTreeAsync(string id, CancellationToken token)
        {
            try
            {
                return await snapshot.ReadTreeAsync(id, token).ConfigureAwait(false);
            }
            catch (GitObjectNotFoundException exception)
            {
                snapshot =
                    await operation.AcquireObjectsAsync(snapshot, [exception.ObjectId], token).ConfigureAwait(false);

                return await snapshot.ReadTreeAsync(id, token).ConfigureAwait(false);
            }
        }
    }
}
