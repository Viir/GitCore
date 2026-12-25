using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace GitCore;

public sealed partial class GitRemoteClient
{
    /// <summary>Resolves the source and acquires its commit. Use explicit fetch methods to expand the snapshot.</summary>
    public async Task<GitRemoteSnapshot> OpenSnapshotAsync(
        GitSourceRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var operation = CreateOperation(request.RepositoryUri);
        var source = await ResolveAsync(request, operation, cancellationToken).ConfigureAwait(false);
        var snapshot = await OpenSnapshotAsync(source, operation, cancellationToken).ConfigureAwait(false);
        operation.Report(GitRemotePhase.Completed);
        return snapshot;
    }

    /// <summary>Acquires the pinned commit without re-resolving its original ref.</summary>
    public async Task<GitRemoteSnapshot> OpenSnapshotAsync(
        GitResolvedSource source,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var operation = CreateOperation(source.Request.RepositoryUri);
        var snapshot = await OpenSnapshotAsync(source, operation, cancellationToken).ConfigureAwait(false);
        operation.Report(GitRemotePhase.Completed);
        return snapshot;
    }

    private async Task<GitRemoteSnapshot> OpenSnapshotAsync(
        GitResolvedSource source,
        RemoteOperation operation,
        CancellationToken cancellationToken)
    {
        var snapshot = new GitRemoteSnapshot(source, Repository.Empty, ImmutableHashSet<string>.Empty, _options);
        var commit = await snapshot.Reader.ReadCommitAsync(source.CommitId, cancellationToken).ConfigureAwait(false);

        if (_options.Cache is not null)
            operation.Report(commit.Value is null ? GitRemotePhase.CacheMiss : GitRemotePhase.CacheHit);

        if (commit.Value is null)
        {
            snapshot =
                await operation.AcquireCommitAsync(snapshot, history: false, forceUnfiltered: false, cancellationToken)
                .ConfigureAwait(false);

            commit = await snapshot.Reader.ReadCommitAsync(source.CommitId, cancellationToken).ConfigureAwait(false);

            if (commit.Value is null)
                throw operation.Unavailable(source.CommitId);
        }

        return snapshot;
    }

    /// <summary>Acquires the supplied object IDs, returning an expanded snapshot without changing the original.</summary>
    public async Task<GitRemoteSnapshot> FetchObjectsAsync(
        GitRemoteSnapshot snapshot,
        IEnumerable<string> objectIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(objectIds);
        var operation = CreateOperation(snapshot.Source.Request.RepositoryUri);

        var expanded =
            await operation.AcquireObjectsAsync(snapshot, objectIds, cancellationToken).ConfigureAwait(false);

        operation.Report(GitRemotePhase.Completed);
        return expanded;
    }

    /// <summary>Acquires history from the pinned commit. Blob filtering is preferred when supported.</summary>
    /// <remarks>In cache-only mode this verifies that all ancestor commits are available without downloading.</remarks>
    public async Task<GitRemoteSnapshot> FetchHistoryAsync(
        GitRemoteSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var operation = CreateOperation(snapshot.Source.Request.RepositoryUri);

        if (_options.CacheOnly)
        {
            var pending = new Stack<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            pending.Push(snapshot.Source.CommitId);

            while (pending.TryPop(out var id))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!seen.Add(id))
                    continue;

                operation.CheckLimit(_options.MaximumObjects, seen.Count, "ancestor commits");
                var commit = await snapshot.Reader.ReadCommitAsync(id, cancellationToken).ConfigureAwait(false);

                if (commit.Value is null)
                    throw operation.Unavailable(id);

                foreach (var parent in commit.Value.ParentHashes)
                    pending.Push(parent);
            }

            operation.Report(GitRemotePhase.Completed);
            return snapshot;
        }

        var expanded =
            await operation.AcquireCommitAsync(snapshot, history: true, forceUnfiltered: false, cancellationToken)
            .ConfigureAwait(false);

        operation.Report(GitRemotePhase.Completed);
        return expanded;
    }

    private sealed partial class RemoteOperation
    {
        private int _attempts;

        private long _decodedBytes;

        private long _objects;

        public GitRemoteException Unavailable(string id, GitRemoteException? cause = null) =>
            Error(
                GitRemoteErrorKind.ObjectUnavailable,
                _options.CacheOnly
                ?
                "The required Git object is unavailable offline."
                :
                "The required Git object could not be obtained.",
                cause,
                serverMessage: cause?.ServerMessage,
                objectId: id);

        public async Task<GitRemoteSnapshot> AcquireCommitAsync(
            GitRemoteSnapshot snapshot,
            bool history,
            bool forceUnfiltered,
            CancellationToken cancellationToken,
            IReadOnlyList<string>? requiredObjects = null,
            GitRemoteException? rejection = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = snapshot.Source;
            var pin = source.CommitId;

            if (_options.CacheOnly)
                throw Unavailable(requiredObjects?.FirstOrDefault() ?? pin);

            var advertisement = await GetAdvertisementAsync(cancellationToken).ConfigureAwait(false);
            var filter = _options.PreferFiltering && !forceUnfiltered && advertisement.Capabilities.Contains("filter");
            var shallow = !history && advertisement.Capabilities.Contains("shallow");

            var namedTip = source.SymbolicTarget ?? source.ReferenceName;
            var candidateTips = _options.AllowAdvertisedRefFallback ? CandidateTips(advertisement, namedTip) : [];

            foreach (var want in candidateTips.Prepend(pin).Distinct(StringComparer.Ordinal))
            {
                var wantIsPin = want == pin;
                var useFilter = filter;

                if (!wantIsPin || rejection is not null)
                    Report(GitRemotePhase.FallingBack);

                while (true)
                {
                    try
                    {
                        var result =
                            await FetchPackAsync(
                                snapshot,
                                [want],
                                useFilter,
                                shallow && wantIsPin,
                                advertisement,
                                cancellationToken,
                                rejection).ConfigureAwait(false);

                        snapshot = result.Snapshot;
                        var missing = requiredObjects?.FirstOrDefault(id => !snapshot.Objects.ContainsObject(id));

                        if (missing is null && snapshot.Objects.ContainsObject(pin) && (!history || result.ContainsPin))
                            return snapshot;

                        if (!useFilter || requiredObjects is null)
                            break;
                    }
                    catch (GitRemoteException exception) when (exception.Kind is GitRemoteErrorKind.RemoteRejected)
                    {
                        rejection = exception;

                        if (!useFilter || !advertisement.Refs.ContainsValue(want))
                            break;
                    }

                    Report(GitRemotePhase.FallingBack);
                    useFilter = false;
                }
            }

            var unavailable = requiredObjects?.FirstOrDefault(id => !snapshot.Objects.ContainsObject(id)) ?? pin;
            throw Unavailable(unavailable, rejection);
        }

        private static IEnumerable<string> CandidateTips(GitSmartHttp.Advertisement advertisement, string? preferred)
        {
            if (preferred is not null && advertisement.Refs.TryGetValue(preferred, out var tip))
                yield return tip;

            if (advertisement.Refs.TryGetValue("HEAD", out var head))
                yield return head;

            foreach (var reference in advertisement.Refs.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                if (reference.Key.StartsWith("refs/heads/", StringComparison.Ordinal))
                    yield return reference.Value;
            }
        }

        public async Task<GitRemoteSnapshot> AcquireObjectsAsync(
            GitRemoteSnapshot snapshot,
            IEnumerable<string> objectIds,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var missing = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var requested in objectIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var id = GitObjects.NormalizeObjectId(requested);

                if (!seen.Add(id))
                    continue;

                CheckLimit(_options.MaximumObjects, seen.Count, "requested object count");
                var obj = await snapshot.LookupAvailableObjectAsync(id, cancellationToken).ConfigureAwait(false);

                if (!snapshot.Objects.ContainsObject(id) && _options.Cache is not null)
                    Report(obj.Value is null ? GitRemotePhase.CacheMiss : GitRemotePhase.CacheHit);

                if (obj.Value is null)
                    missing.Add(id);
            }

            if (missing.Count == 0)
                return snapshot;

            if (_options.CacheOnly)
                throw Unavailable(missing[0]);

            var advertisement = await GetAdvertisementAsync(cancellationToken).ConfigureAwait(false);
            GitRemoteException? rejection = null;

            if (missing.Count <=
                (long)_options.MaximumWantsPerRequest * Math.Max(0, _options.MaximumFetchAttempts - _attempts - 1))
            {
                foreach (var wants in missing.Chunk(_options.MaximumWantsPerRequest))
                {
                    try
                    {
                        var result =
                            await FetchPackAsync(
                                snapshot,
                                wants,
                                filter: false,
                                shallow: false,
                                advertisement,
                                cancellationToken)
                            .ConfigureAwait(false);

                        snapshot = result.Snapshot;

                        if (wants.Any(id => !snapshot.Objects.ContainsObject(id)))
                            break;
                    }
                    catch (GitRemoteException exception) when (exception.Kind is GitRemoteErrorKind.RemoteRejected)
                    {
                        rejection = exception;
                        break;
                    }
                }
            }

            missing.RemoveAll(snapshot.Objects.ContainsObject);

            if (missing.Count == 0)
                return snapshot;

            Report(GitRemotePhase.FallingBack);

            return
                await AcquireCommitAsync(
                    snapshot,
                    history: false,
                    forceUnfiltered: true,
                    cancellationToken,
                    missing,
                    rejection)
                .ConfigureAwait(false);
        }

        private async Task<(GitRemoteSnapshot Snapshot, bool ContainsPin)> FetchPackAsync(
            GitRemoteSnapshot snapshot,
            IReadOnlyList<string> wants,
            bool filter,
            bool shallow,
            GitSmartHttp.Advertisement advertisement,
            CancellationToken cancellationToken,
            GitRemoteException? previousRejection = null)
        {
            if (_attempts >= _options.MaximumFetchAttempts)
            {
                throw new GitResourceLimitException(
                    "Git operation exceeded its limit for fetch attempts.",
                    new GitErrorContext(
                        nameof(GitRemoteClient),
                        RepositoryPath: _repositoryUri.AbsoluteUri,
                        ObjectId: snapshot.Source.CommitId,
                        ConfiguredLimit: _options.MaximumFetchAttempts,
                        ObservedValue: (long)_attempts + 1),
                    previousRejection);
            }

            _attempts++;

            using var request =
                new HttpRequestMessage(HttpMethod.Post, Endpoint("git-upload-pack"))
                {
                    Content = new ByteArrayContent(BuildRequest(wants, filter, shallow, advertisement.Capabilities))
                };

            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-git-upload-pack-request");

            var response =
                await ReadResponseAsync(request, GitRemotePhase.DownloadingPack, cancellationToken).ConfigureAwait(false);

            Report(GitRemotePhase.DecodingPack);
            var boundaries = snapshot.ShallowIds.ToBuilder();
            IReadOnlyList<PackFile.PackObject> objects;

            try
            {
                var pack =
                    GitSmartHttp.ExtractPackFileFromResponse(
                        response,
                        (id, isShallow) =>
                        {
                            if (isShallow)
                                boundaries.Add(id);

                            else
                                boundaries.Remove(id);
                        },
                        cancellationToken);

                if (!PackFile.VerifyPackFileChecksum(pack))
                    throw new InvalidDataException("Invalid Git pack checksum.");

                cancellationToken.ThrowIfCancellationRequested();

                objects =
                    PackFile.ParseAllObjectsDirectly(
                        pack,
                        ChargeDecodedBytes,
                        ChargeObjects,
                        _options.MaximumDeltaDepth,
                        cancellationToken);
            }
            catch (GitRemoteException exception) when (exception.Kind is GitRemoteErrorKind.RemoteRejected)
            {
                throw Error(exception.Kind, exception.Message, exception, serverMessage: exception.ServerMessage);
            }
            catch (Exception exception) when (exception is InvalidDataException or ArgumentException or
                OverflowException or IndexOutOfRangeException or ICSharpCode.SharpZipLib.SharpZipBaseException ||
                exception is InvalidOperationException and not GitRepositoryException)
            {
                throw Error(
                    GitRemoteErrorKind.InvalidResponse,
                    "The Git server returned malformed pack data.",
                    exception);
            }

            var repository = snapshot.Objects.Objects.ToBuilder();

            foreach (var obj in objects)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!repository.TryAdd(obj.SHA1base16, obj) || _options.Cache is not { } cache)
                    continue;

                try
                {
                    await cache.StoreAsync(new GitObject(obj.Type, obj.Size, obj.Data, obj.SHA1base16), cancellationToken)
                    .ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    throw Error(
                        GitRemoteErrorKind.CacheFailure,
                        "The Git snapshot cache could not store an object.",
                        exception,
                        objectId: obj.SHA1base16);
                }
            }

            if (!shallow)
            {
                foreach (var boundary in boundaries.ToArray())
                {
                    if (repository.TryGetValue(boundary, out var commit) && commit.Type is PackFile.ObjectType.Commit &&
                        GitObjects.ParseCommit(commit.Data).ParentHashes.All(repository.ContainsKey))
                    {
                        boundaries.Remove(boundary);
                    }
                }
            }

            return
                (new GitRemoteSnapshot(
                    snapshot.Source,
                    new Repository(repository.ToImmutable()),
                    boundaries.ToImmutable(),
                    _options),
                objects.Any(obj => obj.SHA1base16 == snapshot.Source.CommitId));
        }

        private static byte[] BuildRequest(
            IReadOnlyList<string> wants,
            bool filter,
            bool shallow,
            HashSet<string> advertised)
        {
            var capabilities = new List<string>();

            if (advertised.Contains("side-band-64k"))
                capabilities.Add("side-band-64k");

            else if (advertised.Contains("side-band"))
                capabilities.Add("side-band");

            if (advertised.Contains("ofs-delta"))
                capabilities.Add("ofs-delta");

            if (filter)
                capabilities.Add("filter");

            if (shallow)
                capabilities.Add("shallow");

            using var request = new MemoryStream();

            GitSmartHttp.WritePktLine(
                request,
                $"want {wants[0]}{(capabilities.Count > 0 ? " " + string.Join(' ', capabilities) : "")}\n");

            foreach (var want in wants.Skip(1))
                GitSmartHttp.WritePktLine(request, $"want {want}\n");

            if (shallow)
                GitSmartHttp.WritePktLine(request, "deepen 1\n");

            if (filter)
                GitSmartHttp.WritePktLine(request, "filter blob:none\n");

            GitSmartHttp.WritePktLine(request, null);
            GitSmartHttp.WritePktLine(request, "done\n");
            return request.ToArray();
        }

        private void ChargeDecodedBytes(long size)
        {
            CheckLimit(Math.Min(Array.MaxLength, _options.MaximumObjectBytes), size, "object size");

            if (size > _options.MaximumDecodedBytes - _decodedBytes)
            {
                throw new GitResourceLimitException(
                    "Git operation exceeded its limit for decoded bytes.",
                    new GitErrorContext(
                        nameof(GitRemoteClient),
                        RepositoryPath: _repositoryUri.AbsoluteUri,
                        ConfiguredLimit: _options.MaximumDecodedBytes,
                        ObservedValue: size > long.MaxValue - _decodedBytes ? long.MaxValue : _decodedBytes + size));
            }

            _decodedBytes += size;
        }

        private void ChargeObjects(long count)
        {
            CheckLimit(_options.MaximumObjects, _objects + count, "packed object count");
            _objects += count;
        }

        public void CheckLimit(long limit, long observed, string resource)
        {
            if (observed > limit)
            {
                throw new GitResourceLimitException(
                    $"Git operation exceeded its limit for {resource}.",
                    new GitErrorContext(
                        nameof(GitRemoteClient),
                        RepositoryPath: _repositoryUri.AbsoluteUri,
                        ConfiguredLimit: limit,
                        ObservedValue: observed));
            }
        }
    }
}
