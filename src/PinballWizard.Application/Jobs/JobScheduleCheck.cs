namespace PinballWizard.Application.Jobs;

// One --check-job-schedules pass (#856 / ADR-0068): observe ARM, carry each
// job's last scheduled success forward in the durable history store, then
// evaluate overdue cadences.
//
// The store exists because ARM forgets executions after ~30 days, less than
// the monthly MaxGap. The effective last success is the later of ARM and the
// store; ARM successes newer than the store are written back so the record
// keeps advancing while ARM still lists them.
//
// A job whose ACA resource is missing is evaluated without the store: the
// resource is gone, and a stored success must not delay that alert. For the
// same reason a stored success older than the current resource is ignored.
//
// Store failures propagate. A configured dependency that fails must fail the
// check rather than quietly degrade it to ARM-only.
public sealed class JobScheduleCheck
{
    private readonly IJobScheduleObserver _observer;
    private readonly IJobScheduleHistoryStore _history;
    private readonly TimeProvider _timeProvider;

    public JobScheduleCheck(
        IJobScheduleObserver observer,
        IJobScheduleHistoryStore history,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(observer);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _observer = observer;
        _history = history;
        _timeProvider = timeProvider;
    }

    public async Task<JobScheduleCheckResult> RunAsync(
        IReadOnlyList<ExpectedJobSchedule> expected,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expected);

        var observed = await _observer.ObserveAsync(expected, cancellationToken).ConfigureAwait(false);

        var effective = new List<JobScheduleObservation>(observed.Count);
        foreach (var obs in observed)
        {
            if (obs.FullJobName is null)
            {
                effective.Add(obs);
                continue;
            }

            var stored = await _history
                .GetLastScheduledSuccessAsync(obs.BareJobName, cancellationToken)
                .ConfigureAwait(false);

            // A stored success older than the job's creation belongs to an earlier
            // resource of the same name (deleted and re-created). Like a missing
            // resource's row, it says nothing about the current one, whose clock
            // starts at its creation.
            if (stored is { } s && obs.JobCreatedUtc is { } created && s < created)
                stored = null;

            if (obs.LastScheduledSuccessUtc is { } fromArm && (stored is null || fromArm > stored))
            {
                await _history
                    .RecordLastScheduledSuccessAsync(obs.BareJobName, fromArm, cancellationToken)
                    .ConfigureAwait(false);
                effective.Add(obs);
            }
            else
            {
                // ARM has nothing newer: either it has aged the success out, or
                // the store already holds it.
                effective.Add(obs with { LastScheduledSuccessUtc = stored });
            }
        }

        var now = _timeProvider.GetUtcNow();
        return new JobScheduleCheckResult(now, JobScheduleWatchdog.FindOverdue(expected, effective, now));
    }
}
