namespace PinballWizard.Application.Jobs;

// Durable record of each job's last scheduled success, keyed by bare job name.
// ARM keeps only ~30 days of Container Apps Job execution history, which is
// shorter than the monthly MaxGap, so the watchdog carries what it has seen
// forward here (ADR-0068 amendment). Implementations throw
// JobScheduleHistoryException when the store cannot be read or written; an
// absent row is not a failure and reads as null.
public interface IJobScheduleHistoryStore
{
    Task<DateTimeOffset?> GetLastScheduledSuccessAsync(string bareJobName, CancellationToken cancellationToken);

    Task RecordLastScheduledSuccessAsync(
        string bareJobName,
        DateTimeOffset lastScheduledSuccessUtc,
        CancellationToken cancellationToken);
}
