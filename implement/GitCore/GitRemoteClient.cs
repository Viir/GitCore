using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GitCore;

/// <summary>Classifies failures in remote Git operations.</summary>
public enum GitRemoteErrorKind
{
    /// <summary>The selected ref was not advertised.</summary>
    RefNotFound,
    /// <summary>No commit was advertised for HEAD.</summary>
    HeadHasNoCommit,
    /// <summary>More than one ref matches the browse URL.</summary>
    AmbiguousRevision,
    /// <summary>The server uses an unsupported protocol or object format.</summary>
    UnsupportedServer,
    /// <summary>The HTTP request failed.</summary>
    Transport,
    /// <summary>The response could not be decoded as the declared protocol.</summary>
    InvalidResponse
}

/// <summary>A remote Git failure with a stable category and, for HTTP failures, a status code.</summary>
public sealed class GitRemoteException(
    GitRemoteErrorKind kind,
    string message,
    GitErrorContext context,
    Exception? innerException = null,
    HttpStatusCode? statusCode = null) : GitRepositoryException(message, context, innerException)
{
    /// <summary>The category of the failure.</summary>
    public GitRemoteErrorKind Kind { get; } = kind;

    /// <summary>The HTTP status when the server returned an unsuccessful status code.</summary>
    public HttpStatusCode? StatusCode { get; } = statusCode;
}

/// <summary>A phase of an explicit remote Git operation.</summary>
public enum GitRemotePhase
{
    /// <summary>Reading the server's advertised refs and capabilities.</summary>
    DiscoveringRefs
}

/// <summary>Reports cumulative response-body bytes read during an operation. Totals need not be known in advance.</summary>
public sealed record GitRemoteProgress(GitRemotePhase Phase, long TransferredBytes);

/// <summary>Configures explicit remote operations.</summary>
public sealed class GitRemoteOptions
{
    /// <summary>Maximum total HTTP response-body bytes read per operation, including discovery and retries.</summary>
    public long MaximumTransferredBytes { get; init; } = 128L * 1024 * 1024;

    /// <summary>Optional synchronous progress callback. Events contain no repository URL or credentials.</summary>
    public Action<GitRemoteProgress>? Progress { get; init; }
}

/// <summary>Resolves and reads remote Git sources without checking them out.</summary>
public sealed partial class GitRemoteClient
{
    private static readonly HttpClient s_httpClient = new(new HttpClientHandler { AllowAutoRedirect = false });

    private readonly HttpClient _httpClient;

    private readonly GitRemoteOptions _options;

    /// <summary>
    /// Creates a client. The default does not follow redirects. An injected client is caller-owned
    /// and controls credentials, redirect policy and any host restrictions.
    /// </summary>
    public GitRemoteClient(HttpClient? httpClient = null, GitRemoteOptions? options = null)
    {
        _httpClient = httpClient ?? s_httpClient;
        _options = options ?? new GitRemoteOptions();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_options.MaximumTransferredBytes);
    }

    /// <summary>Resolves the request once. An explicit commit ID does not require network access.</summary>
    public Task<GitResolvedSource> ResolveAsync(
        GitSourceRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        return
            ResolveAsync(
                request,
                new RemoteOperation(_httpClient, _options, request.RepositoryUri),
                cancellationToken);
    }

    private static async Task<GitResolvedSource> ResolveAsync(
        GitSourceRequest request,
        RemoteOperation operation,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (request.Revision is GitRevision.Commit commit)
            return new GitResolvedSource(request, GitObjects.NormalizeObjectId(commit.ObjectId), request.Path);

        if (!request.BrowseRevisionAndPath.IsEmpty &&
            GitObjects.TryNormalizeObjectId(
                Encoding.ASCII.GetString(GitSourceRequest.DecodeSegment(request.BrowseRevisionAndPath[0])),
                out var pin))
        {
            var path = GitSourceRequest.DecodePath(request.BrowseRevisionAndPath[1..]);

            if (request.Kind is GitSourceKind.Blob && path.IsEmpty)
                throw new ArgumentException("A blob URL needs a path after the commit ID.");

            return new GitResolvedSource(request, pin, path);
        }

        var advertisement = await operation.GetAdvertisementAsync(cancellationToken).ConfigureAwait(false);

        var referenceName =
            request.Revision switch
            {
                GitRevision.Head => "HEAD",
                GitRevision.Reference reference => reference.Name,

                _ =>
                null
            };

        var resolvedPath = request.Path;

        if (referenceName is null)
        {
            var segments = request.BrowseRevisionAndPath;
            var name = new StringBuilder("refs/heads/");
            ArgumentException? invalidPath = null;

            for (var i = 0; i < segments.Length; i++)
            {
                if (!TryAppendRefSegment(name, segments[i], i > 0))
                    break;

                if (!advertisement.Refs.ContainsKey(name.ToString()) ||
                    (request.Kind is GitSourceKind.Blob && i + 1 == segments.Length))
                {
                    continue;
                }

                ImmutableArray<ImmutableArray<byte>> path;

                try
                {
                    path = GitSourceRequest.DecodePath(segments[(i + 1)..]);
                }
                catch (ArgumentException exception)
                {
                    invalidPath = exception;
                    continue;
                }

                if (referenceName is not null)
                {
                    throw operation.Error(
                        GitRemoteErrorKind.AmbiguousRevision,
                        "More than one branch matches the browse URL. Supply the ref and path explicitly.");
                }

                referenceName = name.ToString();
                resolvedPath = path;
            }

            if (referenceName is null && invalidPath is not null)
            {
                throw new ArgumentException(
                    "The browse URL does not specify a valid Git path.",
                    nameof(request),
                    invalidPath);
            }
        }

        if (referenceName is null || !advertisement.Refs.TryGetValue(referenceName, out var objectId))
        {
            throw referenceName is "HEAD"
            ?
            operation.Error(GitRemoteErrorKind.HeadHasNoCommit, "The server did not advertise a commit for HEAD.")
            :
            operation.Error(GitRemoteErrorKind.RefNotFound, "The requested Git ref was not advertised.");
        }

        return
            new GitResolvedSource(
                request,
                GitObjects.NormalizeObjectId(objectId),
                resolvedPath,
                referenceName,
                advertisement.SymbolicTargets.GetValueOrDefault(referenceName));
    }

    private static bool TryAppendRefSegment(StringBuilder name, string segment, bool appendSeparator)
    {
        try
        {
            var decoded = GitSourceRequest.StrictUtf8.GetString(GitSourceRequest.DecodeSegment(segment));

            if (appendSeparator)
                name.Append('/');

            name.Append(decoded);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private sealed class RemoteOperation(HttpClient client, GitRemoteOptions options, Uri repositoryUri)
    {
        private GitSmartHttp.Advertisement? _advertisement;

        private long _transferredBytes;

        public async Task<GitSmartHttp.Advertisement> GetAdvertisementAsync(CancellationToken cancellationToken)
        {
            if (_advertisement is not null)
                return _advertisement;

            using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint("info/refs?service=git-upload-pack"));

            var response =
                await ReadResponseAsync(request, GitRemotePhase.DiscoveringRefs, cancellationToken).ConfigureAwait(false);

            if (response.Span.StartsWith("000eversion 2"u8))
            {
                throw Error(
                    GitRemoteErrorKind.UnsupportedServer,
                    "The server returned an unsolicited Git protocol v2 advertisement.");
            }

            try
            {
                var advertisement = GitSmartHttp.ParseAdvertisement(response.Span);

                if (advertisement.Refs.Values.Any(id => id.Length != 40) ||
                    advertisement.Capabilities.Any(
                        c => c.StartsWith("object-format=", StringComparison.Ordinal) && c != "object-format=sha1"))
                {
                    throw Error(
                        GitRemoteErrorKind.UnsupportedServer,
                        "This Git object format is not supported by the remote reader.");
                }

                return _advertisement = advertisement;
            }
            catch (Exception exception) when (exception is InvalidDataException or DecoderFallbackException)
            {
                throw Error(GitRemoteErrorKind.InvalidResponse, "Invalid Git refs advertisement.", exception);
            }
        }

        public Uri Endpoint(string suffix) => new($"{repositoryUri.AbsoluteUri.TrimEnd('/')}/{suffix}");

        public GitRemoteException Error(
            GitRemoteErrorKind kind,
            string message,
            Exception? inner = null,
            HttpStatusCode? statusCode = null) =>
            new(
                kind,
                message,
                new GitErrorContext(nameof(GitRemoteClient), RepositoryPath: repositoryUri.AbsoluteUri),
                inner,
                statusCode);

        public async Task<ReadOnlyMemory<byte>> ReadResponseAsync(
            HttpRequestMessage request,
            GitRemotePhase phase,
            CancellationToken cancellationToken)
        {
            Report(phase);

            try
            {
                using var response =
                    await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    throw Error(
                        GitRemoteErrorKind.Transport,
                        $"Git HTTP request returned status {(int)response.StatusCode}.",
                        statusCode: response.StatusCode);
                }

                if (response.Content.Headers.ContentLength is { } contentLength)
                    CheckTransferLimit(contentLength);

                await using var stream =
                    await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

                using var output = new MemoryStream();
                var buffer = new byte[8192];

                while (true)
                {
                    var remaining = options.MaximumTransferredBytes - _transferredBytes;
                    var readSize = remaining < buffer.Length ? (int)remaining + 1 : buffer.Length;

                    var count =
                        await stream.ReadAsync(buffer.AsMemory(0, readSize), cancellationToken).ConfigureAwait(false);

                    if (count == 0)
                        break;

                    CheckTransferLimit(count);
                    _transferredBytes += count;

                    if (output.Length + count > Array.MaxLength)
                        throw TransferLimit(Array.MaxLength, output.Length + count);

                    output.Write(buffer, 0, count);
                    Report(phase);
                }

                return output.GetBuffer().AsMemory(0, (int)output.Length);
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException)
            {
                throw Error(GitRemoteErrorKind.Transport, "Unable to read the Git HTTP response.", exception);
            }
        }

        public void Report(GitRemotePhase phase) =>
            options.Progress?.Invoke(new GitRemoteProgress(phase, _transferredBytes));

        private void CheckTransferLimit(long count)
        {
            if (count > options.MaximumTransferredBytes - _transferredBytes)
            {
                throw TransferLimit(
                    options.MaximumTransferredBytes,
                    count > long.MaxValue - _transferredBytes ? long.MaxValue : count + _transferredBytes);
            }
        }

        private GitResourceLimitException TransferLimit(long limit, long observed) =>
            new(
                "Git HTTP transfer exceeds the configured byte limit.",
                new GitErrorContext(
                    nameof(GitRemoteClient),
                    RepositoryPath: repositoryUri.AbsoluteUri,
                    ConfiguredLimit: limit,
                    ObservedValue: observed));
    }
}
