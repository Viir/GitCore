using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GitCore;

using FilePath = IReadOnlyList<string>;

/// <summary>
/// Loads Git tree contents from remote URLs.
/// </summary>
public class LoadFromUrl
{
    /// <summary>
    /// Loads the contents of a Git tree from a GitHub or GitLab URL asynchronously.
    /// </summary>
    /// <param name="url">A tree URL like https://github.com/owner/repo/tree/commit-sha or https://github.com/owner/repo/tree/branch</param>
    /// <param name="httpClient">Optional HttpClient to use for HTTP requests. If null, uses a default static client.</param>
    /// <returns>A dictionary mapping file paths to their contents</returns>
    public static async Task<IReadOnlyDictionary<FilePath, ReadOnlyMemory<byte>>> LoadTreeContentsFromUrlAsync(
        string url,
        HttpClient? httpClient = null)
    {
        var source = GitSourceRequest.ParseBrowseUrl(url);

        if (source.Kind is not GitSourceKind.Tree)
        {
            throw new ArgumentException(
                "Expected a repository or tree URL. Use GitRemoteClient to read a blob.",
                nameof(url));
        }

        return await LoadTreeProjectionAsync(source, httpClient, null, null).ConfigureAwait(false);
    }

    /// <summary>
    /// Loads the contents of a Git tree from a GitHub or GitLab URL.
    /// </summary>
    /// <param name="url">A tree URL like https://github.com/owner/repo/tree/commit-sha or https://github.com/owner/repo/tree/branch</param>
    /// <returns>A dictionary mapping file paths to their contents</returns>
    public static IReadOnlyDictionary<FilePath, ReadOnlyMemory<byte>> LoadTreeContentsFromUrl(string url)
    {
        return LoadTreeContentsFromUrlAsync(url, null).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Loads the contents of a Git tree from a Git repository URL and commit SHA asynchronously.
    /// </summary>
    /// <param name="gitUrl">Git repository URL like https://github.com/owner/repo.git</param>
    /// <param name="commitSha">Commit SHA to load</param>
    /// <param name="httpClient">Optional HttpClient to use for HTTP requests. If null, uses a default static client.</param>
    /// <returns>A dictionary mapping file paths to their contents</returns>
    public static async Task<IReadOnlyDictionary<FilePath, ReadOnlyMemory<byte>>> LoadTreeContentsFromGitUrlAsync(
        string gitUrl,
        string commitSha,
        HttpClient? httpClient = null)
    {
        return await LoadSubdirectoryContentsFromGitUrlAsync(gitUrl, commitSha, [], httpClient).ConfigureAwait(false);
    }

    /// <summary>
    /// Loads the contents of a Git tree from a Git repository URL and commit SHA.
    /// </summary>
    /// <param name="gitUrl">Git repository URL like https://github.com/owner/repo.git</param>
    /// <param name="commitSha">Commit SHA to load</param>
    /// <returns>A dictionary mapping file paths to their contents</returns>
    public static IReadOnlyDictionary<FilePath, ReadOnlyMemory<byte>> LoadTreeContentsFromGitUrl(
        string gitUrl,
        string commitSha)
    {
        return LoadTreeContentsFromGitUrlAsync(gitUrl, commitSha, null).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Loads the contents of a subdirectory within a Git tree from a Git repository URL and commit SHA asynchronously.
    /// </summary>
    /// <param name="gitUrl">Git repository URL like https://github.com/owner/repo.git</param>
    /// <param name="commitSha">Commit SHA to load</param>
    /// <param name="subdirectoryPath">Path to the subdirectory (e.g., ["implement", "GitCore"])</param>
    /// <param name="httpClient">Optional HttpClient to use for HTTP requests. If null, uses a default client.</param>
    /// <param name="getBlobFromCache">Optional delegate to retrieve a blob from cache by SHA. Returns null if not in cache.</param>
    /// <param name="reportLoadedBlob">Optional delegate to be invoke when a blob was loaded, with its SHA and content.</param>
    /// <returns>A dictionary mapping file paths (relative to subdirectory) to their contents</returns>
    public static async Task<IReadOnlyDictionary<FilePath, ReadOnlyMemory<byte>>> LoadSubdirectoryContentsFromGitUrlAsync(
        string gitUrl,
        string commitSha,
        FilePath subdirectoryPath,
        HttpClient? httpClient = null,
        Func<string, ReadOnlyMemory<byte>?>? getBlobFromCache = null,
        Action<string, ReadOnlyMemory<byte>>? reportLoadedBlob = null)
    {
        var url = gitUrl.TrimEnd('/');

        if (!url.EndsWith(".git", StringComparison.Ordinal))
            url += ".git";

        var source =
            new GitSourceRequest(
                new Uri(url),
                new GitRevision.Commit(commitSha),
                subdirectoryPath.Select(part => (ReadOnlyMemory<byte>)GitSourceRequest.StrictUtf8.GetBytes(part))
                .ToArray(),
                GitSourceKind.Tree);

        return
            await LoadTreeProjectionAsync(source, httpClient, getBlobFromCache, reportLoadedBlob).ConfigureAwait(false);
    }

    /// <summary>
    /// Loads the contents of a subdirectory within a Git tree from a Git repository URL and commit SHA.
    /// </summary>
    /// <param name="gitUrl">Git repository URL like https://github.com/owner/repo.git</param>
    /// <param name="commitSha">Commit SHA to load</param>
    /// <param name="subdirectoryPath">Path to the subdirectory (e.g., ["implement", "GitCore"])</param>
    /// <param name="httpClient">Optional HttpClient to use for HTTP requests. If null, uses a default client.</param>
    /// <param name="getBlobFromCache">Optional delegate to retrieve a blob from cache by SHA. Returns null if not in cache.</param>
    /// <param name="reportLoadedBlob">Optional delegate to be invoke when a blob was loaded, with its SHA and content.</param>
    /// <returns>A dictionary mapping file paths (relative to subdirectory) to their contents</returns>
    public static IReadOnlyDictionary<FilePath, ReadOnlyMemory<byte>> LoadSubdirectoryContentsFromGitUrl(
        string gitUrl,
        string commitSha,
        FilePath subdirectoryPath,
        HttpClient? httpClient = null,
        Func<string, ReadOnlyMemory<byte>?>? getBlobFromCache = null,
        Action<string, ReadOnlyMemory<byte>>? reportLoadedBlob = null)
    {
        return
            LoadSubdirectoryContentsFromGitUrlAsync(
                gitUrl,
                commitSha,
                subdirectoryPath,
                httpClient,
                getBlobFromCache,
                reportLoadedBlob)
            .GetAwaiter().GetResult();
    }

    private static async Task<IReadOnlyDictionary<FilePath, ReadOnlyMemory<byte>>> LoadTreeProjectionAsync(
        GitSourceRequest source,
        HttpClient? httpClient,
        Func<string, ReadOnlyMemory<byte>?>? getBlobFromCache,
        Action<string, ReadOnlyMemory<byte>>? reportLoadedBlob)
    {
        var cache = getBlobFromCache is not null ? new CallbackBlobCache(getBlobFromCache) : null;

        var selection =
            new GitSnapshotSelection
            {
                IncludeEntry =
                item =>
                {
                    if (item.Entry.IsTree)
                        return true;

                    if (!item.Entry.Mode.StartsWith("100", StringComparison.Ordinal))
                        return false;

                    cache?.Selected.Add(item.Entry.ObjectId);
                    return true;
                }
            };

        var client = new GitRemoteClient(httpClient, new GitRemoteOptions { Cache = cache });
        var snapshot = await client.LoadSourceAsync(source, selection).ConfigureAwait(false);
        var root = await snapshot.ReadSelectedAsync().ConfigureAwait(false);

        var files =
            new Dictionary<FilePath, ReadOnlyMemory<byte>>(Common.EnumerableExtensions.EqualityComparer<FilePath>());

        var reported = new HashSet<string>(StringComparer.Ordinal);

        await foreach (var item in snapshot.EnumerateTreeAsync(root.ObjectId, selection).ConfigureAwait(false))
        {
            if (!item.Entry.IsTree)
            {
                var blob =
                    await snapshot.ReadBlobAsync(item.Entry.ObjectId, CancellationToken.None).ConfigureAwait(false);

                var path = item.Path.Select(part => Encoding.UTF8.GetString(part.AsSpan())).ToArray();
                files.Add(path, blob.Data);

                if (reportLoadedBlob is not null && snapshot.Objects.ContainsObject(blob.ObjectId) &&
                    reported.Add(blob.ObjectId))
                {
                    reportLoadedBlob(blob.ObjectId, blob.Data);
                }
            }
        }

        return files;
    }

    private sealed class CallbackBlobCache(Func<string, ReadOnlyMemory<byte>?> lookup) : IGitSnapshotCache
    {
        private readonly Dictionary<string, GitObject?> _lookups = new(StringComparer.Ordinal);

        public HashSet<string> Selected { get; } = new(StringComparer.Ordinal);

        public ValueTask<GitObjectReadResult<GitObject>> LookupAvailableObjectAsync(
            string objectId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (Selected.Contains(objectId) && !_lookups.ContainsKey(objectId))
            {
                _lookups.Add(
                    objectId,
                    lookup(objectId) is { } bytes
                    ?
                    new GitObject(PackFile.ObjectType.Blob, bytes.Length, bytes, objectId)
                    :
                    null);
            }

            var value = _lookups.GetValueOrDefault(objectId);

            return
                ValueTask.FromResult(
                    new GitObjectReadResult<GitObject>(
                        objectId,
                        value is not null ? GitObjectLookupStatus.Found : GitObjectLookupStatus.Missing,
                        value,
                        null));
        }

        public ValueTask StoreAsync(GitObject value, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;
    }

    /// <summary>
    /// Fetches a blobless clone (commits and trees only, no blobs) from a Git repository.
    /// This allows consumers to navigate the tree structure themselves without fetching file contents.
    /// </summary>
    /// <param name="gitUrl">Git repository URL like https://github.com/owner/repo.git</param>
    /// <param name="commitSha">Commit SHA to fetch</param>
    /// <param name="depth">Clone depth to control how many commits to fetch. Null means unlimited depth (full history).</param>
    /// <param name="httpClient">Optional HttpClient to use for HTTP requests. If null, uses a default static client.</param>
    /// <returns>A repository containing the fetched commits and trees</returns>
    public static async Task<Repository> FetchBloblessCloneAsync(
        string gitUrl,
        string commitSha,
        int? depth = null,
        HttpClient? httpClient = null)
    {
        // Fetch blobless pack file (commit and trees only)
        var bloblessPackFileData =
            await GitSmartHttp.FetchBloblessPackFileAsync(gitUrl, commitSha, depth, httpClient);

        // Parse the blobless pack file directly without generating index
        var objects = PackFile.ParseAllObjectsDirectly(bloblessPackFileData);
        var objectsBySha = PackFile.GetObjectsBySHA1(objects);

        return new Repository(objectsBySha.ToImmutableDictionary());
    }

    /// <summary>
    /// Fetches a blobless clone (commits and trees only, no blobs) from a Git repository.
    /// This allows consumers to navigate the tree structure themselves without fetching file contents.
    /// </summary>
    /// <param name="gitUrl">Git repository URL like https://github.com/owner/repo.git</param>
    /// <param name="commitSha">Commit SHA to fetch</param>
    /// <param name="depth">Clone depth to control how many commits to fetch. Null means unlimited depth (full history).</param>
    /// <param name="httpClient">Optional HttpClient to use for HTTP requests. If null, uses a default static client.</param>
    /// <returns>A repository containing the fetched commits and trees</returns>
    public static Repository FetchBloblessClone(
        string gitUrl,
        string commitSha,
        int? depth = null,
        HttpClient? httpClient = null)
    {
        return FetchBloblessCloneAsync(gitUrl, commitSha, depth, httpClient).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Navigates to a subtree within a tree structure given a path.
    /// </summary>
    /// <param name="treeSha">The SHA of the root tree to start navigation from</param>
    /// <param name="path">Path components to navigate (e.g., ["implement", "GitCore"])</param>
    /// <param name="repository">Repository containing the objects</param>
    /// <returns>The SHA of the subtree at the specified path</returns>
    /// <exception cref="InvalidOperationException">Thrown if the path cannot be navigated</exception>
    public static string NavigateToSubtree(
        string treeSha,
        FilePath path,
        Repository repository)
    {
        var currentTreeSha = treeSha;

        foreach (var pathComponent in path)
        {
            var treeObject =
                repository.GetObject(currentTreeSha)
                ??
                throw new InvalidOperationException($"Tree {currentTreeSha} not found");

            if (treeObject.Type is not PackFile.ObjectType.Tree)
            {
                throw new InvalidOperationException($"Object {currentTreeSha} is not a tree");
            }

            var tree =
                GitObjects.ParseTree(treeObject.Data);

            var entry =
                tree.Entries.FirstOrDefault(e => e.Name == pathComponent)
                ??
                throw new InvalidOperationException($"Path component '{pathComponent}' not found in tree");

            if (entry.Mode is not "40000")
            {
                throw new InvalidOperationException($"Path component '{pathComponent}' is not a directory");
            }

            currentTreeSha = entry.HashBase16;
        }

        return currentTreeSha;
    }

    /// <summary>
    /// Gets all entries (files and directories) from a tree.
    /// </summary>
    /// <param name="treeSha">The SHA of the tree to list</param>
    /// <param name="repository">Repository containing the objects</param>
    /// <returns>A list of tree entries</returns>
    /// <exception cref="InvalidOperationException">Thrown if the tree cannot be found or parsed</exception>
    public static IReadOnlyList<GitObjects.TreeEntry> GetTreeEntries(
        string treeSha,
        Repository repository)
    {
        var treeObject =
            repository.GetObject(treeSha)
            ??
            throw new InvalidOperationException($"Tree {treeSha} not found");

        if (treeObject.Type is not PackFile.ObjectType.Tree)
        {
            throw new InvalidOperationException($"Object {treeSha} is not a tree");
        }

        var tree = GitObjects.ParseTree(treeObject.Data);

        return tree.Entries;
    }
}
