using AwesomeAssertions;
using System;
using System.Globalization;
using System.Linq;
using Xunit;

namespace GitCore.UnitTests;

public class ParsePackFileTests
{
    [Fact]
    public void Pack_object_ids_and_index_bytes_match_git_under_Turkish_culture()
    {
        var files = TestData.LoadTestDataFiles_2025_10_27();
        const string PackName = "pack-f0af0a07967292ae02df043ff4169bee06f6c143";
        var pack = files[["objects", "pack", PackName + ".pack"]];
        var index = files[["objects", "pack", PackName + ".idx"]];
        var entries = PackIndex.ParsePackIndexV2(index);
        var expectedIds = entries.Select(entry => entry.SHA1base16).ToArray();
        var originalCulture = CultureInfo.CurrentCulture;

        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");

            PackFile.ParseAllObjectsDirectly(pack)
                .Select(obj => obj.SHA1base16).Should().BeEquivalentTo(expectedIds);

            PackFile.ParseAllObjects(pack, entries)
                .Select(obj => obj.SHA1base16).Should().BeEquivalentTo(expectedIds);

            PackIndex.GeneratePackIndexV2(pack).IndexData.Span.SequenceEqual(index.Span).Should().BeTrue();
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public void Parse_pack_index_v2_with_multiple_large_offsets()
    {
        var indexData = TestData.LoadPackIndexV2LargeOffsets();

        var indexEntries = PackIndex.ParsePackIndexV2(indexData);

        indexEntries.Should().HaveCount(6);

        indexEntries.Should().Contain(
            entry =>
            entry.SHA1base16 == "14eb05f5beac67cdf2a229394baa626338a3d92e" &&
            entry.Offset == 4_294_967_308);

        indexEntries.Should().Contain(
            entry =>
            entry.SHA1base16 == "565ed90978eb8a077e87ebaf583a9efd74afdeb1" &&
            entry.Offset == 8_589_937_183);

        indexEntries.Should().Contain(
            entry =>
            entry.SHA1base16 == "8ba2247ab0a7fca6750be46db85f80344ae0df44" &&
            entry.Offset == 12_884_902_052);

        indexEntries.Should().Contain(
            entry =>
            entry.SHA1base16 == "f1d9a5bbe103d120903d51a0c3f615ec8135c4ce" &&
            entry.Offset == 318);
    }

    [Fact]
    public void Parse_pack_files_2025_10_27()
    {
        var filesFromClone = TestData.LoadTestDataFiles_2025_10_27();

        filesFromClone.Should().ContainKey(["objects", "pack", "pack-f0af0a07967292ae02df043ff4169bee06f6c143.pack"]);

        var packFileData =
            filesFromClone[["objects", "pack", "pack-f0af0a07967292ae02df043ff4169bee06f6c143.pack"]];

        // Parse pack file header
        var header = PackFile.ParsePackFileHeader(packFileData);

        // Verify pack file version
        header.Version.Should().Be(2u, "Pack file should use version 2 format");

        // Verify number of objects in pack file
        header.ObjectCount.Should().Be(6u, "Pack file should contain 6 objects");

        // Verify pack file checksum
        PackFile.VerifyPackFileChecksum(packFileData).Should().BeTrue("Pack file checksum should be valid");
    }

    [Fact]
    public void Parse_pack_file_objects_and_get_file_from_commit()
    {
        var filesFromClone = TestData.LoadTestDataFiles_2025_10_27();

        var packFileData =
            filesFromClone[["objects", "pack", "pack-f0af0a07967292ae02df043ff4169bee06f6c143.pack"]];

        var idxFileData =
            filesFromClone[["objects", "pack", "pack-f0af0a07967292ae02df043ff4169bee06f6c143.idx"]];

        // Parse the index file
        var indexEntries = PackIndex.ParsePackIndexV2(idxFileData);
        indexEntries.Count.Should().Be(6, "Index should contain 6 entries");

        // Parse all objects from pack file using the index
        var objects = PackFile.ParseAllObjects(packFileData, indexEntries);

        // Verify we got all 6 objects
        objects.Count.Should().Be(6, "Pack file should contain 6 objects");

        // Create a dictionary for easy lookup
        var objectsBySHA1 = PackFile.GetObjectsBySHA1(objects);

        // Get README.md from the commit
        var commitSHA1 = "14eb05f5beac67cdf2a229394baa626338a3d92e";
        var readmeContent = GitObjects.GetFileFromCommit(commitSHA1, "README.md", objectsBySHA1);

        // Verify the SHA256 hash of the README.md content
        var sha256 = System.Security.Cryptography.SHA256.HashData(readmeContent.Span);
        var sha256Hex = Convert.ToHexStringLower(sha256);

        sha256Hex.Should().Be(
            "3ac5bef607354b0b2b30ad140d34a4f393d12bfd375f9a8b881bb2b361cb21c7",
            "README.md content should match expected SHA256 hash");
    }

    [Fact]
    public void Generate_idx_and_rev_files_from_pack_file()
    {
        var filesFromClone = TestData.LoadTestDataFiles_2025_10_27();

        var packFileData =
            filesFromClone[["objects", "pack", "pack-f0af0a07967292ae02df043ff4169bee06f6c143.pack"]];

        var expectedIdxFileData =
            filesFromClone[["objects", "pack", "pack-f0af0a07967292ae02df043ff4169bee06f6c143.idx"]];

        var expectedRevFileData =
            filesFromClone[["objects", "pack", "pack-f0af0a07967292ae02df043ff4169bee06f6c143.rev"]];

        // Generate idx and rev files from pack file
        var result = PackIndex.GeneratePackIndexV2(packFileData);

        // Verify the generated idx file matches the expected one
        result.IndexData.Length.Should().Be(
            expectedIdxFileData.Length,
            "Generated .idx file should have the same size");

        result.IndexData.Span.SequenceEqual(expectedIdxFileData.Span).Should().BeTrue(
            "Generated .idx file should match expected content");

        // Verify the generated rev file matches the expected one
        result.ReverseIndexData.Length.Should().Be(
            expectedRevFileData.Length,
            "Generated .rev file should have the same size");

        result.ReverseIndexData.Span.SequenceEqual(expectedRevFileData.Span).Should().BeTrue(
            "Generated .rev file should match expected content");
    }

    [Fact]
    public void ParseAllObjectsDirectly_produces_same_results_as_index_based_parsing()
    {
        var filesFromClone = TestData.LoadTestDataFiles_2025_10_27();

        var packFileData =
            filesFromClone[["objects", "pack", "pack-f0af0a07967292ae02df043ff4169bee06f6c143.pack"]];

        var idxFileData =
            filesFromClone[["objects", "pack", "pack-f0af0a07967292ae02df043ff4169bee06f6c143.idx"]];

        // Parse using the old method (index-based)
        var indexEntries = PackIndex.ParsePackIndexV2(idxFileData);
        var objectsFromIndexBased = PackFile.ParseAllObjects(packFileData, indexEntries);

        // Parse using the new method (direct)
        var objectsFromDirect = PackFile.ParseAllObjectsDirectly(packFileData);

        // Verify we got the same number of objects
        objectsFromDirect.Count.Should().Be(
            objectsFromIndexBased.Count,
            "Direct parsing should produce the same number of objects as index-based parsing");

        // Create dictionaries for comparison
        var objectsFromIndexBasedDict = PackFile.GetObjectsBySHA1(objectsFromIndexBased);
        var objectsFromDirectDict = PackFile.GetObjectsBySHA1(objectsFromDirect);

        // Verify all objects have the same SHA1 keys
        objectsFromDirectDict.Keys.Should().BeEquivalentTo(
            objectsFromIndexBasedDict.Keys,
            "Direct parsing should produce objects with the same SHA1 hashes");

        // Verify each object has the same type and data
        foreach (var (sha1, directObj) in objectsFromDirectDict)
        {
            var indexBasedObj = objectsFromIndexBasedDict[sha1];

            directObj.Type.Should().Be(
                indexBasedObj.Type,
                $"Object {sha1} should have the same type in both parsing methods");

            directObj.Size.Should().Be(
                indexBasedObj.Size,
                $"Object {sha1} should have the same size in both parsing methods");

            directObj.Data.Span.SequenceEqual(indexBasedObj.Data.Span).Should().BeTrue(
                $"Object {sha1} should have the same data in both parsing methods");
        }
    }
}
