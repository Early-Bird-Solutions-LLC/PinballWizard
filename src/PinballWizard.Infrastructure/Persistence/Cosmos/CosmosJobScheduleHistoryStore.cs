using System.Net;
using System.Text.Json;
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
//
// Every store failure surfaces as JobScheduleHistoryException, which the CLI
// maps to exit 2 with the reason: Cosmos errors, a malformed stored row, and
// a Cosmos request timeout alike. Only cancellation by the caller propagates
// as cancellation.
internal sealed class CosmosJobScheduleHistoryStore
    : CosmosRepository<JobScheduleHistoryCosmosRecord>, IJobScheduleHistoryStore
{
    // 404 substatus 1003 is "Owner resource does not exist": the container (or
    // database) the item would live in is missing. The substatus value is shown in
    // https://learn.microsoft.com/azure/cosmos-db/container-copy#known-and-common-issues;
    // the parent-resource-deleted cause of a 404 is described in
    // https://learn.microsoft.com/azure/cosmos-db/troubleshoot-not-found.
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
            throw Fail("read", bareJobName, ex, Describe(ex));
        }
        catch (JsonException ex)
        {
            throw Fail("read", bareJobName, ex, "the stored row is malformed.");
        }
        catch (CosmosOperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw Fail("read", bareJobName, ex, "the Cosmos request timed out.");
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
            throw Fail("write", bareJobName, ex, Describe(ex));
        }
        catch (CosmosOperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw Fail("write", bareJobName, ex, "the Cosmos request timed out.");
        }
    }

    private string Describe(CosmosException ex) =>
        ex.StatusCode == HttpStatusCode.NotFound
            ? $"{(int)ex.StatusCode}/{ex.SubStatusCode}. Container '{Container.Id}' does not exist; " +
              "run --ensure-cosmos-containers (infra/scripts/Deploy-SharedResources.ps1 runs it " +
              "after each shared deploy)."
            : $"{(int)ex.StatusCode}/{ex.SubStatusCode}.";

    // CosmosMetricsHelper already logs non-404 CosmosExceptions and malformed rows
    // at Error. It skips 404s and does not catch the SDK's timeout exception (a
    // CosmosOperationCanceledException, not a CosmosException), so those two are
    // logged here; otherwise their only record would be the CLI's stderr.
    private JobScheduleHistoryException Fail(string operation, string bareJobName, Exception ex, string reason)
    {
        var loggedByMetricsHelper =
            ex is JsonException or CosmosException { StatusCode: not HttpStatusCode.NotFound };

        if (!loggedByMetricsHelper)
        {
            Logger.LogError(ex,
                "Schedule history {Operation} failed for {JobName} in container {Container}: {Reason}",
                operation, bareJobName, Container.Id, reason);
        }

        return new JobScheduleHistoryException(
            $"Could not {operation} schedule history for {bareJobName}: {reason}", ex);
    }
}
