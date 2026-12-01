using AwesomeAssertions;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace GitCore.UnitTests;

public class GitStoragePathTests
{
    [Fact]
    public void Compares_and_hashes_paths_by_ordinal_components()
    {
        var input = new[] { "a", "file" };
        var file = GitStoragePath.FromComponents(input);
        input[0] = "changed";
        var sameFile = GitStoragePath.Parse("a/file");
        var caseVariant = GitStoragePath.FromComponents("a", "File");
        var parent = GitStoragePath.FromComponents("a");
        var differentPrefix = GitStoragePath.FromComponents("a-");

        (file == sameFile).Should().BeTrue();
        (file != caseVariant).Should().BeTrue();
        new Dictionary<GitStoragePath, int> { [file] = 3 }[sameFile].Should().Be(3);
        GitStoragePath.FromComponents("\u00e9").Should().NotBe(GitStoragePath.FromComponents("e\u0301"));
        file.Parent.Should().Be(parent);
        parent.IsAncestorOf(file).Should().BeTrue();
        parent.IsAncestorOf(parent).Should().BeFalse();
        parent.IsAncestorOf(differentPrefix).Should().BeFalse();

        new[]
        {
            differentPrefix,
            file,
            parent,
            caseVariant
        }.Order().Should().Equal(parent, caseVariant, file, differentPrefix);
    }

    [Fact]
    public void Reuses_the_root_and_standard_git_paths()
    {
        GitStoragePath.Parse("").Should().BeSameAs(GitStoragePath.Root);
        GitStoragePath.FromComponents().Should().BeSameAs(GitStoragePath.Root);
        GitStoragePath.Root.Parent.Should().BeNull();

        foreach (var path in new[]
        {
            GitStoragePath.Head, GitStoragePath.Objects, GitStoragePath.Pack, GitStoragePath.PackedRefs,
            GitStoragePath.Shallow, GitStoragePath.Config, GitStoragePath.WorktreeConfig
        })
        {
            GitStoragePath.Parse(path.ToSlashSeparatedKey()).Should().BeSameAs(path);
            GitStoragePath.FromComponents(path.Components[0]).Should().BeSameAs(path);
            GitStoragePath.Root.Append(path.Components[0]).Should().BeSameAs(path);
            path.Append("child").Parent.Should().BeSameAs(path);
            path.Append(GitStoragePath.Root).Should().BeSameAs(path);
        }
    }

    [Theory]
    [InlineData("/rooted")]
    [InlineData("a//b")]
    [InlineData("a/")]
    [InlineData("a/./b")]
    [InlineData("a/../b")]
    [InlineData("a/\0b")]
    public void Rejects_ambiguous_slash_separated_storage_keys(string key)
    {
        Action parse = () => GitStoragePath.Parse(key);
        parse.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Keeps_backslashes_literal_in_virtual_store_components()
    {
        var file = GitStoragePath.FromComponents(@"one\two", "leaf");

        var store =
            new MemoryGitPathStorage(
                new Dictionary<GitStoragePath, byte[]>
                {
                    [file] = [42],
                    [GitStoragePath.FromComponents("one", "two", "leaf")] = [84]
                });

        using var contents = store.OpenRead(GitStoragePath.Parse(@"one\two/leaf"));
        contents!.ReadByte().Should().Be(42);

        store.EnumerateEntries(file.Parent!).Should().ContainSingle()
            .Which.Should().Be(new GitPathStorageEntry("leaf", IsDirectory: false));

        file.ToSlashSeparatedKey().Should().Be(@"one\two/leaf");
    }
}
