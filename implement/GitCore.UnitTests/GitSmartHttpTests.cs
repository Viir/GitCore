using AwesomeAssertions;
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace GitCore.UnitTests;

public class GitSmartHttpTests
{
    private const string RepositoryUrl = "https://github.com/example/repo";

    private const string HeadCommit = "0123456789abcdef0123456789abcdef01234567";

    private const string OtherCommit = "abcdef0123456789abcdef0123456789abcdef01";

    [Theory]
    [InlineData("https://github.com/example/repo/blob/", "https://github.com/example/repo.git", "https://github.com/example/repo/blob/")]
    [InlineData("https://gitlab.com/group/sub/repo/-/blob/", "https://gitlab.com/group/sub/repo.git", "https://gitlab.com/group/sub/repo/-/blob/")]
    [InlineData("https://gitlab.com/group/sub/repo/blob/", "https://gitlab.com/group/sub/repo.git", "https://gitlab.com/group/sub/repo/-/blob/")]
    public async Task Resolve_pinned_browse_blob_preserves_raw_path_without_HTTP(
        string prefix,
        string clone,
        string expectedPrefix)
    {
        var handler = new AdvertisementHandler("");
        using var http = new HttpClient(handler);
        var request = GitSourceRequest.ParseBrowseUrl(prefix + HeadCommit + "/src/%25FF-%FF");
        var source = await new GitRemoteClient(http).ResolveAsync(request);

        source.Request.RepositoryUri.AbsoluteUri.Should().Be(clone);
        source.Request.Kind.Should().Be(GitSourceKind.Blob);
        source.CommitId.Should().Be(HeadCommit);
        source.Path[1].Should().Equal([.. "%FF-"u8, (byte)0xff]);
        source.PinnedBrowseUri!.AbsoluteUri.Should().Be(expectedPrefix + HeadCommit + "/src/%25FF-%FF");
        handler.RequestCount.Should().Be(0);
    }

    [Fact]
    public async Task Resolve_repository_root_uses_advertised_head_and_not_the_symbolic_target_id()
    {
        var handler =
            new AdvertisementHandler(
                Packet($"{HeadCommit} HEAD\0symref=HEAD:refs/heads/main\n") +
                Packet($"{OtherCommit} refs/heads/main\n"));

        using var http = new HttpClient(handler);
        var source = await new GitRemoteClient(http).ResolveAsync(GitSourceRequest.ParseBrowseUrl(RepositoryUrl));

        source.CommitId.Should().Be(HeadCommit);
        source.ReferenceName.Should().Be("HEAD");
        source.SymbolicTarget.Should().Be("refs/heads/main");
        source.Path.Should().BeEmpty();
        handler.RequestCount.Should().Be(1);
    }

    [Fact]
    public async Task Resolve_requires_an_explicit_split_when_two_branches_match_a_browse_url()
    {
        using var http =
            new HttpClient(
                new AdvertisementHandler(
                    Packet($"{OtherCommit} refs/heads/release\n") + Packet($"{HeadCommit} refs/heads/release/v1\n")));

        var client = new GitRemoteClient(http);

        var resolve =
            () => client.ResolveAsync(GitSourceRequest.ParseBrowseUrl(RepositoryUrl + "/tree/release/v1/src"));

        var failure = await resolve.Should().ThrowAsync<GitRemoteException>();
        failure.Which.Kind.Should().Be(GitRemoteErrorKind.AmbiguousRevision);

        var source =
            await client.ResolveAsync(GitSourceRequest.ParseBrowseUrl(RepositoryUrl + "/tree/release%2Fv1/src"));

        source.CommitId.Should().Be(HeadCommit);
        source.ReferenceName.Should().Be("refs/heads/release/v1");
        source.Path.Single().Should().Equal("src"u8.ToArray());
    }

    [Theory]
    [InlineData("https://user:password@github.com/example/repo")]
    [InlineData("https://github.com/example/repo?token=secret")]
    [InlineData("https://github.com/example/repo/tree/main/%2e%2e/src")]
    public void Parse_browse_url_rejects_credentials_unsupported_queries_and_dot_segments(string url)
    {
        var parse = () => GitSourceRequest.ParseBrowseUrl(url);
        parse.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FetchBranchCommitShaAsync_requires_the_exact_branch_name(bool advertiseMain)
    {
        var refs = Packet($"{OtherCommit} refs/heads/main-more\0side-band-64k\n");

        if (advertiseMain)
            refs += Packet($"{HeadCommit} refs/heads/main");

        using var client = new HttpClient(new AdvertisementHandler(refs));

        var resolve =
            () => GitSmartHttp.FetchBranchCommitShaAsync("https://github.com", "example", "repo", "main", client);

        if (advertiseMain)
            (await resolve()).Should().Be(HeadCommit);

        else
            await resolve.Should().ThrowAsync<InvalidOperationException>().WithMessage("Branch main not found*");
    }

    [Theory]
    [InlineData(RepositoryUrl)]
    [InlineData(RepositoryUrl + ".git/")]
    public async Task FetchRemoteHeadAsync_returns_branch_and_exact_head_commit_in_one_request(string url)
    {
        const string branch = "release/caf\u00e9";

        var handler =
            new AdvertisementHandler(
                Packet($"{HeadCommit} HEAD\0side-band-64k symref=HEAD:refs/heads/{branch}") +
                Packet($"{OtherCommit} refs/heads/{branch}\n"));

        using var client = new HttpClient(handler);

        var head = await GitSmartHttp.FetchRemoteHeadAsync(url, client);

        head.BranchName.Should().Be(branch);
        head.TargetRef.Should().Be($"refs/heads/{branch}");
        head.CommitSha.Should().Be(HeadCommit);
        handler.RequestCount.Should().Be(1);
        handler.RequestUri.Should().Be(new Uri(RepositoryUrl + ".git/info/refs?service=git-upload-pack"));
    }

    [Fact]
    public async Task FetchRemoteHeadAsync_does_not_infer_branch_without_a_symbolic_target()
    {
        using var client =
            new HttpClient(
                new AdvertisementHandler(
                    Packet($"{HeadCommit} HEAD\0side-band-64k\n") +
                    Packet($"{HeadCommit} refs/heads/main\n")));

        var head = await GitSmartHttp.FetchRemoteHeadAsync(RepositoryUrl, client);

        head.BranchName.Should().BeNull();
        head.TargetRef.Should().BeNull();
        head.CommitSha.Should().Be(HeadCommit);
        (await GitSmartHttp.FetchSymbolicRefTargetAsync(RepositoryUrl, "HEAD", client)).Should().Be("HEAD");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FetchRemoteHeadAsync_reports_no_commit_when_head_is_not_advertised(bool advertiseTarget)
    {
        var capabilities =
            advertiseTarget
            ?
            Packet($"{new string('0', 40)} capabilities^{{}}\0symref=HEAD:refs/heads/trunk\n")
            :
            "";

        using var client = new HttpClient(new AdvertisementHandler(capabilities));

        var head = await GitSmartHttp.FetchRemoteHeadAsync(RepositoryUrl, client);

        head.BranchName.Should().Be(advertiseTarget ? "trunk" : null);
        head.CommitSha.Should().BeNull();
    }

    [Theory]
    [InlineData("fffftruncated", "Invalid pkt-line")]
    [InlineData("000d123 HEAD\n", "Invalid object ID")]
    public async Task FetchRemoteHeadAsync_rejects_malformed_advertisements(string refs, string message)
    {
        using var client = new HttpClient(new AdvertisementHandler(refs));

        var action = () => GitSmartHttp.FetchRemoteHeadAsync(RepositoryUrl, client);

        (await action.Should().ThrowAsync<InvalidDataException>()).Which.Message.Should().StartWith(message);
    }

    private static string Packet(string payload) => $"{Encoding.UTF8.GetByteCount(payload) + 4:x4}{payload}";

    private sealed class AdvertisementHandler(string refs) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        public Uri? RequestUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            request.Method.Should().Be(HttpMethod.Get);
            RequestCount++;
            RequestUri = request.RequestUri;

            return
                Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content =
                        new StringContent(
                            Packet("# service=git-upload-pack\n") + "0000" + refs + "0000",
                            Encoding.UTF8,
                            "application/x-git-upload-pack-advertisement")
                    });
        }
    }
}
