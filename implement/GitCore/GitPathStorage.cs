using System;
using System.Collections.Generic;
using System.IO;

namespace GitCore;

/// <summary>One immediate child in a path store.</summary>
/// <param name="Name">A single relative path component.</param>
/// <param name="IsDirectory">Whether the child is a directory or a virtual prefix.</param>
public sealed record GitPathStorageEntry(string Name, bool IsDirectory);

/// <summary>Read-only storage addressed by relative path components.</summary>
/// <remarks>
/// Implementations must support concurrent calls and propagate errors other than missing entries.
/// </remarks>
public interface IGitPathStorage
{
    /// <summary>
    /// Opens a file at position zero, or returns null if missing. The caller owns the stream.
    /// Streams for Git pack files must expose their length without reading the whole file and support
    /// either seeking or <see cref="IGitRandomAccessRead"/>.
    /// </summary>
    Stream? OpenRead(GitStoragePath path);

    /// <summary>Enumerates immediate children by name; returns no entries for a missing directory.</summary>
    IEnumerable<GitPathStorageEntry> EnumerateEntries(GitStoragePath directoryPath);
}

/// <summary>Optional capability for pack streams backed by native positional or remote range reads.</summary>
public interface IGitRandomAccessRead
{
    /// <summary>
    /// Reads from the specified offset without changing stream position. Supports concurrent calls.
    /// Returns the number of bytes read, or zero at end of file.
    /// </summary>
    int ReadAt(long offset, Span<byte> destination);
}

/// <summary>Identifies a directory in a path store independently of any host filesystem path.</summary>
public sealed class GitDirectoryLocation
{
    /// <summary>Addresses the supplied store's root.</summary>
    public GitDirectoryLocation(IGitPathStorage storage) : this(storage, GitStoragePath.Root)
    {
    }

    /// <summary>Addresses a directory relative to the supplied store's root.</summary>
    public GitDirectoryLocation(IGitPathStorage storage, GitStoragePath path)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(path);
        Storage = storage;
        Path = path;
    }

    /// <summary>Gets the path store containing this directory.</summary>
    public IGitPathStorage Storage { get; }

    /// <summary>Gets the path relative to the store root.</summary>
    public GitStoragePath Path { get; }

    internal GitDirectoryLocation Child(GitStoragePath path) => new(Storage, Path.Append(path));

    internal Stream? OpenRead(GitStoragePath path) => Storage.OpenRead(Path.Append(path));

    internal IEnumerable<GitPathStorageEntry> EnumerateEntries() => Storage.EnumerateEntries(Path);

    internal string? ReadText(GitStoragePath path)
    {
        using var stream = OpenRead(path);

        if (stream is null)
            return null;

        using var reader = new StreamReader(stream, leaveOpen: true);
        return reader.ReadToEnd();
    }

    internal IEnumerable<string> ReadLines(GitStoragePath path)
    {
        using var stream = OpenRead(path);

        if (stream is null)
            yield break;

        using var reader = new StreamReader(stream, leaveOpen: true);

        while (reader.ReadLine() is { } line)
            yield return line;
    }

    internal string DisplayPath(GitStoragePath? path = null)
    {
        var fullPath = path is null ? Path : Path.Append(path);

        return
            Storage is PhysicalGitPathStorage physical
            ?
            physical.GetNativePath(fullPath)
            :
            fullPath.ToSlashSeparatedKey();
    }
}

/// <summary>Adapts a native directory to the path storage contract.</summary>
public sealed class PhysicalGitPathStorage : IGitPathStorage
{
    /// <summary>Creates a path store rooted at a native filesystem directory.</summary>
    public PhysicalGitPathStorage(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        RootDirectory = Path.GetFullPath(rootDirectory);
    }

    /// <summary>Gets the absolute native path of the store root.</summary>
    public string RootDirectory { get; }

    /// <inheritdoc/>
    public Stream? OpenRead(GitStoragePath path)
    {
        ArgumentNullException.ThrowIfNull(path);

        if (path.IsRoot)
            throw new ArgumentException("The store root is not a file.", nameof(path));

        try
        {
            return new PhysicalReadStream(GetNativePath(path));
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <inheritdoc/>
    public IEnumerable<GitPathStorageEntry> EnumerateEntries(GitStoragePath directoryPath)
    {
        var path = GetNativePath(directoryPath);
        using var entries = OpenDirectory(path);

        if (entries is null)
            yield break;

        while (MoveNext(entries))
        {
            var entry = entries.Current;
            yield return new GitPathStorageEntry(entry.Name, entry is DirectoryInfo);
        }
    }

    private static IEnumerator<FileSystemInfo>? OpenDirectory(string path)
    {
        try
        {
            return new DirectoryInfo(path).EnumerateFileSystemInfos().GetEnumerator();
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    internal string GetNativePath(GitStoragePath relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        var nativePath = RootDirectory;

        foreach (var component in relativePath.Components)
        {
            if (OperatingSystem.IsWindows() && component.AsSpan().IndexOfAny('\\', ':') >= 0)
            {
                throw new ArgumentException(
                    "A Windows path component cannot contain a backslash or colon.",
                    nameof(relativePath));
            }

            nativePath = Path.Combine(nativePath, component);
        }

        return nativePath;
    }

    private static bool MoveNext(IEnumerator<FileSystemInfo> entries)
    {
        try
        {
            return entries.MoveNext();
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    private sealed class PhysicalReadStream(string path)
        : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1, FileOptions.RandomAccess), IGitRandomAccessRead
    {
        public int ReadAt(long offset, Span<byte> destination) =>
            RandomAccess.Read(SafeFileHandle, destination, offset);
    }
}

/// <summary>Adapts a dictionary of virtual file paths to a read-only Git path store.</summary>
public sealed class MemoryGitPathStorage : IGitPathStorage
{
    private readonly Dictionary<GitStoragePath, byte[]> _files = [];

    /// <summary>Snapshots the mapping from slash-separated keys. Callers must not mutate supplied byte arrays.</summary>
    public MemoryGitPathStorage(IEnumerable<KeyValuePair<string, byte[]>> files)
    {
        ArgumentNullException.ThrowIfNull(files);

        foreach (var (key, data) in files)
            AddFile(GitStoragePath.Parse(key), data);
    }

    /// <summary>Snapshots the mapping from component paths. Callers must not mutate supplied byte arrays.</summary>
    public MemoryGitPathStorage(IEnumerable<KeyValuePair<GitStoragePath, byte[]>> files)
    {
        ArgumentNullException.ThrowIfNull(files);

        foreach (var (path, data) in files)
            AddFile(path, data);
    }

    /// <inheritdoc/>
    public Stream? OpenRead(GitStoragePath path)
    {
        ValidateFilePath(path);
        return _files.TryGetValue(path, out var data) ? new MemoryStream(data, writable: false) : null;
    }

    /// <inheritdoc/>
    public IEnumerable<GitPathStorageEntry> EnumerateEntries(GitStoragePath directoryPath)
    {
        ArgumentNullException.ThrowIfNull(directoryPath);
        var depth = directoryPath.Components.Length;
        var seen = new HashSet<GitPathStorageEntry>();

        foreach (var path in _files.Keys)
        {
            if (!directoryPath.IsAncestorOf(path))
                continue;

            var entry =
                new GitPathStorageEntry(path.Components[depth], IsDirectory: path.Components.Length > depth + 1);

            if (seen.Add(entry))
                yield return entry;
        }
    }

    private void AddFile(GitStoragePath path, byte[] data)
    {
        ValidateFilePath(path);
        ArgumentNullException.ThrowIfNull(data);
        _files.Add(path, data);
    }

    private static void ValidateFilePath(GitStoragePath path)
    {
        ArgumentNullException.ThrowIfNull(path);

        if (path.IsRoot)
            throw new ArgumentException("The store root is not a file.", nameof(path));
    }
}
