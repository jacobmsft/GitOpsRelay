namespace GitOpsRelay.Core.Polling;

/// <summary>
/// Polls each named cycle once. A failure in one cycle does not stop the others;
/// all failures are reported together after every cycle has run.
/// </summary>
public sealed class CompositePollCycle(IReadOnlyList<(string Name, IPollCycle Cycle)> cycles) : IPollCycle
{
    public async ValueTask RunOnceAsync(CancellationToken cancellationToken)
    {
        List<Exception>? failures = null;
        foreach (var (name, cycle) in cycles)
        {
            try
            {
                await cycle.RunOnceAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                (failures ??= []).Add(new InvalidOperationException($"Polling {name} failed.", exception));
            }
        }

        if (failures is not null)
        {
            throw new AggregateException("One or more repositories failed to poll.", failures);
        }
    }
}
