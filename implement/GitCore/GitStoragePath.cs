using System;
using System.Collections.Immutable;

namespace GitCore;

/// <summary>Identifies a relative location in a Git path store by its ordinal, case-sensitive components.</summary>
/// <remarks>The store or worktree supplies the root. This type does not interpret native filesystem paths.</remarks>
public sealed class GitStoragePath : IEquatable<GitStoragePath>, IComparable<GitStoragePath>
{
    private readonly int _hashCode;

    private GitStoragePath(ImmutableArray<string> components)
    {
        Components = components;
        var hash = new HashCode();

        foreach (var component in components)
            hash.Add(component, StringComparer.Ordinal);

        _hashCode = hash.ToHashCode();
    }

    /// <summary>The empty path, relative to the store root.</summary>
    public static GitStoragePath Root { get; } = new([]);

    /// <summary>The standard worktree HEAD path.</summary>
    public static GitStoragePath Head { get; } = new(["HEAD"]);

    /// <summary>The standard object directory path.</summary>
    public static GitStoragePath Objects { get; } = new(["objects"]);

    /// <summary>The pack directory path, relative to an object directory.</summary>
    public static GitStoragePath Pack { get; } = new(["pack"]);

    /// <summary>The standard packed references path.</summary>
    public static GitStoragePath PackedRefs { get; } = new(["packed-refs"]);

    /// <summary>The standard shallow boundaries path.</summary>
    public static GitStoragePath Shallow { get; } = new(["shallow"]);

    /// <summary>The standard shared repository configuration path.</summary>
    public static GitStoragePath Config { get; } = new(["config"]);

    /// <summary>The standard per-worktree configuration path.</summary>
    public static GitStoragePath WorktreeConfig { get; } = new(["config.worktree"]);

    /// <summary>Gets the ordered path components, without separators.</summary>
    public ImmutableArray<string> Components { get; }

    /// <summary>Gets whether this path denotes the store root.</summary>
    public bool IsRoot => Components.IsEmpty;

    /// <summary>Gets the enclosing path, or null for the root.</summary>
    public GitStoragePath? Parent =>
        Components.Length switch
        {
            0 => null,
            1 => Root,
            2 => FromValidatedComponent(Components[0]),

            _ =>
            new(Components.RemoveAt(Components.Length - 1))
        };

    /// <summary>
    /// Creates a relative path from components. Components cannot be empty, dot, dot-dot, or contain slash or NUL.
    /// </summary>
    public static GitStoragePath FromComponents(params ReadOnlySpan<string> components)
    {
        foreach (var component in components)
            ValidateComponent(component);

        return components.Length switch
        {
            0 => Root,
            1 => FromValidatedComponent(components[0]),

            _ =>
            new(ImmutableArray.Create(components))
        };
    }

    /// <summary>Decodes a slash-separated storage key. An empty key denotes the root; backslash is literal.</summary>
    public static GitStoragePath Parse(string key)
    {
        ArgumentNullException.ThrowIfNull(key);

        return
            key.Length == 0
            ?
            Root
            :
            key.Contains('/')
            ?
            FromComponents(key.Split('/'))
            :
            FromComponents(key);
    }

    /// <summary>Appends one component without interpreting it as a path.</summary>
    public GitStoragePath Append(string component)
    {
        ValidateComponent(component);
        return IsRoot ? FromValidatedComponent(component) : new(Components.Add(component));
    }

    /// <summary>Appends a relative suffix component by component.</summary>
    public GitStoragePath Append(GitStoragePath suffix)
    {
        ArgumentNullException.ThrowIfNull(suffix);
        return IsRoot ? suffix : suffix.IsRoot ? this : new(Components.AddRange(suffix.Components));
    }

    /// <summary>Tests whether this path is a strict component prefix of another path.</summary>
    public bool IsAncestorOf(GitStoragePath other)
    {
        ArgumentNullException.ThrowIfNull(other);

        return
            Components.Length < other.Components.Length &&
            Components.AsSpan().SequenceEqual(other.Components.AsSpan(..Components.Length));
    }

    /// <summary>Encodes this path as a slash-separated storage key, independent of the host filesystem.</summary>
    public string ToSlashSeparatedKey() => string.Join('/', Components);

    /// <summary>Compares paths lexicographically by ordinal component, with a matching prefix first.</summary>
    public int CompareTo(GitStoragePath? other)
    {
        if (other is null)
            return 1;

        var sharedLength = Math.Min(Components.Length, other.Components.Length);

        for (var index = 0; index < sharedLength; index++)
        {
            var comparison = StringComparer.Ordinal.Compare(Components[index], other.Components[index]);

            if (comparison != 0)
                return comparison;
        }

        return Components.Length.CompareTo(other.Components.Length);
    }

    /// <summary>Compares paths component by component using ordinal equality.</summary>
    public bool Equals(GitStoragePath? other) =>
        ReferenceEquals(this, other) ||
        (other is not null && Components.AsSpan().SequenceEqual(other.Components.AsSpan()));

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is GitStoragePath path && Equals(path);

    /// <inheritdoc/>
    public override int GetHashCode() => _hashCode;

    /// <inheritdoc/>
    public override string ToString() => ToSlashSeparatedKey();

    /// <summary>Tests paths for ordinal component equality.</summary>
    public static bool operator ==(GitStoragePath? left, GitStoragePath? right) => Equals(left, right);

    /// <summary>Tests paths for ordinal component inequality.</summary>
    public static bool operator !=(GitStoragePath? left, GitStoragePath? right) => !Equals(left, right);

    private static GitStoragePath FromValidatedComponent(string component) =>
        GetCommonPath(component) ?? new([component]);

    private static GitStoragePath? GetCommonPath(string component) =>
        component switch
        {
            "HEAD" => Head,
            "objects" => Objects,
            "pack" => Pack,
            "packed-refs" => PackedRefs,
            "shallow" => Shallow,
            "config" => Config,
            "config.worktree" => WorktreeConfig,

            _ =>
            null
        };

    private static void ValidateComponent(string component)
    {
        ArgumentNullException.ThrowIfNull(component);

        if (component is "" or "." or ".." || component.AsSpan().IndexOfAny('/', '\0') >= 0)
            throw new ArgumentException($"Invalid relative storage component '{component}'.", nameof(component));
    }
}
