using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace GitCore;

/// <summary>One immediate child in a path store.</summary>
/// <param name="Name">A single relative path component.</param>
/// <param name="IsDirectory">Whether the child is a directory or a virtual prefix.</param>
public sealed record GitPathStorageEntry(string Name, bool IsDirectory);

/// <summary>Read-only storage addressed by ordinal, slash-separated relative paths.</summary>
/// <remarks>
/// Paths contain no empty, dot, or dot-dot components. The empty path denotes the root for directory listing.
/// Implementations must support concurrent calls and propagate errors other than missing entries.
/// </remarks>
public interface IGitPathStorage
{
    /// <summary>
    /// Opens a file at position zero, or returns null if missing. The caller owns the stream.
    /// Streams for Git pack files must expose their length without reading the whole file and support
    /// either seeking or <see cref="IGitRandomAccessRead"/>.
    /// </summary>
    Stream? OpenRead(string path);

    /// <summary>Enumerates immediate children by name; returns no entries for a missing directory.</summary>
    IEnumerable<GitPathStorageEntry> EnumerateEntries(string directoryPath);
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
    /// <summary>Addresses a directory relative to the supplied store's root.</summary>
    public GitDirectoryLocation(IGitPathStorage storage, string path = "")
    {
        ArgumentNullException.ThrowIfNull(storage);
        ValidatePath(path, allowRoot: true);
        Storage = storage;
        Path = path;
    }

    /// <summary>Gets the path store containing this directory.</summary>
    public IGitPathStorage Storage { get; }

    /// <summary>Gets the relative path, or an empty string for the store root.</summary>
    public string Path { get; }

    internal GitDirectoryLocation Child(string path) => new(Storage, Combine(path));

    internal Stream? OpenRead(string path) => Storage.OpenRead(Combine(path));

    internal IEnumerable<GitPathStorageEntry> EnumerateEntries(string path = "") =>
        Storage.EnumerateEntries(Combine(path));

    internal string? ReadText(string path)
    {
        using var stream = OpenRead(path);

        if (stream is null)
            return null;

        using var reader = new StreamReader(stream, leaveOpen: true);
        return reader.ReadToEnd();
    }

    internal IEnumerable<string> ReadLines(string path)
    {
        using var stream = OpenRead(path);

        if (stream is null)
            yield break;

        using var reader = new StreamReader(stream, leaveOpen: true);

        while (reader.ReadLine() is { } line)
            yield return line;
    }

    internal string DisplayPath(string path = "") =>
        Storage is PhysicalGitPathStorage physical ? physical.GetNativePath(Combine(path)) : Combine(path);

    private string Combine(string path)
    {
        ValidatePath(path, allowRoot: true);

        return (Path.Length, path.Length) switch
        {
            (0, _) => path,
            (_, 0) => Path,

            _ =>
            Path + "/" + path
        };
    }

    internal static void ValidatePath(string path, bool allowRoot)
    {
        ArgumentNullException.ThrowIfNull(path);

        if (allowRoot && path.Length == 0)
            return;

        if (path.AsSpan().IndexOfAny('\\', '\0') >= 0 ||
            path.Split('/').Any(part => part is "" or "." or ".."))
        {
            throw new ArgumentException($"Expected a slash-separated relative path, got '{path}'.", nameof(path));
        }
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
    public Stream? OpenRead(string path)
    {
        GitDirectoryLocation.ValidatePath(path, allowRoot: false);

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
    public IEnumerable<GitPathStorageEntry> EnumerateEntries(string directoryPath)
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

    internal string GetNativePath(string relativePath)
    {
        GitDirectoryLocation.ValidatePath(relativePath, allowRoot: true);

        if (OperatingSystem.IsWindows() && relativePath.Contains(':'))
            throw new ArgumentException("Native Windows paths must not contain a colon.", nameof(relativePath));

        return Path.Combine(RootDirectory, relativePath.Replace('/', Path.DirectorySeparatorChar));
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
    private readonly Dictionary<string, byte[]> _files;

    /// <summary>Snapshots the path mapping. Callers must not mutate supplied byte arrays.</summary>
    public MemoryGitPathStorage(IEnumerable<KeyValuePair<string, byte[]>> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        _files = new Dictionary<string, byte[]>(StringComparer.Ordinal);

        foreach (var (path, data) in files)
        {
            GitDirectoryLocation.ValidatePath(path, allowRoot: false);
            ArgumentNullException.ThrowIfNull(data);
            _files.Add(path, data);
        }
    }

    /// <inheritdoc/>
    public Stream? OpenRead(string path)
    {
        GitDirectoryLocation.ValidatePath(path, allowRoot: false);
        return _files.TryGetValue(path, out var data) ? new MemoryStream(data, writable: false) : null;
    }

    /// <inheritdoc/>
    public IEnumerable<GitPathStorageEntry> EnumerateEntries(string directoryPath)
    {
        GitDirectoryLocation.ValidatePath(directoryPath, allowRoot: true);
        var prefix = directoryPath.Length == 0 ? "" : directoryPath + "/";
        var seen = new HashSet<GitPathStorageEntry>();

        foreach (var path in _files.Keys)
        {
            if (!path.StartsWith(prefix, StringComparison.Ordinal))
                continue;

            var child = path[prefix.Length..];
            var separator = child.IndexOf('/');

            var entry =
                separator < 0
                ?
                new GitPathStorageEntry(child, IsDirectory: false)
                :
                new GitPathStorageEntry(child[..separator], IsDirectory: true);

            if (seen.Add(entry))
                yield return entry;
        }
    }
}
