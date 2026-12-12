using System.Text.Json.Serialization;
using PinballWizard.Core.Domain;

namespace PinballWizard.Infrastructure.Persistence.Cosmos;

// Write-side POCO for the `job_schedule_history` container (ADR-0068
// amendment). Partition key path is `/job_name`; `id` == `job_name` — one
// row per scheduled job, deterministic upserts, pure point reads.
internal sealed class JobScheduleHistoryCosmosRecord : IEntity
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    // IEntity.PartitionKey — the bare job name (e.g. pinwiz-job-linker),
    // decorated as `job_name` to match the container's partition key path.
    [JsonPropertyName("job_name")]
    public required string PartitionKey { get; init; }

    [JsonPropertyName("last_scheduled_success_utc")]
    public required DateTimeOffset LastScheduledSuccessUtc { get; init; }

    [JsonPropertyName("recorded_at_utc")]
    public required DateTimeOffset RecordedAtUtc { get; init; }
}
