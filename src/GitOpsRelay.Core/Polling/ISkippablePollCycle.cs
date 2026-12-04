namespace GitOpsRelay.Core.Polling;

/// <summary>
/// A poll cycle that can say whether it polled. It may skip a run, for example while another relay instance holds
/// the repository's poll lease, and the quiet schedule records a check only when the cycle actually polled.
/// </summary>
public interface ISkippablePollCycle : IPollCycle
{
    /// <summary>Polls once and returns true, or returns false without polling.</summary>
    ValueTask<bool> TryRunOnceAsync(CancellationToken cancellationToken);
}
