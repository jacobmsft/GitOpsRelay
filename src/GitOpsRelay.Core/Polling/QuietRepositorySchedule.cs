using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using GitOpsRelay.Core.State;

namespace GitOpsRelay.Core.Polling;

/// <summary>
/// Chooses which repositories a round checks so quiet ones are checked about once per quiet interval instead of
/// every round. Each repository has one slot per quiet interval, at a time taken from a hash of its ID, so slots
/// spread evenly and every process agrees on them. A repository is due every round while it changed within the
/// busy window, and otherwise when no successful check has been recorded since its latest slot. Checks are recorded
/// in storage, so a failed check stays due for the next round, and slots missed while the relay was stopped or
/// between <c>--poll-once</c> runs are caught up by the next round.
/// </summary>
public sealed class QuietRepositorySchedule(
    IRepositoryActivity activity,
    TimeSpan quietInterval,
    TimeSpan busyWindow,
    TimeProvider clock)
{
    public async ValueTask<IReadOnlyList<ScheduledRepository>> SelectDueAsync(
        IReadOnlyList<ScheduledRepository> repositories, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var recent = await activity.ReadAsync(now - busyWindow, cancellationToken).ConfigureAwait(false);
        var due = new List<ScheduledRepository>();
        foreach (var repository in repositories)
        {
            var id = repository.RepositoryId;
            if (!recent.LastChecked.TryGetValue(id, out var lastChecked) || lastChecked < LatestSlot(id, now))
                due.Add(repository with { Cycle = new RecordedCheck(repository.Cycle, activity, id, now) });
            else if (recent.Changed.Contains(id))
                due.Add(repository);
        }
        return due;
    }

    // A repository's slots are its offset after the Unix epoch plus any whole number of quiet intervals.
    private DateTimeOffset LatestSlot(string repositoryId, DateTimeOffset now)
    {
        var period = quietInterval.Ticks;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(repositoryId));
        var offset = (long)(BinaryPrimitives.ReadUInt64BigEndian(hash) % (ulong)period);
        var sinceSlot = (((now - DateTimeOffset.UnixEpoch).Ticks - offset) % period + period) % period;
        return now - TimeSpan.FromTicks(sinceSlot);
    }

    // Records the check only once this process polled successfully, so a failed check leaves the repository due,
    // and so does one skipped while another relay instance polls it, in case that poll fails.
    private sealed class RecordedCheck(IPollCycle inner, IRepositoryActivity activity, string repositoryId,
        DateTimeOffset dueAt) : IPollCycle
    {
        public async ValueTask RunOnceAsync(CancellationToken cancellationToken)
        {
            if (inner is ISkippablePollCycle skippable)
            {
                if (!await skippable.TryRunOnceAsync(cancellationToken).ConfigureAwait(false)) return;
            }
            else
            {
                await inner.RunOnceAsync(cancellationToken).ConfigureAwait(false);
            }
            await activity.MarkCheckedAsync(repositoryId, dueAt, cancellationToken).ConfigureAwait(false);
        }
    }
}
