using GitOpsRelay.Providers.GitHub;

namespace GitOpsRelay.Providers.Tests;

public sealed class GitHubWebhookSignatureTests
{
    // Published GitHub webhook validation test vector; not a deployment credential.
    private const string Signature = "sha256=757107ea0eb2509fc211221cce984b8a37570b6d7586c22c46f4379c8b043e17";

    [Fact]
    public void RequiresExactSignedBytesAndTheConfiguredSecret()
    {
        Assert.True(GitHubWebhookSignature.Verify("It's a Secret to Everybody"u8, "Hello, World!"u8, Signature));
        Assert.False(GitHubWebhookSignature.Verify("It's a Secret to Everybody"u8, "Hello, World!\n"u8, Signature));
        Assert.False(GitHubWebhookSignature.Verify("different"u8, "Hello, World!"u8, Signature));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("sha1=wrong")]
    [InlineData("sha256=too-short")]
    public void RejectsMissingAndMalformedHeaders(string? signature) =>
        Assert.False(GitHubWebhookSignature.Verify("test"u8, "{}"u8, signature));
}
