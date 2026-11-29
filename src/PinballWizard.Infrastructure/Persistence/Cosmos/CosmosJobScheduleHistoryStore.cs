using System.Net;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging;
using PinballWizard.Application.Jobs;

namespace PinballWizard.Infrastructure.Persistence.Cosmos;

// Cosmos-backed IJobScheduleHistoryStore (ADR-0068 amendment).
//
// Reads bypass CosmosRepository.GetByIdAsync on purpose: that method maps
// every 404 to "absent", including 404 substatus 1003 ("Owner resource does
// not exist"), which means the container itself is missing. Here that would
// make an un-provisioned container look like an empty history, so the
// watchdog would run ARM-only without saying so. A missing container fails
// the check with the remediation instead.
internal sealed class CosmosJobScheduleHistoryStore
    : CosmosRepository<JobScheduleHistoryCosmosRecord>, IJobScheduleHistoryStore
{
    // https://learn.microsoft.com/azure/cosmos-db/container-copy#known-and-common-issues
    private const int OwnerResourceDoesNotExistSubStatus = 1003;

    private readonly TimeProvider _timeProvider;

    public CosmosJobScheduleHistoryStore(
        Container container,
        ILogger<CosmosJobScheduleHistoryStore> logger,
        TimeProvider? timeProvider = null)
        : base(container, logger)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<DateTimeOffset?> GetLastScheduledSuccessAsync(
        string bareJobName,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bareJobName);

        try
        {
            var record = await ExecuteWithMetricsAsync(
                "read",
                async ct =>
                {
                    var response = await Container.ReadItemAsync<JobScheduleHistoryCosmosRecord>(
                        bareJobName,
                        new PartitionKey(bareJobName),
                        cancellationToken: ct).ConfigureAwait(false);
                    return (response.Resource, response.RequestCharge);
                },
                cancellationToken,
                documentId: bareJobName).ConfigureAwait(false);

            return record.LastScheduledSuccessUtc;
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound
            && ex.SubStatusCode != OwnerResourceDoesNotExistSubStatus)
        {
            return null;
        }
        catch (CosmosException ex)
        {
            throw Wrap("read", bareJobName, ex);
        }
    }

    public async Task RecordLastScheduledSuccessAsync(
        string bareJobName,
        DateTimeOffset lastScheduledSuccessUtc,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bareJobName);

        var record = new JobScheduleHistoryCosmosRecord
        {
            Id = bareJobName,
            PartitionKey = bareJobName,
            LastScheduledSuccessUtc = lastScheduledSuccessUtc,
            RecordedAtUtc = _timeProvider.GetUtcNow(),
        };

        try
        {
            await UpsertAsync(record, cancellationToken).ConfigureAwait(false);
        }
        catch (CosmosException ex)
        {
            throw Wrap("write", bareJobName, ex);
        }
    }

    private JobScheduleHistoryException Wrap(string operation, string bareJobName, CosmosException ex)
    {
        var remediation = ex.StatusCode == HttpStatusCode.NotFound
            ? $" Container '{Container.Id}' does not exist; run --ensure-cosmos-containers " +
              "(infra/scripts/Deploy-SharedResources.ps1 runs it after each shared deploy)."
            : string.Empty;

        return new JobScheduleHistoryException(
            $"Could not {operation} schedule history for {bareJobName}: " +
            $"{(int)ex.StatusCode}/{ex.SubStatusCode}.{remediation}",
            ex);
    }
}
