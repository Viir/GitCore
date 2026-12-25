using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;

namespace GitCore;

/// <summary>Specifies the requested kind of a path in a Git commit.</summary>
public enum GitSourceKind
{
    /// <summary>Use the kind recorded in the tree.</summary>
    Any,
    /// <summary>Require a tree.</summary>
    Tree,
    /// <summary>Require a blob.</summary>
    Blob
}

/// <summary>Identifies a revision before resolving it to a commit.</summary>
public abstract record GitRevision
{
    private GitRevision() { }

    /// <summary>Use the advertised HEAD, possibly without a symbolic target.</summary>
    public sealed record Head : GitRevision;

    /// <summary>Resolve an exact, fully qualified branch ref, such as refs/heads/release/v1.</summary>
    public sealed record Reference(string Name) : GitRevision;

    /// <summary>Use a full commit object ID without resolving a ref.</summary>
    public sealed record Commit(string ObjectId) : GitRevision;
}

/// <summary>A repository, revision and path, before any network access.</summary>
public sealed class GitSourceRequest
{
    internal static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>Creates an explicit request; the repository URI is the Smart HTTP base, not a browse URL.</summary>
    public GitSourceRequest(
        Uri repositoryUri,
        GitRevision revision,
        IReadOnlyList<ReadOnlyMemory<byte>>? path = null,
        GitSourceKind kind = GitSourceKind.Any)
    {
        RepositoryUri = NormalizeRepositoryUri(repositoryUri);
        ArgumentNullException.ThrowIfNull(revision);

        if (revision is GitRevision.Reference reference &&
            (reference.Name is not { } name ||
            !name.StartsWith("refs/heads/", StringComparison.Ordinal) ||
            name.EndsWith('.') ||
            name.Contains("..", StringComparison.Ordinal) ||
            name.Contains("@{", StringComparison.Ordinal) ||
            name.Any(c => char.IsControl(c) || c is ' ' or '\\' or '~' or '^' or ':' or '?' or '*' or '[') ||
            name.Split('/').Any(
                part => part.Length == 0 || part.StartsWith('.') || part.EndsWith(".lock", StringComparison.Ordinal))))
        {
            throw new ArgumentException(
                "Supply a valid, fully qualified Git branch ref (refs/heads/...).",
                nameof(revision));
        }

        Revision = revision;
        Path = path is null ? [] : [.. path.Select(component => CopyPathComponent(component.Span))];

        if (!Enum.IsDefined(kind))
            throw new ArgumentOutOfRangeException(nameof(kind));

        Kind = kind;

        if (kind is GitSourceKind.Blob && Path.IsEmpty)
            throw new ArgumentException("A blob request needs a non-empty path.", nameof(path));
    }

    private GitSourceRequest(Uri repositoryUri, GitSourceKind kind, ImmutableArray<string> revisionAndPath)
    {
        RepositoryUri = repositoryUri;
        Kind = kind;
        BrowseRevisionAndPath = revisionAndPath;
    }

    /// <summary>The Smart HTTP base URI, without credentials, query, or fragment.</summary>
    public Uri RepositoryUri { get; }

    /// <summary>The explicit revision, or null when the browser URL needs a ref/path split.</summary>
    public GitRevision? Revision { get; }

    /// <summary>The explicitly supplied path as Git filename bytes; an empty path is the root tree.</summary>
    public ImmutableArray<ImmutableArray<byte>> Path { get; } = [];

    /// <summary>The required kind at the selected path.</summary>
    public GitSourceKind Kind { get; }

    /// <summary>Escaped browser path segments still to split into a revision and Git path.</summary>
    public ImmutableArray<string> BrowseRevisionAndPath { get; } = [];

    /// <summary>Parses GitHub and GitLab repository-root, tree and blob URLs without using the network.</summary>
    public static GitSourceRequest ParseBrowseUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var browseUri) || url.Contains('\\'))
            throw new ArgumentException("Invalid Git browse URL.", nameof(url));

        var uri = NormalizeRepositoryUri(browseUri);
        var host = uri.Host;

        if (host is not ("github.com" or "gitlab.com") || !uri.IsDefaultPort)
            throw new ArgumentException("Unsupported Git browse host; supply an explicit repository URI.", nameof(url));

        // Uri normalizes dot segments. Inspect the original path so it cannot change the requested Git path.
        var pathStart = url.IndexOf('/', url.IndexOf("://", StringComparison.Ordinal) + 3);
        var pieces = pathStart < 0 ? [] : url[(pathStart + 1)..].TrimEnd('/').Split('/');

        if (pieces.Length < 2)
            throw new ArgumentException("A Git browse URL needs an owner and repository.", nameof(url));

        for (var i = 0; i < pieces.Length; i++)
        {
            var bytes = DecodeSegment(pieces[i]);

            if (bytes.Length == 0 || bytes.AsSpan().IndexOf((byte)0) >= 0 ||
                bytes.AsSpan().SequenceEqual("."u8) || bytes.AsSpan().SequenceEqual(".."u8))
            {
                throw new ArgumentException("Invalid Git browse path component.", nameof(url));
            }
        }

        var marker = -1;
        var repoLength = pieces.Length;

        if (host is "github.com")
        {
            repoLength = 2;

            if (pieces.Length > 2)
                marker = 2;
        }
        else
        {
            var delimiter = -1;

            for (var i = 2; i + 1 < pieces.Length; i++)
            {
                if (pieces[i] is "-" && pieces[i + 1] is "tree" or "blob")
                {
                    delimiter = i;
                    break;
                }
            }

            if (delimiter >= 0)
            {
                repoLength = delimiter;
                marker = delimiter + 1;
            }
            else
            {
                marker = Array.FindIndex(pieces, 2, piece => piece is "tree" or "blob");

                if (marker >= 0)
                    repoLength = marker;
            }
        }

        var repo =
            string.Join(
                '/',
                pieces.Take(repoLength).Select(x => EncodeSegment(CopyPathComponent(DecodeSegment(x)).AsSpan())));

        if (!repo.EndsWith(".git", StringComparison.Ordinal))
            repo += ".git";

        var repositoryUri = new Uri($"{uri.GetLeftPart(UriPartial.Authority)}/{repo}");

        if (marker < 0)
            return new GitSourceRequest(repositoryUri, new GitRevision.Head(), kind: GitSourceKind.Tree);

        if (marker + 1 >= pieces.Length || pieces[marker] is not ("tree" or "blob"))
            throw new ArgumentException("Expected a Git tree or blob URL with a revision.", nameof(url));

        var kind = pieces[marker] is "tree" ? GitSourceKind.Tree : GitSourceKind.Blob;
        return new GitSourceRequest(repositoryUri, kind, [.. pieces[(marker + 1)..]]);
    }

    internal static Uri NormalizeRepositoryUri(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);

        if (!uri.IsAbsoluteUri || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            !uri.OriginalString.Contains("://", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Supply an absolute HTTP(S) repository URI without credentials, query, or fragment.",
                nameof(uri));
        }

        return new Uri(uri.AbsoluteUri.TrimEnd('/'));
    }

    internal static ImmutableArray<ImmutableArray<byte>> DecodePath(IEnumerable<string> components) =>
        [.. components.Select(component => CopyPathComponent(DecodeSegment(component)))];

    internal static ImmutableArray<byte> CopyPathComponent(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty || bytes.IndexOfAny((byte)0, (byte)'/') >= 0 ||
            bytes.SequenceEqual("."u8) || bytes.SequenceEqual(".."u8))
        {
            throw new ArgumentException("Invalid Git filename component.");
        }

        return ImmutableArray.Create(bytes);
    }

    internal static byte[] DecodeSegment(string segment)
    {
        var bytes = new List<byte>();
        var start = 0;

        while (segment.IndexOf('%', start) is var percent && percent >= 0)
        {
            bytes.AddRange(StrictUtf8.GetBytes(segment[start..percent]));

            if (percent + 2 >= segment.Length ||
                !byte.TryParse(
                    segment.AsSpan(percent + 1, 2),
                    NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture,
                    out var value))
            {
                throw new ArgumentException("Invalid percent escape in Git browse URL.");
            }

            bytes.Add(value);
            start = percent + 3;
        }

        bytes.AddRange(StrictUtf8.GetBytes(segment[start..]));
        return [.. bytes];
    }

    internal static string EncodeSegment(ReadOnlySpan<byte> bytes)
    {
        var result = new StringBuilder();

        foreach (var b in bytes)
        {
            if (b is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z' or
                >= (byte)'0' and <= (byte)'9' or (byte)'-' or (byte)'.' or (byte)'_' or (byte)'~')
            {
                result.Append((char)b);
            }
            else
                result.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }

        return result.ToString();
    }
}

/// <summary>The immutable identity of a resolved source. The attributed commit of an application may differ.</summary>
public sealed class GitResolvedSource
{
    internal GitResolvedSource(
        GitSourceRequest request,
        string commitId,
        ImmutableArray<ImmutableArray<byte>> path,
        string? referenceName = null,
        string? symbolicTarget = null)
    {
        Request = request;
        CommitId = commitId;
        Path = path;
        ReferenceName = referenceName;
        SymbolicTarget = symbolicTarget;
    }

    /// <summary>The input request, including the repository URI and expected path kind.</summary>
    public GitSourceRequest Request { get; }

    /// <summary>The commit ID that identifies this source.</summary>
    public string CommitId { get; }

    /// <summary>The selected raw path; empty for the root tree.</summary>
    public ImmutableArray<ImmutableArray<byte>> Path { get; }

    /// <summary>The advertised ref used for resolution, or null for a full commit ID.</summary>
    public string? ReferenceName { get; }

    /// <summary>The advertised symbolic target of the ref, if any.</summary>
    public string? SymbolicTarget { get; }

    /// <summary>Gets a commit-pinned browse URL for GitHub or GitLab, if supported.</summary>
    public Uri? PinnedBrowseUri
    {
        get
        {
            var repository = Request.RepositoryUri;
            if (repository.Host is not ("github.com" or "gitlab.com") || !repository.IsDefaultPort ||
                (Request.Kind is GitSourceKind.Any && !Path.IsEmpty))
                return null;

            var baseUri = repository.AbsoluteUri;
            if (baseUri.EndsWith(".git", StringComparison.Ordinal))
                baseUri = baseUri[..^4];

            var marker = repository.Host is "gitlab.com" ? "/-" : "";
            var kind = Request.Kind is GitSourceKind.Blob ? "blob" : "tree";
            var suffix = Path.IsEmpty ? "" : "/" + string.Join('/', Path.Select(x => GitSourceRequest.EncodeSegment(x.AsSpan())));
            return new Uri($"{baseUri}{marker}/{kind}/{CommitId}{suffix}");
        }
    }
}
