namespace PinballWizard.Application.Jobs;

public sealed record JobScheduleCheckResult(
    DateTimeOffset CheckedAtUtc,
    IReadOnlyList<OverdueJobSchedule> Overdue);
