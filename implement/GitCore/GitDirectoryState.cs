using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;

namespace GitCore;

/// <summary>Repository and worktree state, independently of any Git object source.</summary>
public interface IGitRepositoryStateSource
{
    /// <summary>Gets the configured promisor remotes, if any.</summary>
    IReadOnlyList<string> PromisorRemotes { get; }

    /// <summary>Gets configured partial-clone filters.</summary>
    IReadOnlyList<string> PartialCloneFilters { get; }

    /// <summary>Resolves a reference without looking up its target object; returns null if unresolved.</summary>
    string? ResolveReference(string reference);

    /// <summary>Reads the recorded shallow commit boundaries without looking up commits.</summary>
    IReadOnlySet<string> ReadShallowCommitIds();
}

/// <summary>Reads repository and worktree state from explicitly scoped Git directories.</summary>
/// <remarks>Does not open an object directory. Pass separate locations to represent a linked worktree.</remarks>
public sealed class GitDirectoryState : IGitRepositoryStateSource
{
    private readonly Lazy<(IReadOnlyList<string> PromisorRemotes, IReadOnlyList<string> Filters)>
        _partialCloneConfiguration;

    /// <summary>Binds the worktree and common locations. Configuration is read on first use.</summary>
    /// <param name="worktreeGitDirectory">The worktree-specific Git directory, containing its HEAD.</param>
    /// <param name="commonGitDirectory">The shared Git directory. Defaults to the worktree Git directory.</param>
    public GitDirectoryState(
        GitDirectoryLocation worktreeGitDirectory,
        GitDirectoryLocation? commonGitDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(worktreeGitDirectory);
        WorktreeGitDirectory = worktreeGitDirectory;
        CommonGitDirectory = commonGitDirectory ?? worktreeGitDirectory;
        _partialCloneConfiguration = new(ReadPartialCloneConfiguration);
    }

    /// <summary>Gets the scope used for worktree-specific state.</summary>
    public GitDirectoryLocation WorktreeGitDirectory { get; }

    /// <summary>Gets the scope used for shared repository state.</summary>
    public GitDirectoryLocation CommonGitDirectory { get; }

    /// <inheritdoc/>
    public IReadOnlyList<string> PromisorRemotes => _partialCloneConfiguration.Value.PromisorRemotes;

    /// <inheritdoc/>
    public IReadOnlyList<string> PartialCloneFilters => _partialCloneConfiguration.Value.Filters;

    /// <inheritdoc/>
    public string? ResolveReference(string reference)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);

        if (GitObjects.TryNormalizeObjectId(reference, out var directObjectId))
            return directObjectId;

        var visited = new HashSet<string>(StringComparer.Ordinal);
        var current = reference.Replace('\\', '/');

        for (var depth = 0; depth < 64; depth++)
        {
            if (!visited.Add(current))
            {
                throw new GitRepositoryException(
                    $"Symbolic reference cycle detected while resolving {reference}.",
                    Context(nameof(ResolveReference)));
            }

            var shared = IsSharedReference(current);
            var directory = shared ? CommonGitDirectory : WorktreeGitDirectory;

            if (current.Contains('\\'))
                throw new ArgumentException("Git reference names cannot contain a backslash.", nameof(reference));

            var content = directory.ReadText(GitStoragePath.Parse(current))?.Trim();

            if (content is null)
                return shared ? ResolvePackedReference(current) : null;

            if (content.StartsWith("ref: ", StringComparison.Ordinal))
            {
                current = content[5..].Trim();
                continue;
            }

            return GitObjects.TryNormalizeObjectId(content, out var objectId) ? objectId : null;
        }

        throw new GitResourceLimitException(
            $"Symbolic reference {reference} exceeded the maximum resolution depth of 64.",
            Context(nameof(ResolveReference)) with { ConfiguredLimit = 64, ObservedValue = 65 });
    }

    /// <inheritdoc/>
    public IReadOnlySet<string> ReadShallowCommitIds()
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);

        foreach (var line in CommonGitDirectory.ReadLines(GitStoragePath.Shallow))
        {
            if (!GitObjects.TryNormalizeObjectId(line, out var id))
            {
                var path = CommonGitDirectory.DisplayPath(GitStoragePath.Shallow);

                throw new GitRepositoryException(
                    $"Invalid commit identifier in shallow file {path}.",
                    Context(nameof(ReadShallowCommitIds)) with { StoragePath = path });
            }

            ids.Add(id);
        }

        return ids.ToFrozenSet(StringComparer.Ordinal);
    }

    private static bool IsSharedReference(string name) =>
        name.StartsWith("refs/", StringComparison.Ordinal) &&
        !name.StartsWith("refs/bisect/", StringComparison.Ordinal) &&
        !name.StartsWith("refs/worktree/", StringComparison.Ordinal) &&
        !name.StartsWith("refs/rewritten/", StringComparison.Ordinal);

    private string? ResolvePackedReference(string reference)
    {
        foreach (var line in CommonGitDirectory.ReadLines(GitStoragePath.PackedRefs))
        {
            if (line.Length is 0 || line[0] is '#' or '^')
                continue;

            var separator = line.IndexOf(' ');

            if (separator > 0 && line.AsSpan(separator + 1).SequenceEqual(reference))
                return GitObjects.TryNormalizeObjectId(line[..separator], out var objectId) ? objectId : null;
        }

        return null;
    }

    private (IReadOnlyList<string> PromisorRemotes, IReadOnlyList<string> Filters) ReadPartialCloneConfiguration()
    {
        var remotes = new HashSet<string>(StringComparer.Ordinal);
        var filters = new HashSet<string>(StringComparer.Ordinal);

        foreach (var lines in new[]
        {
            CommonGitDirectory.ReadLines(GitStoragePath.Config),
            WorktreeGitDirectory.ReadLines(GitStoragePath.WorktreeConfig)
        })
        {
            string? section = null;

            foreach (var rawLine in lines)
            {
                var line = rawLine.Trim();

                if (line.Length is 0 || line[0] is '#' or ';')
                    continue;

                if (line[0] is '[' && line[^1] is ']')
                {
                    section = line[1..^1].Trim();
                    continue;
                }

                var equals = line.IndexOf('=');

                if (equals < 0 || section is null)
                    continue;

                var key = line[..equals].Trim();
                var value = line[(equals + 1)..].Trim().Trim('"');

                if (value.Length == 0)
                    continue;

                if (section.Equals("extensions", StringComparison.OrdinalIgnoreCase) &&
                    key.Equals("partialClone", StringComparison.OrdinalIgnoreCase))
                {
                    remotes.Add(value);
                    continue;
                }

                const string RemotePrefix = "remote \"";

                if (!section.StartsWith(RemotePrefix, StringComparison.OrdinalIgnoreCase) ||
                    !section.EndsWith('"') || section.Length <= RemotePrefix.Length + 1)
                {
                    continue;
                }

                var remoteName = section[RemotePrefix.Length..^1];

                if (key.Equals("promisor", StringComparison.OrdinalIgnoreCase) && IsTrue(value))
                    remotes.Add(remoteName);

                else if (key.Equals("partialclonefilter", StringComparison.OrdinalIgnoreCase))
                    filters.Add(value);
            }
        }

        return
            (Array.AsReadOnly(remotes.Order(StringComparer.Ordinal).ToArray()),
            Array.AsReadOnly(filters.Order(StringComparer.Ordinal).ToArray()));
    }

    private static bool IsTrue(string value) =>
        value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("on", StringComparison.OrdinalIgnoreCase) ||
        value is "1";

    private GitErrorContext Context(string operation) => new(operation, WorktreeGitDirectory.DisplayPath());
}
