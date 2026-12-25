using AwesomeAssertions;
using System;
using System.IO;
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
