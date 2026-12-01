using System.Collections.Immutable;
using System.Text;

namespace GitCore;

/// <summary>Contains information that can be read without materializing an object's contents.</summary>
/// <param name="Type">The resolved type, or <see langword="null"/> if a delta base is unavailable.</param>
/// <param name="Size">The logical payload size in bytes, excluding the object header.</param>
public sealed record GitObjectInfo(PackFile.ObjectType? Type, long Size);

/// <summary>Reports the available data and any dependency that prevented a complete read.</summary>
/// <typeparam name="T">The type of information requested.</typeparam>
/// <param name="ObjectId">The requested object's identifier.</param>
/// <param name="Status">Whether the object was read completely or an object was missing.</param>
/// <param name="Value">The available data, which may be partial for a metadata lookup.</param>
/// <param name="Error">The unavailable object, which may be a delta base of the requested object.</param>
public sealed record GitObjectReadResult<T>(
    string ObjectId,
    GitObjectLookupStatus Status,
    T? Value,
    GitObjectNotFoundException? Error)
    where T : class;

/// <summary>Describes a tree entry without reading the referenced object.</summary>
/// <param name="Mode">The octal Git mode as stored in the tree.</param>
/// <param name="NameBytes">The original filename bytes, excluding the null terminator.</param>
/// <param name="ObjectId">The referenced object's identifier, even if it is unavailable.</param>
public sealed record GitTreeEntry(string Mode, ImmutableArray<byte> NameBytes, string ObjectId)
{
    /// <summary>Gets the UTF-8 display name, replacing invalid UTF-8 bytes.</summary>
    public string Name => Encoding.UTF8.GetString(NameBytes.AsSpan());

    /// <summary>Gets whether the entry refers to a child tree.</summary>
    public bool IsTree => Mode is "40000" or "040000";

    /// <summary>Gets whether the entry refers to a commit in a submodule.</summary>
    public bool IsGitLink => Mode is "160000";
}

/// <summary>Contains the immediate entries of a Git tree, in stored order.</summary>
/// <param name="Entries">The immutable entries, including subtrees and submodule links.</param>
public sealed record GitTree(ImmutableArray<GitTreeEntry> Entries);

/// <summary>Describes the outcome of resolving a path through tree entries.</summary>
public enum GitTreePathStatus
{
    /// <summary>Every path component was matched; the final entry's target was not read.</summary>
    Found,

    /// <summary>A component is absent or a non-directory entry was encountered before the end.</summary>
    NotFound,

    /// <summary>A tree needed to continue was unavailable.</summary>
    Blocked
}

/// <summary>Contains the longest resolved prefix of a path and, if blocked, what is needed to continue.</summary>
/// <param name="Status">The outcome of the lookup.</param>
/// <param name="MatchedComponents">The number of path components that were matched.</param>
/// <param name="LastEntry">The last matched entry, or <see langword="null"/> if none matched.</param>
/// <param name="BlockedTreeId">The tree to read next when blocked.</param>
/// <param name="Error">The missing object that blocked the read, which may be a delta base of that tree.</param>
public sealed record GitTreePathResult(
    GitTreePathStatus Status,
    int MatchedComponents,
    GitTreeEntry? LastEntry,
    string? BlockedTreeId = null,
    GitObjectNotFoundException? Error = null);
