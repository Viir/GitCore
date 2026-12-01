using AwesomeAssertions;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace GitCore.UnitTests;

public class LocalGitRepositoryTests
{
    [Fact]
    public void Reads_an_object_beyond_four_gib_without_materializing_the_pack()
    {
        using var temporary = new TemporaryRepository();
        var content = "small object in a sparse pack"u8.ToArray();
        var objectId = ComputeObjectId(PackFile.ObjectType.Blob, content);
        var packedObject = EncodeRegularObject(PackFile.ObjectType.Blob, content);
        const long ObjectOffset = 4_294_967_308;
        var packPath = Path.Combine(temporary.PackDirectory, "pack-sparse.pack");

        using (var pack = new FileStream(packPath, FileMode.CreateNew, FileAccess.Write))
        {
            WritePackHeader(pack, 1);
            pack.Position = ObjectOffset;
            pack.Write(packedObject);
            pack.Write(new byte[20]);
        }

        File.WriteAllBytes(
            Path.ChangeExtension(packPath, ".idx"),
            BuildPackIndex([(objectId, ObjectOffset)]));

        var bytesRead = 0L;

        using var repository =
            LocalGitRepository.Open(
                temporary.Path,
                new LocalRepositoryOptions
                {
                    Diagnostics =
                    diagnostic =>
                    {
                        if (diagnostic.Kind is GitDiagnosticEventKind.BytesRead)
                            bytesRead += diagnostic.ByteCount ?? 0;
                    }
                });

        var gitObject = repository.GetRequiredObject(objectId);

        gitObject.Type.Should().Be(PackFile.ObjectType.Blob);
        gitObject.Data.ToArray().Should().Equal(content);
        bytesRead.Should().BeLessThan(64 * 1024);
        new FileInfo(packPath).Length.Should().BeGreaterThan(4L * 1024 * 1024 * 1024);
    }

    [Fact]
    public async Task Resolves_ofs_and_cross_pack_ref_deltas_through_random_access()
    {
        using var temporary = new TemporaryRepository();
        var baseContent = "hello"u8.ToArray();
        var firstResult = "hello world"u8.ToArray();
        var secondResult = "hello world!"u8.ToArray();
        var baseId = ComputeObjectId(PackFile.ObjectType.Blob, baseContent);
        var firstResultId = ComputeObjectId(PackFile.ObjectType.Blob, firstResult);
        var secondResultId = ComputeObjectId(PackFile.ObjectType.Blob, secondResult);
        var baseObject = EncodeRegularObject(PackFile.ObjectType.Blob, baseContent);
        const long BaseOffset = 12;
        var ofsOffset = BaseOffset + baseObject.Length;
        var ofsDelta = EncodeOfsDelta(ofsOffset - BaseOffset, CreateDelta(baseContent, firstResult));

        WritePack(
            temporary.PackDirectory,
            "pack-base",
            [baseObject, ofsDelta],
            [(baseId, BaseOffset), (firstResultId, ofsOffset)]);

        var refDelta = EncodeRefDelta(firstResultId, CreateDelta(firstResult, secondResult));

        WritePack(
            temporary.PackDirectory,
            "pack-ref",
            [refDelta],
            [(secondResultId, 12)]);

        using var repository = LocalGitRepository.Open(temporary.Path);

        repository.GetRequiredObject(firstResultId).Data.ToArray().Should().Equal(firstResult);
        repository.GetRequiredObject(secondResultId).Data.ToArray().Should().Equal(secondResult);

        var uniqueLooseId =
            WriteLooseObject(temporary.ObjectsDirectory, PackFile.ObjectType.Blob, "loose blob"u8.ToArray());

        var diagnostics = new List<GitDiagnosticEvent>();

        using var metadataRepository =
            LocalGitRepository.Open(
                temporary.Path,
                new LocalRepositoryOptions
                {
                    MaximumMaterializedObjectSize = 0,
                    Diagnostics = diagnostics.Add
                });

        foreach (var (id, size) in new[]
        {
            (baseId, baseContent.Length),
            (firstResultId, firstResult.Length),
            (secondResultId, secondResult.Length),
            (uniqueLooseId, "loose blob"u8.Length)
        })
        {
            var info = await metadataRepository.LookupObjectInfoAsync(id);
            info.Status.Should().Be(GitObjectLookupStatus.Found);
            info.Value.Should().Be(new GitObjectInfo(PackFile.ObjectType.Blob, size));
        }

        diagnostics.Should().NotContain(diagnostic => diagnostic.Kind == GitDiagnosticEventKind.ObjectDecompressed);
    }

    [Fact]
    public async Task Resolves_a_missing_ref_delta_base_with_an_async_provider()
    {
        using var temporary = new TemporaryRepository();
        var baseContent = "provider base"u8.ToArray();
        var resultContent = "provider base plus"u8.ToArray();
        var baseId = ComputeObjectId(PackFile.ObjectType.Blob, baseContent);
        var resultId = ComputeObjectId(PackFile.ObjectType.Blob, resultContent);
        var refDelta = EncodeRefDelta(baseId, CreateDelta(baseContent, resultContent));

        WritePack(
            temporary.PackDirectory,
            "pack-ref-only",
            [refDelta],
            [(resultId, 12)]);

        File.WriteAllText(
            Path.Combine(temporary.Path, "config"),
            "[remote \"origin\"]\n\tpromisor = true\n");

        var providerCalls = 0;

        using var repository =
            LocalGitRepository.Open(
                temporary.Path,
                new LocalRepositoryOptions
                {
                    MissingObjectPolicy = MissingObjectPolicy.Custom,
                    MissingObjectProvider =
                    async (request, cancellationToken) =>
                    {
                        providerCalls++;
                        await Task.Yield();
                        cancellationToken.ThrowIfCancellationRequested();

                        return
                            new GitObject(
                                PackFile.ObjectType.Blob,
                                baseContent.Length,
                                baseContent,
                                request.ObjectId);
                    }
                });

        var info = await repository.LookupObjectInfoAsync(resultId);
        info.Status.Should().Be(GitObjectLookupStatus.MissingPromised);
        info.Value.Should().Be(new GitObjectInfo(null, resultContent.Length));
        info.Error!.ObjectId.Should().Be(baseId);

        var tree = await repository.ReadTreeAsync(resultId);
        tree.Status.Should().Be(GitObjectLookupStatus.MissingPromised);
        tree.Value.Should().BeNull();
        tree.Error!.ObjectId.Should().Be(baseId);

        var path = await repository.LookupTreeEntryAsync(resultId, ["file"u8.ToArray()]);
        path.Status.Should().Be(GitTreePathStatus.Blocked);
        path.BlockedTreeId.Should().Be(resultId);
        path.Error!.ObjectId.Should().Be(baseId);
        providerCalls.Should().Be(0);

        var result = await repository.GetObjectAsync(resultId);

        result.Should().NotBeNull();
        result!.Data.ToArray().Should().Equal(resultContent);
    }

    [Fact]
    public async Task Reads_commit_metadata_even_when_its_tree_and_parents_are_missing()
    {
        using var temporary = new TemporaryRepository();
        var treeId = new string('a', 40);
        var firstParent = new string('b', 40);
        var secondParent = new string('c', 40);

        var commitId =
            WriteLooseObject(
                temporary.ObjectsDirectory,
                PackFile.ObjectType.Commit,
                Encoding.ASCII.GetBytes(
                    $"tree {treeId}\nparent {firstParent}\nparent {secondParent}\n" +
                    "author Test <test@example.com> 0 +0530\n" +
                    "committer Test <test@example.com> 42 -0330\n\nTest\n"));

        using var repository = LocalGitRepository.Open(temporary.Path);
        repository.ReadShallowCommitIds().Should().BeEmpty();
        File.WriteAllText(Path.Combine(temporary.Path, "shallow"), $"{commitId}\n");
        repository.ReadShallowCommitIds().Should().ContainSingle().Which.Should().Be(commitId);

        var commit = await repository.ReadCommitAsync(commitId);
        commit.Status.Should().Be(GitObjectLookupStatus.Found);
        commit.Value!.TreeHash.Should().Be(treeId);
        commit.Value.ParentHashes.Should().Equal(firstParent, secondParent);
        commit.Value.Author.Timestamp.Offset.Should().Be(TimeSpan.FromMinutes(330));
        commit.Value.Committer.Timestamp.Offset.Should().Be(TimeSpan.FromMinutes(-210));
        commit.Value.Committer.Timestamp.ToUnixTimeSeconds().Should().Be(42);

        var missingTree = await repository.ReadTreeAsync(treeId);
        missingTree.Status.Should().Be(GitObjectLookupStatus.Missing);
        missingTree.Error!.ObjectId.Should().Be(treeId);
        var missingCommit = await repository.ReadCommitAsync(firstParent);
        missingCommit.Status.Should().Be(GitObjectLookupStatus.Missing);
        missingCommit.Error!.ObjectId.Should().Be(firstParent);
    }

    [Fact]
    public async Task Resolves_paths_by_raw_name_and_returns_progress_at_missing_trees()
    {
        using var temporary = new TemporaryRepository();
        var missingBlobId = new string('a', 40);
        var missingGitLinkId = new string('b', 40);

        var subtree =
            EncodeTree(
                ("100644", "a", missingBlobId),
                ("100644", "b", missingBlobId),
                ("100644", @"with\backslash", missingBlobId));

        subtree[7] = 0xfe; // Two distinct names that decode to the same replacement character.
        subtree[36] = 0xff;
        var subtreeId = ComputeObjectId(PackFile.ObjectType.Tree, subtree);

        var rootId =
            WriteLooseObject(
                temporary.ObjectsDirectory,
                PackFile.ObjectType.Tree,
                EncodeTree(("40000", "dir", subtreeId), ("160000", "module", missingGitLinkId)));

        ReadOnlyMemory<byte> dir = "dir"u8.ToArray();
        ReadOnlyMemory<byte> rawName = new byte[] { 0xff };

        using (var repository = LocalGitRepository.Open(temporary.Path))
        {
            var root = await repository.ReadTreeAsync(rootId);
            root.Status.Should().Be(GitObjectLookupStatus.Found);
            root.Value!.Entries.Select(entry => entry.ObjectId).Should().Equal(subtreeId, missingGitLinkId);
            root.Value.Entries[1].IsGitLink.Should().BeTrue();

            var entry = await repository.LookupTreeEntryAsync(rootId, [dir]);
            entry.Status.Should().Be(GitTreePathStatus.Found);
            entry.LastEntry!.ObjectId.Should().Be(subtreeId);

            var blocked = await repository.LookupTreeEntryAsync(rootId, [dir, rawName]);
            blocked.Status.Should().Be(GitTreePathStatus.Blocked);
            blocked.MatchedComponents.Should().Be(1);
            blocked.LastEntry!.Name.Should().Be("dir");
            blocked.BlockedTreeId.Should().Be(subtreeId);
            blocked.Error!.ObjectId.Should().Be(subtreeId);

            var absent = await repository.LookupTreeEntryAsync(rootId, ["absent"u8.ToArray()]);
            absent.Status.Should().Be(GitTreePathStatus.NotFound);
            absent.Error.Should().BeNull();
            var notDirectory = await repository.LookupTreeEntryAsync(rootId, ["module"u8.ToArray(), rawName]);
            notDirectory.Status.Should().Be(GitTreePathStatus.NotFound);
            notDirectory.LastEntry!.IsGitLink.Should().BeTrue();
        }

        WriteLooseObject(temporary.ObjectsDirectory, PackFile.ObjectType.Tree, subtree);

        using var reopened = LocalGitRepository.Open(temporary.Path);
        var found = await reopened.LookupTreeEntryAsync(subtreeId, [rawName]);
        found.Status.Should().Be(GitTreePathStatus.Found);
        found.LastEntry!.NameBytes.Should().Equal((byte)0xff);
        found.LastEntry.ObjectId.Should().Be(missingBlobId);

        var other = await reopened.LookupTreeEntryAsync(subtreeId, [new byte[] { 0xfe }]);
        other.LastEntry!.Name.Should().Be(found.LastEntry.Name);
        other.LastEntry.NameBytes.Should().Equal((byte)0xfe);

        var backslash = await reopened.LookupTreeEntryAsync(subtreeId, [@"with\backslash"u8.ToArray()]);
        backslash.Status.Should().Be(GitTreePathStatus.Found);
        backslash.LastEntry!.Name.Should().Be(@"with\backslash");
        (await reopened.LookupObjectInfoAsync(missingBlobId)).Status.Should().Be(GitObjectLookupStatus.Missing);
    }

    [Fact]
    public async Task Object_reader_resumes_a_blocked_lookup_from_an_in_memory_object_source()
    {
        var blob = MemoryObject(PackFile.ObjectType.Blob, "test content"u8.ToArray());
        var subtree = MemoryObject(PackFile.ObjectType.Tree, EncodeTree(("100644", "file", blob.SHA1base16)));
        var root = MemoryObject(PackFile.ObjectType.Tree, EncodeTree(("40000", "dir", subtree.SHA1base16)));
        var parent = new string('a', 40);

        var commit =
            MemoryObject(
                PackFile.ObjectType.Commit,
                Encoding.UTF8.GetBytes(
                    $"tree {root.SHA1base16}\nparent {parent}\n" +
                    "author Test <test@example.com> 0 +0000\ncommitter Test <test@example.com> 0 +0000\n\nTest\n"));

        var store =
            Repository.Empty.WithObjects(
                new[] { root, commit }.ToImmutableDictionary(obj => obj.SHA1base16, StringComparer.Ordinal));

        var reader = new GitObjectReader(store);

        var parsed = await reader.ReadCommitAsync(commit.SHA1base16.ToUpperInvariant());
        parsed.Value!.ParentHashes.Should().Equal(parent);
        parsed.Value.TreeHash.Should().Be(root.SHA1base16);

        ReadOnlyMemory<byte> file = "file"u8.ToArray();
        var blocked = await reader.LookupTreeEntryAsync(root.SHA1base16, ["dir"u8.ToArray(), file]);
        blocked.Status.Should().Be(GitTreePathStatus.Blocked);
        blocked.MatchedComponents.Should().Be(1);
        blocked.BlockedTreeId.Should().Be(subtree.SHA1base16);
        blocked.Error!.ObjectId.Should().Be(subtree.SHA1base16);

        var expanded =
            store.WithObjects(ImmutableDictionary<string, PackFile.PackObject>.Empty.Add(subtree.SHA1base16, subtree));

        var resumed = await new GitObjectReader(expanded).LookupTreeEntryAsync(blocked.BlockedTreeId!, [file]);
        resumed.Status.Should().Be(GitTreePathStatus.Found);
        resumed.LastEntry!.ObjectId.Should().Be(blob.SHA1base16);

        (await new GitObjectReader(expanded).LookupObjectInfoAsync(blob.SHA1base16)).Status
            .Should().Be(GitObjectLookupStatus.Missing);

        var complete =
            expanded.WithObjects(ImmutableDictionary<string, PackFile.PackObject>.Empty.Add(blob.SHA1base16, blob));

        (await new GitObjectReader(complete).LookupObjectInfoAsync(blob.SHA1base16)).Value
            .Should().Be(new GitObjectInfo(PackFile.ObjectType.Blob, blob.Size));
    }

    [Fact]
    public async Task Object_reader_never_falls_back_to_payload_reads_for_metadata()
    {
        var source = new PayloadOnlySource();
        var id = new string('a', 40);
        var reader = new GitObjectReader(source);

        Func<Task> lookupWithoutMetadata = async () => await reader.LookupObjectInfoAsync(id);
        await lookupWithoutMetadata.Should().ThrowAsync<NotSupportedException>();
        var withMetadata = new GitObjectReader(source, Repository.Empty);
        (await withMetadata.LookupObjectInfoAsync(id)).Status.Should().Be(GitObjectLookupStatus.Missing);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Opens_virtual_git_directories_with_shared_state_and_separate_worktree_heads(bool useRangeReads)
    {
        const string PackName = "pack-f0af0a07967292ae02df043ff4169bee06f6c143";
        const string CommitId = "14eb05f5beac67cdf2a229394baa626338a3d92e";
        var fixture = TestData.LoadTestDataFiles_2025_10_27();
        var looseBlob = MemoryObject(PackFile.ObjectType.Blob, "virtual loose blob"u8.ToArray());
        var indexPath = "shared/objects/pack/" + PackName + ".idx";
        var packPath = "shared/objects/pack/" + PackName + ".pack";

        var fileMap =
            new Dictionary<string, byte[]>
            {
                [packPath] = fixture[["objects", "pack", PackName + ".pack"]].ToArray(),
                [indexPath] = fixture[["objects", "pack", PackName + ".idx"]].ToArray(),
                ["shared/packed-refs"] = Encoding.UTF8.GetBytes($"{CommitId} refs/heads/main\n"),
                ["shared/shallow"] = Encoding.UTF8.GetBytes($"{CommitId}\n"),
                ["shared/config"] = "[remote \"origin\"]\n\tpromisor = true\n"u8.ToArray(),
                ["wt-a/HEAD"] = "ref: refs/heads/main\n"u8.ToArray(),
                ["wt-b/HEAD"] = Encoding.UTF8.GetBytes($"{looseBlob.SHA1base16}\n"),
                ["wt-a/refs/heads/main"] = Encoding.UTF8.GetBytes($"{looseBlob.SHA1base16}\n"),
                ["wt-a/refs/bisect/good"] = Encoding.UTF8.GetBytes($"{CommitId}\n")
            };

        IGitPathStorage files =
            useRangeReads
            ?
            new RangePackStorage(fileMap, packPath)
            :
            new MemoryGitPathStorage(fileMap);

        var alternate =
            new MemoryGitPathStorage(
                new Dictionary<string, byte[]>
                {
                    [looseBlob.SHA1base16[..2] + "/" + looseBlob.SHA1base16[2..]] =
                    Compress(
                        Encoding.ASCII.GetBytes($"blob {looseBlob.Size}\0").Concat(looseBlob.Data.ToArray()).ToArray())
                });

        var common = new GitDirectoryLocation(files, GitStoragePath.FromComponents("shared"));

        var state =
            new GitDirectoryState(new GitDirectoryLocation(files, GitStoragePath.FromComponents("wt-a")), common);

        var secondState =
            new GitDirectoryState(new GitDirectoryLocation(files, GitStoragePath.FromComponents("wt-b")), common);

        state.ResolveReference("HEAD").Should().Be(CommitId);
        secondState.ResolveReference("HEAD").Should().Be(looseBlob.SHA1base16);
        state.ResolveReference("refs/bisect/good").Should().Be(CommitId);
        secondState.ResolveReference("refs/bisect/good").Should().BeNull();
        secondState.ReadShallowCommitIds().Should().ContainSingle().Which.Should().Be(CommitId);
        Action lookupOutsideWorktree = () => state.ResolveReference("../shared/shallow");
        lookupOutsideWorktree.Should().Throw<ArgumentException>();

        using var repository =
            LocalGitRepository.OpenFromStorage(
                state,
                [
                new GitDirectoryLocation(files, GitStoragePath.FromComponents("shared", "objects")),
                new GitDirectoryLocation(alternate)
                ]);

        var reader = new GitObjectReader(repository);
        var commit = await reader.ReadCommitAsync(repository.ResolveHead()!);
        var file = await reader.LookupTreeEntryAsync(commit.Value!.TreeHash, ["README.md"u8.ToArray()]);
        file.Status.Should().Be(GitTreePathStatus.Found);

        (await reader.LookupObjectInfoAsync(file.LastEntry!.ObjectId)).Value!.Type.Should().Be(
            PackFile.ObjectType.Blob);

        (await reader.LookupObjectInfoAsync(looseBlob.SHA1base16)).Value!.Size.Should().Be(looseBlob.Size);
        var looseRead = await repository.LookupAvailableObjectAsync(looseBlob.SHA1base16);
        looseRead.Value!.Data.ToArray().Should().Equal(looseBlob.Data.ToArray());
        (await reader.ReadCommitAsync(new string('f', 40))).Status.Should().Be(GitObjectLookupStatus.MissingPromised);
    }

    [Fact]
    public async Task Traversal_prunes_before_loading_and_yields_lazy_blob_content()
    {
        using var temporary = new TemporaryRepository();
        var includedContent = "# Included"u8.ToArray();
        var includedId = WriteLooseObject(temporary.ObjectsDirectory, PackFile.ObjectType.Blob, includedContent);
        var missingTreeId = new string('a', 40);

        var rootTree =
            EncodeTree(
                ("40000", ".attachments", missingTreeId),
                ("100644", "Included.md", includedId));

        var rootTreeId = WriteLooseObject(temporary.ObjectsDirectory, PackFile.ObjectType.Tree, rootTree);
        var commitId = WriteCommit(temporary.ObjectsDirectory, rootTreeId);
        var diagnostics = new List<GitDiagnosticEvent>();

        using var repository =
            LocalGitRepository.Open(
                temporary.Path,
                new LocalRepositoryOptions { Diagnostics = diagnostics.Add });

        var files =
            repository.EnumerateTreeAsync(
                commitId,
                new TreeTraversalOptions
                {
                    SelectFile =
                    file =>
                    {
                        file.ObjectId.Should().Be(includedId);
                        file.Mode.Should().Be("100644");

                        return
                            file.Name.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                            ?
                            TreeFileSelection.Include
                            :
                            TreeFileSelection.Skip;
                    },
                    SelectSubtree =
                    subtree =>
                    {
                        subtree.ObjectId.Should().Be(missingTreeId);

                        return
                            subtree.Path.Contains(".attachments", StringComparer.OrdinalIgnoreCase)
                            ?
                            TreeSubtreeSelection.Skip
                            :
                            TreeSubtreeSelection.Descend;
                    }
                });

        await using var enumerator = files.GetAsyncEnumerator();
        (await enumerator.MoveNextAsync()).Should().BeTrue();
        var file = enumerator.Current;
        file.Path.Should().Equal("Included.md");

        diagnostics.Should().NotContain(
            diagnostic =>
            diagnostic.Kind == GitDiagnosticEventKind.ObjectDecompressed &&
            diagnostic.ObjectId == includedId);

        await using var content = await file.OpenContentAsync();
        using var copied = new MemoryStream();
        await content.CopyToAsync(copied);

        copied.ToArray().Should().Equal(includedContent);

        diagnostics.Should().Contain(
            diagnostic =>
            diagnostic.Kind == GitDiagnosticEventKind.SkippedSubtree &&
            diagnostic.ObjectId == missingTreeId);

        repository.LookupObject(missingTreeId).Status.Should().Be(GitObjectLookupStatus.Missing);
    }

    [Fact]
    public void Creates_typed_tree_selectors_from_path_predicates()
    {
        var options =
            TreeTraversalOptions.FromPathPredicates(
                shouldIncludeFile: path => path[^1].EndsWith(".md", StringComparison.Ordinal),
                shouldDescend: path => path[^1] is not ".attachments");

        var fileSelection =
            options.SelectFile!(
                new TreeTraversalFile(
                    ["guide", "readme.md"],
                    "readme.md",
                    new string('a', 40),
                    "100644"));

        var subtreeSelection =
            options.SelectSubtree!(
                new TreeTraversalSubtree(
                    [".attachments"],
                    ".attachments",
                    new string('b', 40)));

        fileSelection.Should().Be(TreeFileSelection.Include);
        subtreeSelection.Should().Be(TreeSubtreeSelection.Skip);

        var optionsWithLimit =
            new TreeTraversalOptions
            {
                SelectFile =
                TreeTraversalOptions.CreateFileSelector(
                    path => path[^1].EndsWith(".md", StringComparison.Ordinal)),
                MaximumTreeDepth = 1
            };

        optionsWithLimit.SelectFile(
            new TreeTraversalFile(
                ["readme.txt"],
                "readme.txt",
                new string('c', 40),
                "100644"))
            .Should()
            .Be(TreeFileSelection.Skip);
    }

    [Fact]
    public void Opens_linked_worktrees_and_resolves_shared_references()
    {
        using var temporary = new TemporaryRepository();
        var worktree = Path.Combine(temporary.RootDirectory, "worktree");

        var worktreeGitDirectory =
            Path.Combine(temporary.Path, "worktrees", "linked");

        Directory.CreateDirectory(worktree);
        Directory.CreateDirectory(worktreeGitDirectory);
        Directory.CreateDirectory(Path.Combine(temporary.Path, "refs", "heads"));
        File.WriteAllText(Path.Combine(worktree, ".git"), $"gitdir: {worktreeGitDirectory}");
        File.WriteAllText(Path.Combine(worktreeGitDirectory, "commondir"), "../..");
        File.WriteAllText(Path.Combine(worktreeGitDirectory, "HEAD"), "ref: refs/heads/main");
        var commitId = new string('b', 40);
        File.WriteAllText(Path.Combine(temporary.Path, "refs", "heads", "main"), commitId);

        using var repository = LocalGitRepository.Open(worktree);

        repository.GitDirectory.Should().Be(Path.GetFullPath(worktreeGitDirectory));
        repository.CommonGitDirectory.Should().Be(Path.GetFullPath(temporary.Path));
        repository.ResolveHead().Should().Be(commitId);
    }

    [Fact]
    public void Follows_recursive_alternate_object_directories()
    {
        using var primary = new TemporaryRepository();
        using var alternate = new TemporaryRepository();
        var content = "from alternate"u8.ToArray();
        var objectId = WriteLooseObject(alternate.ObjectsDirectory, PackFile.ObjectType.Blob, content);
        var infoDirectory = Path.Combine(primary.ObjectsDirectory, "info");
        Directory.CreateDirectory(infoDirectory);

        File.WriteAllText(
            Path.Combine(infoDirectory, "alternates"),
            alternate.ObjectsDirectory);

        using var repository = LocalGitRepository.Open(primary.Path);

        repository.ObjectDirectories.Should().Contain(alternate.ObjectsDirectory);
        repository.GetRequiredObject(objectId).Data.ToArray().Should().Equal(content);
    }

    [Fact]
    public async Task Reports_promised_objects_and_uses_only_caller_supplied_retrieval()
    {
        using var temporary = new TemporaryRepository();

        File.WriteAllText(
            Path.Combine(temporary.Path, "config"),
            """
            [extensions]
                partialClone = origin
            [remote "origin"]
                promisor = true
                partialclonefilter = blob:none
            """);

        var content = "provided"u8.ToArray();
        var objectId = ComputeObjectId(PackFile.ObjectType.Blob, content);
        using var localOnly = LocalGitRepository.Open(temporary.Path);
        var missing = localOnly.LookupObject(objectId);
        missing.Status.Should().Be(GitObjectLookupStatus.MissingPromised);
        missing.Error.Should().NotBeNull();
        missing.Error!.ObjectId.Should().Be(objectId);
        missing.Error.IsPromised.Should().BeTrue();
        missing.Error.PromisorRemotes.Should().Contain("origin");
        missing.Error.Context.RepositoryPath.Should().Be(temporary.Path);

        using var withProvider =
            LocalGitRepository.Open(
                temporary.Path,
                new LocalRepositoryOptions
                {
                    MissingObjectPolicy = MissingObjectPolicy.FetchMissing,
                    MissingObjectProvider =
                    (request, cancellationToken) =>
                    ValueTask.FromResult<GitObject?>(
                        new GitObject(
                            PackFile.ObjectType.Blob,
                            content.Length,
                            content,
                            request.ObjectId))
                });

        var provided = await withProvider.GetObjectAsync(objectId);
        provided.Should().NotBeNull();
        provided!.Data.ToArray().Should().Equal(content);
    }

    [Fact]
    public void Enforces_materialized_object_size_with_typed_context()
    {
        using var temporary = new TemporaryRepository();

        var objectId =
            WriteLooseObject(
                temporary.ObjectsDirectory,
                PackFile.ObjectType.Blob,
                "too large"u8.ToArray());

        using var repository =
            LocalGitRepository.Open(
                temporary.Path,
                new LocalRepositoryOptions { MaximumMaterializedObjectSize = 4 });

        var exception =
            ((Action)(() => repository.GetRequiredObject(objectId)))
            .Should()
            .Throw<GitObjectSizeLimitException>()
            .Which;

        exception.Context.ObjectId.Should().Be(objectId);
        exception.Context.ConfiguredLimit.Should().Be(4);
        exception.Context.ObservedValue.Should().Be(9);
    }

    [Fact]
    public async Task Honors_cancellation_before_traversal_or_provider_work()
    {
        using var temporary = new TemporaryRepository();
        var providerCalled = false;

        using var repository =
            LocalGitRepository.Open(
                temporary.Path,
                new LocalRepositoryOptions
                {
                    MissingObjectPolicy = MissingObjectPolicy.Custom,
                    MissingObjectProvider =
                    (_, _) =>
                    {
                        providerCalled = true;
                        return ValueTask.FromResult<GitObject?>(null);
                    }
                });

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Func<Task> action =
            async () =>
            {
                await repository.GetObjectAsync(
                    new string('c', 40),
                    cancellation.Token);
            };

        await action.Should().ThrowAsync<OperationCanceledException>();

        providerCalled.Should().BeFalse();
    }

    [Fact]
    public async Task Propagates_cancellation_during_missing_object_retrieval()
    {
        using var temporary = new TemporaryRepository();
        var providerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();

        using var repository =
            LocalGitRepository.Open(
                temporary.Path,
                new LocalRepositoryOptions
                {
                    MissingObjectPolicy = MissingObjectPolicy.Custom,
                    MissingObjectProvider =
                    async (_, cancellationToken) =>
                    {
                        providerStarted.SetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                        return null;
                    }
                });

        var lookup = repository.GetObjectAsync(new string('e', 40), cancellation.Token).AsTask();
        await providerStarted.Task;
        await cancellation.CancelAsync();

        Func<Task> action = async () => await lookup;
        await action.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void Synchronous_traversal_checks_cancellation_before_object_loading()
    {
        using var temporary = new TemporaryRepository();
        using var repository = LocalGitRepository.Open(temporary.Path);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Action action =
            () =>
            repository.EnumerateTree(
                new string('f', 40),
                cancellationToken: cancellation.Token)
            .GetEnumerator()
            .MoveNext();

        action.Should().Throw<OperationCanceledException>();
    }

    [Fact]
    public void Reference_resolution_does_not_open_unrelated_packs()
    {
        using var temporary = new TemporaryRepository();
        var commitId = new string('1', 40);
        var refsDirectory = Path.Combine(temporary.Path, "refs", "heads");
        Directory.CreateDirectory(refsDirectory);
        File.WriteAllText(Path.Combine(refsDirectory, "main"), commitId);
        File.WriteAllBytes(Path.Combine(temporary.PackDirectory, "unindexed.pack"), [1, 2, 3]);

        LoadFromLocalFiles.ResolveHead(temporary.Path).Should().Be(commitId);
    }

    [Fact]
    public void Opening_ignores_an_unindexed_pack()
    {
        using var temporary = new TemporaryRepository();

        File.WriteAllBytes(
            Path.Combine(temporary.PackDirectory, "unindexed.pack"),
            [1, 2, 3]);

        using var repository = LocalGitRepository.Open(temporary.Path);

        repository.ObjectIds.Should().BeEmpty();
    }

    [Fact]
    public void Opening_accepts_an_unindexed_standard_pack_like_git()
    {
        using var temporary = new TemporaryRepository();

        var packPath =
            Path.Combine(
                temporary.PackDirectory,
                "pack-02963ffee9e3587173a0338b4288014b7ecc26b1.pack");

        File.WriteAllBytes(packPath, [1, 2, 3]);

        var git =
            RunGit(
                temporary.RootDirectory,
                ["--git-dir", temporary.Path, "fsck", "--no-dangling"]);

        git.ExitCode.Should().Be(0, git.StandardError);

        using var repository = LocalGitRepository.Open(temporary.Path);

        repository.ObjectIds.Should().BeEmpty();
    }

    [Fact]
    public void Opening_rejects_an_index_for_a_different_pack_checksum()
    {
        using var temporary = new TemporaryRepository();
        var content = "checksum"u8.ToArray();
        var objectId = ComputeObjectId(PackFile.ObjectType.Blob, content);

        WritePack(
            temporary.PackDirectory,
            "pack-checksum",
            [EncodeRegularObject(PackFile.ObjectType.Blob, content)],
            [(objectId, 12)]);

        var packPath = Path.Combine(temporary.PackDirectory, "pack-checksum.pack");

        using (var pack = new FileStream(packPath, FileMode.Open, FileAccess.Write))
        {
            pack.Position = pack.Length - 1;
            pack.WriteByte(1);
        }

        var exception =
            ((Action)(() => LocalGitRepository.Open(temporary.Path)))
            .Should()
            .Throw<InvalidPackIndexException>()
            .Which;

        exception.Context.PackPath.Should().Be(packPath);
        exception.Message.Should().Contain("different pack checksum");
    }

    [Fact]
    public void Rejects_corrupt_index_bounds_with_index_context()
    {
        var index = BuildPackIndex([(new string('d', 40), 4_294_967_308)]);
        index[8 + 1024 + 20 + 4 + 3] = 1;
        RecomputeIndexChecksum(index);

        var exception =
            ((Action)(() => PackIndex.ParsePackIndexV2(index, "/repo/objects/pack/test.idx")))
            .Should()
            .Throw<InvalidPackIndexException>()
            .Which;

        exception.Context.IndexPath.Should().Be("/repo/objects/pack/test.idx");
        exception.Message.Should().Contain("inconsistent");
    }

    private static byte[] CreateDelta(byte[] baseContent, byte[] result)
    {
        var suffix = result.AsSpan(baseContent.Length).ToArray();

        return
            [
                checked((byte)baseContent.Length),
                checked((byte)result.Length),
                0x90,
                checked((byte)baseContent.Length),
                checked((byte)suffix.Length),
                .. suffix
            ];
    }

    private static byte[] EncodeRegularObject(
        PackFile.ObjectType objectType,
        byte[] content)
    {
        return [.. EncodePackObjectHeader(objectType, content.Length), .. Compress(content)];
    }

    private static byte[] EncodeOfsDelta(long distance, byte[] delta)
    {
        return
            [
                .. EncodePackObjectHeader(PackFile.ObjectType.OfsDelta, delta.Length),
                .. EncodeOfsDistance(distance),
                .. Compress(delta)
            ];
    }

    private static byte[] EncodeRefDelta(string baseObjectId, byte[] delta)
    {
        return
            [
                .. EncodePackObjectHeader(PackFile.ObjectType.RefDelta, delta.Length),
                .. Convert.FromHexString(baseObjectId),
                .. Compress(delta)
            ];
    }

    private static byte[] EncodePackObjectHeader(
        PackFile.ObjectType objectType,
        int size)
    {
        var bytes = new List<byte>();
        var remaining = size >> 4;
        var first = (byte)(((int)objectType << 4) | (size & 0x0F));

        if (remaining > 0)
            first |= 0x80;

        bytes.Add(first);

        while (remaining > 0)
        {
            var value = (byte)(remaining & 0x7F);
            remaining >>= 7;

            if (remaining > 0)
                value |= 0x80;

            bytes.Add(value);
        }

        return [.. bytes];
    }

    private static byte[] EncodeOfsDistance(long distance)
    {
        Span<byte> buffer = stackalloc byte[16];
        var index = buffer.Length;
        buffer[--index] = (byte)(distance & 0x7F);

        while ((distance >>= 7) > 0)
        {
            distance--;
            buffer[--index] = (byte)(0x80 | (distance & 0x7F));
        }

        return buffer[index..].ToArray();
    }

    private static byte[] Compress(ReadOnlySpan<byte> content)
    {
        using var output = new MemoryStream();

        using (var zlib = new ZLibStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
            zlib.Write(content);

        return output.ToArray();
    }

    private static void WritePack(
        string packDirectory,
        string name,
        IReadOnlyList<byte[]> objects,
        IReadOnlyList<(string ObjectId, long Offset)> entries)
    {
        var packPath = Path.Combine(packDirectory, name + ".pack");

        using (var pack = new FileStream(packPath, FileMode.CreateNew, FileAccess.Write))
        {
            WritePackHeader(pack, checked((uint)objects.Count));

            foreach (var packedObject in objects)
                pack.Write(packedObject);

            pack.Write(new byte[20]);
        }

        File.WriteAllBytes(
            Path.ChangeExtension(packPath, ".idx"),
            BuildPackIndex(entries));
    }

    private static void WritePackHeader(Stream stream, uint objectCount)
    {
        Span<byte> header = stackalloc byte[12];
        "PACK"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32BigEndian(header[4..8], 2);
        BinaryPrimitives.WriteUInt32BigEndian(header[8..12], objectCount);
        stream.Write(header);
    }

    private static byte[] BuildPackIndex(
        IReadOnlyList<(string ObjectId, long Offset)> entries)
    {
        var sorted = entries.OrderBy(entry => entry.ObjectId, StringComparer.Ordinal).ToArray();
        var largeOffsets = sorted.Where(entry => entry.Offset >= 0x80000000L).ToArray();

        var length =
            8 + 1024 + sorted.Length * 20 + sorted.Length * 4 + sorted.Length * 4 +
            largeOffsets.Length * 8 + 20 + 20;

        var data = new byte[length];
        var span = data.AsSpan();
        span[0] = 0xFF;
        span[1] = (byte)'t';
        span[2] = (byte)'O';
        span[3] = (byte)'c';
        BinaryPrimitives.WriteUInt32BigEndian(span[4..8], 2);
        var fanoutOffset = 8;

        for (var value = 0; value < 256; value++)
        {
            var count =
                sorted.Count(
                    entry => Convert.FromHexString(entry.ObjectId)[0] <= value);

            BinaryPrimitives.WriteUInt32BigEndian(
                span.Slice(fanoutOffset + value * 4, 4),
                checked((uint)count));
        }

        var shaOffset = fanoutOffset + 1024;
        var crcOffset = shaOffset + sorted.Length * 20;
        var offsetTableOffset = crcOffset + sorted.Length * 4;
        var largeOffsetTableOffset = offsetTableOffset + sorted.Length * 4;
        var nextLargeOffset = 0;

        for (var index = 0; index < sorted.Length; index++)
        {
            Convert.FromHexString(sorted[index].ObjectId)
                .CopyTo(span.Slice(shaOffset + index * 20, 20));

            if (sorted[index].Offset >= 0x80000000L)
            {
                BinaryPrimitives.WriteUInt32BigEndian(
                    span.Slice(offsetTableOffset + index * 4, 4),
                    0x80000000u | checked((uint)nextLargeOffset));

                BinaryPrimitives.WriteUInt64BigEndian(
                    span.Slice(largeOffsetTableOffset + nextLargeOffset * 8, 8),
                    checked((ulong)sorted[index].Offset));

                nextLargeOffset++;
            }
            else
            {
                BinaryPrimitives.WriteUInt32BigEndian(
                    span.Slice(offsetTableOffset + index * 4, 4),
                    checked((uint)sorted[index].Offset));
            }
        }

        RecomputeIndexChecksum(data);
        return data;
    }

    private static void RecomputeIndexChecksum(byte[] index)
    {
        SHA1.HashData(index.AsSpan()[..^20]).CopyTo(index.AsSpan()[^20..]);
    }

    private static string WriteLooseObject(
        string objectsDirectory,
        PackFile.ObjectType objectType,
        byte[] content)
    {
        var objectId = ComputeObjectId(objectType, content);
        var header = Encoding.ASCII.GetBytes($"{ObjectTypeName(objectType)} {content.Length}\0");
        var looseContent = new byte[header.Length + content.Length];
        header.CopyTo(looseContent, 0);
        content.CopyTo(looseContent, header.Length);
        var objectDirectory = Path.Combine(objectsDirectory, objectId[..2]);
        Directory.CreateDirectory(objectDirectory);

        File.WriteAllBytes(
            Path.Combine(objectDirectory, objectId[2..]),
            Compress(looseContent));

        return objectId;
    }

    private static string WriteCommit(string objectsDirectory, string treeId)
    {
        var content =
            Encoding.UTF8.GetBytes(
                $"tree {treeId}\n" +
                "author Test <test@example.com> 0 +0000\n" +
                "committer Test <test@example.com> 0 +0000\n\n" +
                "test\n");

        return WriteLooseObject(objectsDirectory, PackFile.ObjectType.Commit, content);
    }

    private static byte[] EncodeTree(
        params (string Mode, string Name, string ObjectId)[] entries)
    {
        using var output = new MemoryStream();

        foreach (var entry in entries.OrderBy(entry => entry.Name, StringComparer.Ordinal))
        {
            output.Write(Encoding.UTF8.GetBytes($"{entry.Mode} {entry.Name}\0"));
            output.Write(Convert.FromHexString(entry.ObjectId));
        }

        return output.ToArray();
    }

    private static string ComputeObjectId(
        PackFile.ObjectType objectType,
        byte[] content)
    {
        var header = Encoding.ASCII.GetBytes($"{ObjectTypeName(objectType)} {content.Length}\0");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        hash.AppendData(header);
        hash.AppendData(content);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static string ObjectTypeName(PackFile.ObjectType objectType)
    {
        return objectType.ToString().ToLowerInvariant();
    }

    private static (int ExitCode, string StandardError) RunGit(
        string workingDirectory,
        IReadOnlyList<string> arguments)
    {
        var startInfo =
            new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = workingDirectory,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process =
            Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start git process.");

        var standardError = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, standardError);
    }

    private static PackFile.PackObject MemoryObject(PackFile.ObjectType type, byte[] data) =>
        new(type, data.Length, data, ComputeObjectId(type, data));

    private sealed class PayloadOnlySource : IGitObjectSource
    {
        public ValueTask<GitObjectReadResult<GitObject>> LookupAvailableObjectAsync(
            string objectId,
            CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("Metadata requests must not read the payload.");
        }
    }

    private sealed class RangePackStorage(Dictionary<string, byte[]> files, string packPath) : IGitPathStorage
    {
        private readonly MemoryGitPathStorage _memory = new(files);

        public IEnumerable<GitPathStorageEntry> EnumerateEntries(GitStoragePath directoryPath) =>
            _memory.EnumerateEntries(directoryPath);

        private readonly GitStoragePath _packPath = GitStoragePath.Parse(packPath);

        private readonly byte[] _pack = files[packPath];

        public Stream? OpenRead(GitStoragePath path) =>
            path == _packPath ? new RangeStream(_pack) : _memory.OpenRead(path);

        private sealed class RangeStream(byte[] data) : MemoryStream, IGitRandomAccessRead
        {
            public override bool CanSeek => false;

            public override long Length => data.LongLength;

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public int ReadAt(long offset, Span<byte> destination)
            {
                var length = (int)Math.Min(destination.Length, Length - offset);
                data.AsSpan((int)offset, length).CopyTo(destination);
                return length;
            }
        }
    }

    private sealed class TemporaryRepository : IDisposable
    {
        public TemporaryRepository()
        {
            RootDirectory =
                System.IO.Path.Combine(
                    System.IO.Path.GetTempPath(),
                    "gitcore-local-tests-" + Guid.NewGuid().ToString("N"));

            Path = System.IO.Path.Combine(RootDirectory, "repository.git");
            ObjectsDirectory = System.IO.Path.Combine(Path, "objects");
            PackDirectory = System.IO.Path.Combine(ObjectsDirectory, "pack");
            Directory.CreateDirectory(PackDirectory);
            Directory.CreateDirectory(System.IO.Path.Combine(Path, "refs"));
            File.WriteAllText(System.IO.Path.Combine(Path, "HEAD"), "ref: refs/heads/main");
        }

        public string RootDirectory { get; }

        public string Path { get; }

        public string ObjectsDirectory { get; }

        public string PackDirectory { get; }

        public void Dispose()
        {
            if (Directory.Exists(RootDirectory))
                Directory.Delete(RootDirectory, recursive: true);
        }
    }
}
