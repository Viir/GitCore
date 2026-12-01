using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;

namespace GitCore;

/// <summary>
/// Represents an immutable Git repository containing fetched objects (commits, trees, and blobs).
/// </summary>
public record Repository(
    ImmutableDictionary<string, PackFile.PackObject> Objects) : IGitObjectSource, IGitObjectInfoSource
{
    /// <summary>
    /// Creates an empty repository.
    /// </summary>
    public static Repository Empty { get; } = new Repository([]);

    /// <summary>
    /// Creates a new repository with additional objects merged in.
    /// </summary>
    /// <param name="additionalObjects">Additional objects to add to the repository</param>
    /// <returns>A new repository containing all objects from this repository plus the additional objects</returns>
    public Repository WithObjects(ImmutableDictionary<string, PackFile.PackObject> additionalObjects)
    {
        return new Repository(Objects.AddRange(additionalObjects));
    }

    /// <summary>
    /// Gets an object by its hash, or null if not found.
    /// </summary>
    public PackFile.PackObject? GetObject(string hash)
    {
        return Objects.TryGetValue(hash, out var obj) ? obj : null;
    }

    /// <summary>
    /// Checks if the repository contains an object with the given hash.
    /// </summary>
    public bool ContainsObject(string hash)
    {
        return Objects.ContainsKey(hash);
    }

    /// <inheritdoc/>
    public ValueTask<GitObjectReadResult<GitObject>> LookupAvailableObjectAsync(
        string objectId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var id = GitObjects.NormalizeObjectId(objectId);
        var obj = GetObject(id);

        return
            ValueTask.FromResult(
                Result(
                    id,
                    obj is null ? null : new GitObject(obj.Type, obj.Size, obj.Data, id),
                    nameof(LookupAvailableObjectAsync)));
    }

    /// <inheritdoc/>
    public ValueTask<GitObjectReadResult<GitObjectInfo>> LookupObjectInfoAsync(
        string objectId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var id = GitObjects.NormalizeObjectId(objectId);
        var obj = GetObject(id);

        return
            ValueTask.FromResult(
                Result(
                    id,
                    obj is null ? null : new GitObjectInfo(obj.Type, obj.Size),
                    nameof(LookupObjectInfoAsync)));
    }

    private static GitObjectReadResult<T> Result<T>(string id, T? value, string operation)
        where T : class
    {
        return
            value is not null
            ?
            new GitObjectReadResult<T>(id, GitObjectLookupStatus.Found, value, null)
            :
            new GitObjectReadResult<T>(
                id,
                GitObjectLookupStatus.Missing,
                null,
                new GitObjectNotFoundException(id, new GitErrorContext(operation, ObjectId: id)));
    }
}
