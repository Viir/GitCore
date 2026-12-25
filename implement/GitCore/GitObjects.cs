using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace GitCore;

/// <summary>
/// Provides parsers and traversal helpers for core Git object types.
/// </summary>
public static partial class GitObjects
{
    /// <summary>
    /// Represents a signature in a Git commit (author or committer).
    /// </summary>
    public record CommitSignature(
        string Name,
        string Email,
        DateTimeOffset Timestamp);

    /// <summary>
    /// Represents a Git commit with parsed metadata.
    /// </summary>
    public record CommitObject(
        string TreeHash,
        IReadOnlyList<string> ParentHashes,
        CommitSignature Author,
        CommitSignature Committer,
        string Message);

    /// <summary>Returns the stored message bytes from a commit payload, without decoding or trimming.</summary>
    public static ReadOnlyMemory<byte> GetCommitMessageBytes(ReadOnlyMemory<byte> commitData)
    {
        var separator = commitData.Span.IndexOf("\n\n"u8);

        if (separator < 0)
            throw new ArgumentException("Commit payload is missing the message separator.", nameof(commitData));

        return commitData[(separator + 2)..];
    }

    /// <summary>
    /// Represents an entry stored in a Git tree object.
    /// </summary>
    public record TreeEntry(
        string Mode,
        string Name,
        string HashBase16);

    /// <summary>
    /// Represents a parsed Git tree object.
    /// </summary>
    public record TreeObject(
        IReadOnlyList<TreeEntry> Entries);

    /// <summary>
    /// Parses a Git commit object from its raw byte data using exact header names.
    /// </summary>
    public static CommitObject ParseCommit(ReadOnlyMemory<byte> data)
    {
        var text = Encoding.UTF8.GetString(data.Span);
        var lines = text.Split('\n');

        string? treeHash = null;
        var parentHashes = new List<string>();
        string? authorLine = null;
        string? committerLine = null;
        var messageLines = new List<string>();
        var inMessage = false;

        foreach (var line in lines)
        {
            if (inMessage)
            {
                messageLines.Add(line);
            }
            else if (string.IsNullOrEmpty(line))
            {
                inMessage = true;
            }
            else if (line.StartsWith("tree ", StringComparison.Ordinal))
            {
                treeHash = line[5..];
            }
            else if (line.StartsWith("parent ", StringComparison.Ordinal))
            {
                parentHashes.Add(line[7..]);
            }
            else if (line.StartsWith("author ", StringComparison.Ordinal))
            {
                authorLine = line[7..];
            }
            else if (line.StartsWith("committer ", StringComparison.Ordinal))
            {
                committerLine = line[10..];
            }
        }

        var message = string.Join("\n", messageLines).TrimEnd('\n');

        if (treeHash is null)
            throw new InvalidOperationException("Commit missing tree");

        if (authorLine is null)
            throw new InvalidOperationException("Commit missing author");

        if (committerLine is null)
            throw new InvalidOperationException("Commit missing committer");

        var author = ParseSignature(authorLine);
        var committer = ParseSignature(committerLine);

        return
            new CommitObject(
                treeHash,
                parentHashes.AsReadOnly(),
                author,
                committer,
                message);
    }

    /// <summary>
    /// Parses a signature line (author or committer) from a Git commit.
    /// Format: "Name &lt;email&gt; timestamp timezone"
    /// </summary>
    private static CommitSignature ParseSignature(string signatureLine)
    {
        // Pattern: "Name <email> timestamp timezone"
        // Example: "John Doe <john@example.com> 1234567890 +0000"
        var match = CommitSignatureRegex().Match(signatureLine);

        if (!match.Success)
        {
            throw new InvalidOperationException($"Invalid signature format: {signatureLine}");
        }

        var name = match.Groups[1].Value;
        var email = match.Groups[2].Value;
        var timestampStr = match.Groups[3].Value;
        var timezoneStr = match.Groups[4].Value;

        // Parse Unix timestamp
        var timestamp = long.Parse(timestampStr, CultureInfo.InvariantCulture);
        var dateTime = DateTimeOffset.FromUnixTimeSeconds(timestamp);

        // Parse timezone offset
        var timezoneHours =
            int.Parse(timezoneStr.AsSpan(1, 2), CultureInfo.InvariantCulture);

        var timezoneMinutes =
            int.Parse(timezoneStr.AsSpan(3, 2), CultureInfo.InvariantCulture);

        var timezoneOffset =
            TimeSpan.FromMinutes((timezoneHours * 60 + timezoneMinutes) * (timezoneStr[0] == '-' ? -1 : 1));

        // Apply timezone offset
        var dateTimeWithOffset = dateTime.ToOffset(timezoneOffset);

        return new CommitSignature(name, email, dateTimeWithOffset);
    }

    /// <summary>
    /// Parses a Git tree object using UTF-8 display names. Use <see cref="ParseTreeWithRawNames"/>
    /// to distinguish and preserve names that are not valid UTF-8.
    /// </summary>
    public static TreeObject ParseTree(ReadOnlyMemory<byte> data)
    {
        var entries = new List<TreeEntry>();
        var span = data.Span;
        var offset = 0;

        while (offset < span.Length)
        {
            ReadTreeEntry(span, ref offset, out var mode, out var name, out var objectId);
            entries.Add(new TreeEntry(mode, Encoding.UTF8.GetString(name), objectId));
        }

        return new TreeObject(entries);
    }

    /// <summary>Parses immediate tree entries while preserving their original filename bytes.</summary>
    public static GitTree ParseTreeWithRawNames(ReadOnlyMemory<byte> data)
    {
        var entries = ImmutableArray.CreateBuilder<GitTreeEntry>();
        var span = data.Span;
        var offset = 0;

        while (offset < span.Length)
        {
            ReadTreeEntry(span, ref offset, out var mode, out var name, out var objectId);
            entries.Add(new GitTreeEntry(mode, ImmutableArray.Create(name), objectId));
        }

        return new GitTree(entries.ToImmutable());
    }

    private static void ReadTreeEntry(
        ReadOnlySpan<byte> data,
        ref int offset,
        out string mode,
        out ReadOnlySpan<byte> name,
        out string objectId)
    {
        var remaining = data[offset..];
        var modeEnd = remaining.IndexOf((byte)' ');

        if (modeEnd <= 0)
            throw new System.IO.InvalidDataException("A tree entry is missing its mode.");

        mode = Encoding.UTF8.GetString(remaining[..modeEnd]);
        remaining = remaining[(modeEnd + 1)..];
        var nameEnd = remaining.IndexOf((byte)0);
        const int ObjectIdLength = 20;

        if (nameEnd <= 0 || remaining.Length - nameEnd - 1 < ObjectIdLength)
            throw new System.IO.InvalidDataException("A tree entry is missing its name or object identifier.");

        name = remaining[..nameEnd];
        objectId = Convert.ToHexStringLower(remaining.Slice(nameEnd + 1, ObjectIdLength));
        offset += modeEnd + 1 + nameEnd + 1 + ObjectIdLength;
    }

    /// <summary>
    /// Gets the content carried by a Git blob object.
    /// </summary>
    public static ReadOnlyMemory<byte> GetBlobContent(ReadOnlyMemory<byte> data)
    {
        return data;
    }

    /// <summary>Computes a Git SHA-1 object identifier from its resolved type and payload.</summary>
    public static string ComputeObjectId(PackFile.ObjectType type, ReadOnlySpan<byte> data)
    {
        var typeName =
            type switch
            {
                PackFile.ObjectType.Commit => "commit",
                PackFile.ObjectType.Tree => "tree",
                PackFile.ObjectType.Blob => "blob",
                PackFile.ObjectType.Tag => "tag",

                _ =>
                throw new ArgumentOutOfRangeException(nameof(type), type, "Not a resolved object type.")
            };

        var header = string.Create(CultureInfo.InvariantCulture, $"{typeName} {data.Length}\0");

        // SHA-1 is required for compatibility with SHA-1 Git repositories.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        hash.AppendData(Encoding.ASCII.GetBytes(header));
        hash.AppendData(data);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal static string NormalizeObjectId(string objectId)
    {
        ArgumentNullException.ThrowIfNull(objectId);

        if (!TryNormalizeObjectId(objectId, out var normalized))
        {
            throw new ArgumentException(
                "GitCore requires full 40-character hexadecimal SHA-1 object identifiers.",
                nameof(objectId));
        }

        return normalized;
    }

    internal static bool TryNormalizeObjectId(string objectId, out string normalized)
    {
        normalized = objectId.Trim().ToLowerInvariant();

        if (normalized.Length is 40 && normalized.All(IsLowerHex))
            return true;

        normalized = string.Empty;
        return false;
    }

    internal static bool IsLowerHex(char value) => value is >= '0' and <= '9' or >= 'a' and <= 'f';

    /// <summary>
    /// Gets the immediate files contained in a Git tree.
    /// </summary>
    public static IReadOnlyDictionary<string, ReadOnlyMemory<byte>> GetFilesFromTree(
        string treeHashBase16,
        IReadOnlyDictionary<string, PackFile.PackObject> objectsByHashBase16)
    {
        var files = new Dictionary<string, ReadOnlyMemory<byte>>();

        if (!objectsByHashBase16.TryGetValue(treeHashBase16, out var treeObject))
        {
            throw new InvalidOperationException($"Tree {treeHashBase16} not found in pack file");
        }

        if (treeObject.Type is not PackFile.ObjectType.Tree)
        {
            throw new InvalidOperationException($"Object {treeHashBase16} is not a tree");
        }

        var tree = ParseTree(treeObject.Data);

        foreach (var entry in tree.Entries)
        {
            if (entry.Mode.StartsWith("100", StringComparison.Ordinal)) // Regular file
            {
                if (objectsByHashBase16.TryGetValue(entry.HashBase16, out var blobObject))
                {
                    if (blobObject.Type is PackFile.ObjectType.Blob)
                    {
                        files[entry.Name] = GetBlobContent(blobObject.Data);
                    }
                }
            }
            else if (entry.Mode is "40000") // Directory
            {
                // For now, we'll skip subdirectories
                // In a full implementation, we would recursively process them
            }
        }

        return files;
    }

    /// <summary>
    /// Recursively gets all files contained in a Git tree.
    /// </summary>
    public static IReadOnlyDictionary<IReadOnlyList<string>, ReadOnlyMemory<byte>> GetAllFilesFromTree(
        string treeHashBase16,
        Func<string, PackFile.PackObject?> getObjectByHashBase16,
        IReadOnlyList<string>? pathPrefix = null)
    {
        var files =
            new Dictionary<IReadOnlyList<string>, ReadOnlyMemory<byte>>(
                comparer: Common.EnumerableExtensions.EqualityComparer<IReadOnlyList<string>>());

        pathPrefix ??= [];

        var treeObject = getObjectByHashBase16(treeHashBase16);

        if (treeObject is null)
        {
            throw new InvalidOperationException($"Tree {treeHashBase16} not found in pack file");
        }

        if (treeObject.Type is not PackFile.ObjectType.Tree)
        {
            throw new InvalidOperationException($"Object {treeHashBase16} is not a tree");
        }

        var tree = ParseTree(treeObject.Data);

        foreach (var entry in tree.Entries)
        {
            var filePath = pathPrefix.Concat([entry.Name]).ToArray();

            if (entry.Mode.StartsWith("100", StringComparison.Ordinal)) // Regular file
            {
                var blobObject = getObjectByHashBase16(entry.HashBase16);

                if (blobObject is not null && blobObject.Type is PackFile.ObjectType.Blob)
                {
                    files[filePath] = GetBlobContent(blobObject.Data);
                }
            }
            else if (entry.Mode is "40000") // Directory
            {
                // Recursively process subdirectories
                var subFiles = GetAllFilesFromTree(entry.HashBase16, getObjectByHashBase16, filePath);

                foreach (var (subPath, content) in subFiles)
                {
                    files[subPath] = content;
                }
            }
        }

        return files;
    }

    /// <summary>
    /// Gets files from a specific subdirectory within a tree.
    /// </summary>
    public static IReadOnlyDictionary<IReadOnlyList<string>, ReadOnlyMemory<byte>> GetFilesFromSubdirectory(
        string treeHashBase16,
        IReadOnlyList<string> subdirectoryPath,
        Func<string, PackFile.PackObject?> getObjectByHashBase16)
    {
        // Navigate to the subdirectory by traversing the tree
        var currentTreeHash = treeHashBase16;

        foreach (var pathComponent in subdirectoryPath)
        {
            var treeObject = getObjectByHashBase16(currentTreeHash);

            if (treeObject is null)
            {
                throw new InvalidOperationException($"Tree {currentTreeHash} not found");
            }

            if (treeObject.Type is not PackFile.ObjectType.Tree)
            {
                throw new InvalidOperationException($"Object {currentTreeHash} is not a tree");
            }

            var tree = ParseTree(treeObject.Data);

            var entry =
                tree.Entries.FirstOrDefault(e => e.Name == pathComponent);

            if (entry is null)
            {
                throw new InvalidOperationException($"Path component '{pathComponent}' not found in tree");
            }

            if (entry.Mode is not "40000")
            {
                throw new InvalidOperationException($"Path component '{pathComponent}' is not a directory");
            }

            currentTreeHash = entry.HashBase16;
        }

        // Now get all files from the subdirectory tree
        return GetAllFilesFromTree(currentTreeHash, getObjectByHashBase16, pathPrefix: []);
    }

    /// <summary>
    /// Gets a named file from a Git commit.
    /// </summary>
    public static ReadOnlyMemory<byte> GetFileFromCommit(
        string commitHashBase16,
        string fileName,
        IReadOnlyDictionary<string, PackFile.PackObject> objectsByHashBase16)
    {
        if (!objectsByHashBase16.TryGetValue(commitHashBase16, out var commitObject))
        {
            throw new InvalidOperationException($"Commit {commitHashBase16} not found in pack file");
        }

        if (commitObject.Type is not PackFile.ObjectType.Commit)
        {
            throw new InvalidOperationException($"Object {commitHashBase16} is not a commit");
        }

        var commit = ParseCommit(commitObject.Data);
        var files = GetFilesFromTree(commit.TreeHash, objectsByHashBase16);

        if (!files.TryGetValue(fileName, out var fileContent))
        {
            throw new InvalidOperationException($"File {fileName} not found in tree");
        }

        return fileContent;
    }

    [GeneratedRegex(@"^(.+?)\s+<(.+?)>\s+(\d+)\s+([\+\-]\d{4})$")]
    private static partial Regex CommitSignatureRegex();
}
