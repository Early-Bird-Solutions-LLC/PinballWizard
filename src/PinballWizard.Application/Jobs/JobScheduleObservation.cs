namespace PinballWizard.Application.Jobs;

// Last successful *scheduled* run observed for one expected job.
// LastScheduledSuccessUtc null means "no scheduled success on record"
// (never ran, only failed, or only manual starts).
// JobCreatedUtc is the ACA job resource's creation time; it starts the
// schedule clock for a job that has never had a scheduled success, so a
// job younger than its MaxGap is not reported overdue. Null when the
// resource is missing or ARM does not report it.
public sealed record JobScheduleObservation(
    string BareJobName,
    string? FullJobName,
    DateTimeOffset? LastScheduledSuccessUtc,
    DateTimeOffset? JobCreatedUtc);
