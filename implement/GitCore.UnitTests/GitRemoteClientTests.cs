using AwesomeAssertions;
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace GitCore.UnitTests;

public class GitRemoteClientTests
{
    private static readonly Uri s_repositoryUri = new("https://example.com/repo.git");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpenSnapshot_falls_back_to_an_advertised_branch_without_replacing_the_pin(bool sideband)
    {
        var tree = new FixtureObject(PackFile.ObjectType.Tree, []);
        var pin = Commit(tree, "old pin");
        var tip = Commit(tree, "advertised tip", pin);

        var fixture =
            new SmartServer(
                tip,
                sideband ? "side-band-64k shallow" : "shallow",
                wants =>
                {
                    wants.Should().NotContain("filter");

                    if (wants.Contains($"want {pin.Id}", StringComparison.Ordinal))
                        return sideband ? Packet("\u0003not our ref\n") : Packet("ERR not our ref\n");

                    wants.Should().Contain($"want {tip.Id}").And.NotContain("deepen");
                    return PackResponse(sideband, [tip, pin, tree]);
                });

        using var http = new HttpClient(fixture);
        var snapshot = await new GitRemoteClient(http).OpenSnapshotAsync(Request(pin));
        snapshot.Source.CommitId.Should().Be(pin.Id);
        (await snapshot.Reader.ReadCommitAsync(pin.Id)).Value!.Message.Should().Be("old pin");
        fixture.Posts.Should().HaveCount(2);
    }

    [Fact]
    public async Task OpenSnapshot_reports_remote_rejection_when_a_pin_cannot_be_fetched()
    {
        var tree = new FixtureObject(PackFile.ObjectType.Tree, []);
        var pin = Commit(tree, "unreachable");
        var tip = Commit(tree, "tip");

        var fixture =
            new SmartServer(
                tip,
                "side-band-64k",
                wants =>
                wants.Contains($"want {pin.Id}", StringComparison.Ordinal)
                ?
                Packet("\u0003not our ref\n")
                :
                PackResponse(true, [tip, tree]));

        using var http = new HttpClient(fixture);
        var load = () => new GitRemoteClient(http).OpenSnapshotAsync(Request(pin));

        var error = (await load.Should().ThrowAsync<GitRemoteException>()).Which;
        error.Kind.Should().Be(GitRemoteErrorKind.ObjectUnavailable);
        error.Context.ObjectId.Should().Be(pin.Id);
        error.ServerMessage.Should().Be("not our ref");
    }

    [Fact]
    public async Task Snapshot_uses_filter_then_explicitly_expands_history_and_can_reopen_offline()
    {
        var blob = new FixtureObject(PackFile.ObjectType.Blob, "data"u8.ToArray());
        var tree = new FixtureObject(PackFile.ObjectType.Tree, Entry("100644", "file", blob));
        var parent = Commit(tree, "parent");
        var tip = Commit(tree, "tip", parent);

        var server =
            new SmartServer(
                tip,
                "filter shallow side-band-64k",
                wants =>
                {
                    if (wants.Contains($"want {blob.Id}", StringComparison.Ordinal))
                        return Packet("\u0003not our ref");

                    if (!wants.Contains("filter blob:none", StringComparison.Ordinal))
                        return PackResponse(true, [tip, tree, blob]);

                    return
                        wants.Contains("deepen 1", StringComparison.Ordinal)
                        ?
                        PackResponse(
                            true,
                            [tip, tree],
                            Packet($"shallow {tip.Id}\n").Concat("0000"u8.ToArray()).ToArray())
                        :
                        PackResponse(true, [tip, parent, tree]);
                });

        var cache = new ObjectCache();
        using var http = new HttpClient(server);
        var client = new GitRemoteClient(http, new GitRemoteOptions { Cache = cache });
        var initial = await client.OpenSnapshotAsync(Request(tip));

        initial.ShallowCommitIds.Should().Contain(tip.Id);
        (await initial.Reader.ReadCommitAsync(parent.Id)).Status.Should().Be(GitObjectLookupStatus.Missing);
        server.Posts.Should().HaveCount(1, "an inspection-only read must not trigger fetches");

        var expanded = await client.FetchHistoryAsync(initial);
        expanded.ShallowCommitIds.Should().BeEmpty();
        (await expanded.Reader.ReadCommitAsync(parent.Id)).Value!.ParentHashes.Should().BeEmpty();
        var contents = await client.FetchObjectsAsync(expanded, [blob.Id]);
        (await contents.LookupAvailableObjectAsync(blob.Id)).Value!.Data.ToArray().Should().Equal(blob.Data);

        using var noNetwork = new HttpClient(new NoNetwork());
        var offline = new GitRemoteClient(noNetwork, new GitRemoteOptions { Cache = cache, CacheOnly = true });
        var reopened = await offline.OpenSnapshotAsync(Request(tip));
        (await reopened.Reader.ReadCommitAsync(parent.Id)).Status.Should().Be(GitObjectLookupStatus.Found);
        (await reopened.LookupAvailableObjectAsync(blob.Id)).Status.Should().Be(GitObjectLookupStatus.Found);
        (await offline.FetchHistoryAsync(reopened)).Should().BeSameAs(reopened);

        var unresolved = () => offline.OpenSnapshotAsync(new GitSourceRequest(s_repositoryUri, new GitRevision.Head()));

        (await unresolved.Should().ThrowAsync<GitRemoteException>()).Which.Kind.Should().Be(
            GitRemoteErrorKind.OfflineRefUnavailable);
    }

    [Fact]
    public async Task Fetch_charges_decoded_bytes_before_materializing_the_pack_object()
    {
        var tree = new FixtureObject(PackFile.ObjectType.Tree, []);
        var tip = Commit(tree, "a message");
        using var http = new HttpClient(new SmartServer(tip, "", _ => PackResponse(false, [tip, tree])));
        var client = new GitRemoteClient(http, new GitRemoteOptions { MaximumObjectBytes = tip.Data.Length - 1 });
        var fetch = () => client.OpenSnapshotAsync(Request(tip));

        var error = (await fetch.Should().ThrowAsync<GitResourceLimitException>()).Which;
        error.Context.ConfiguredLimit.Should().Be(tip.Data.Length - 1);
        error.Context.ObservedValue.Should().Be(tip.Data.Length);
    }

    [Fact]
    public async Task OpenSnapshot_cancels_the_underlying_HTTP_operation()
    {
        using var cancellation = new CancellationTokenSource();
        var handler = new BlockingServer();
        using var http = new HttpClient(handler);
        var phases = new List<GitRemotePhase>();

        var client =
            new GitRemoteClient(http, new GitRemoteOptions { Progress = progress => phases.Add(progress.Phase) });

        var fetch =
            client.OpenSnapshotAsync(new GitSourceRequest(s_repositoryUri, new GitRevision.Head()), cancellation.Token);

        await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        phases.Should().Equal(GitRemotePhase.DiscoveringRefs);
        cancellation.Cancel();
        await ((Func<Task>)(() => fetch)).Should().ThrowAsync<OperationCanceledException>();
        handler.Cancelled.Should().BeTrue();
    }

    private static GitSourceRequest Request(FixtureObject pin) => new(s_repositoryUri, new GitRevision.Commit(pin.Id));

    private sealed record FixtureObject(PackFile.ObjectType Type, byte[] Data)
    {
        public string Id { get; } = GitObjects.ComputeObjectId(Type, Data);
    }

    private static FixtureObject Commit(FixtureObject tree, string message, params FixtureObject[] parents) =>
        new(
            PackFile.ObjectType.Commit,
            Encoding.UTF8.GetBytes(
                $"tree {tree.Id}\n" + string.Concat(parents.Select(parent => $"parent {parent.Id}\n")) +
                $"author Author <a@example.com> 0 +0130\ncommitter Committer <c@example.com> 0 -0200\n\n{message}\n"));

    private static byte[] Entry(string mode, string name, FixtureObject obj) =>
        [.. Encoding.UTF8.GetBytes($"{mode} {name}\0"), .. Convert.FromHexString(obj.Id)];

    private static byte[] PackResponse(bool sideband, FixtureObject[] objects, byte[]? prefix = null)
    {
        using var pack = new MemoryStream();
        pack.Write("PACK"u8);
        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(header, 2);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], objects.Length);
        pack.Write(header);

        foreach (var obj in objects)
        {
            var size = obj.Data.Length;
            var typeAndSize = ((int)obj.Type << 4) | (size & 15);
            size >>= 4;
            pack.WriteByte((byte)(typeAndSize | (size == 0 ? 0 : 128)));

            while (size != 0)
            {
                var part = size & 127;
                size >>= 7;
                pack.WriteByte((byte)(part | (size == 0 ? 0 : 128)));
            }

            if (obj.Data.Length == 0)
                pack.Write([0x78, 0x9c, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01]);

            else
            {
                using var compressed = new ZLibStream(pack, CompressionLevel.Fastest, leaveOpen: true);
                compressed.Write(obj.Data);
            }
        }

        pack.Write(SHA1.HashData(pack.GetBuffer().AsSpan(0, (int)pack.Length)));
        var bytes = pack.ToArray();
        return [.. prefix ?? [], .. Packet("NAK\n"), .. sideband ? [.. Packet([1, .. bytes]), .. "0000"u8] : bytes];
    }

    private static byte[] Packet(string message) => Packet(Encoding.UTF8.GetBytes(message));

    private static byte[] Packet(byte[] body) => [.. Encoding.ASCII.GetBytes($"{body.Length + 4:x4}"), .. body];

    private sealed class SmartServer(FixtureObject head, string capabilities, Func<string, byte[]> post) : HttpMessageHandler
    {
        public List<string> Posts { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
            {
                return
                    new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content =
                        new ByteArrayContent(
                            [
                                .. Packet("# service=git-upload-pack\n"), .. "0000"u8,
                                .. Packet($"{head.Id} HEAD\0symref=HEAD:refs/heads/main {capabilities}\n"),
                                .. Packet($"{head.Id} refs/heads/main\n"), .. "0000"u8
                            ])
                    };
            }

            var wants = await request.Content!.ReadAsStringAsync(cancellationToken);
            Posts.Add(wants);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(post(wants)) };
        }
    }

    private sealed class ObjectCache : IGitSnapshotCache
    {
        private readonly ConcurrentDictionary<string, GitObject> _objects = new(StringComparer.Ordinal);

        public ValueTask<GitObjectReadResult<GitObject>> LookupAvailableObjectAsync(
            string id,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(
                _objects.TryGetValue(id, out var value)
                ?
                new GitObjectReadResult<GitObject>(id, GitObjectLookupStatus.Found, value, null)
                :
                new GitObjectReadResult<GitObject>(id, GitObjectLookupStatus.Missing, null, null));

        public ValueTask StoreAsync(GitObject value, CancellationToken cancellationToken = default)
        {
            _objects[value.ObjectId] = value;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class NoNetwork : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Cache-only mode attempted HTTP.");
    }

    private sealed class BlockingServer : HttpMessageHandler
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Cancelled { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Entered.SetResult();

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("Expected the request to be cancelled.");
            }
            finally
            {
                Cancelled = cancellationToken.IsCancellationRequested;
            }
        }
    }
}
