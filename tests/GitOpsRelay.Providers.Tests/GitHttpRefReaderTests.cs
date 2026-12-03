using System.Net;
using System.Net.Http.Headers;
using System.Text;
using GitOpsRelay.Polling.Git;

namespace GitOpsRelay.Providers.Tests;

public sealed class GitHttpRefReaderTests
{
    private const string Start = "001e# service=git-upload-pack\n0000";
    private const string Type = "application/x-git-upload-pack-advertisement";
    private static readonly string A = new('a', 40);
    private static readonly string B = new('b', 40);

    [Fact]
    public async Task ReadsBranchUnpeeledTagAndDefaultBranchFromSmartHttpDiscovery()
    {
        var body = Start + Packet($"{A} HEAD\0multi_ack symref=HEAD:refs/heads/main\n")
            + Packet($"{A} refs/heads/main\n") + Packet($"{B} refs/tags/v1\n")
            + Packet($"{A} refs/tags/v1^{{}}\n") + "0000";
        using var client = Client(body);
        var remote = await new GitHttpRefReader(client).ReadAsync("https://example.invalid/repo.git/");
        Assert.Equal(2, remote.Refs.Count);
        Assert.Equal(A, remote.Refs["refs/heads/main"]);
        Assert.Equal(B, remote.Refs["refs/tags/v1"]);
        Assert.Equal("refs/heads/main", remote.DefaultBranch);
    }

    [Fact]
    public async Task EmptyRepoIsDistinctFromTruncatedOrNonGitResponses()
    {
        using var empty = Client(Start + "0000");
        var none = await new GitHttpRefReader(empty).ReadAsync("https://example.invalid/repo.git");
        Assert.Empty(none.Refs);
        Assert.Null(none.DefaultBranch);
        using var truncated = Client(Start + Packet($"{A} refs/heads/main\n"));
        await Assert.ThrowsAsync<EndOfStreamException>(() => new GitHttpRefReader(truncated).ReadAsync("https://example.invalid/repo.git"));
        using var html = Client("", "text/html");
        await Assert.ThrowsAsync<InvalidDataException>(() => new GitHttpRefReader(html).ReadAsync("https://example.invalid/repo.git"));
        using var denied = Client("", status: HttpStatusCode.Forbidden);
        await Assert.ThrowsAsync<HttpRequestException>(() => new GitHttpRefReader(denied).ReadAsync("https://example.invalid/repo.git"));
    }

    private static string Packet(string text) => $"{Encoding.UTF8.GetByteCount(text) + 4:x4}{text}";

    private static HttpClient Client(string body, string type = Type, HttpStatusCode status = HttpStatusCode.OK)
        => new(new Handler(body, type, status));

    private sealed class Handler(string body, string type, HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://example.invalid/repo.git/info/refs?service=git-upload-pack", request.RequestUri!.AbsoluteUri);
            var content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
            content.Headers.ContentType = new MediaTypeHeaderValue(type);
            return Task.FromResult(new HttpResponseMessage(status) { Content = content });
        }
    }
}
