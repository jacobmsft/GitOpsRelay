using GitOpsRelay.Contracts;
using GitOpsRelay.Core.Normalization;

namespace GitOpsRelay.IntegrationTests;

/// <summary>Sample signals shared by the queue and worker tests.</summary>
internal static class TestSignals
{
    /// <summary>A push moving main from <see cref="TestData.Sha1"/> to <see cref="TestData.Sha1Next"/>. Each call has a new ID.</summary>
    public static GitSignal MainPush() => Assert.Single(new GitSignalNormalizer().CreateRefTransitionSignals(
        TestData.Repository(), TestData.Ingestion(), "refs/heads/main", "branch", TestData.Sha1, TestData.Sha1Next));
}
