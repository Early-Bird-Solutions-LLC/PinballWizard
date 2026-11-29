using System.Net;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using PinballWizard.Application.Jobs;
using PinballWizard.Infrastructure.Persistence.Cosmos;
using Xunit;

namespace PinballWizard.Infrastructure.Tests.Persistence.Cosmos;

// The store distinguishes "no row yet" from "no container": the first is the normal
// state for a job the watchdog has never seen succeed; the second means
// --ensure-cosmos-containers has not run, and reading it as "no row" would turn a
// deploy gap into silently degraded schedule checks.
public sealed class CosmosJobScheduleHistoryStoreTests
{
    private const string Job = "pinwiz-job-barrelsoffun";

    private readonly Container _container = Substitute.For<Container>();
    private readonly CosmosJobScheduleHistoryStore _store;

    public CosmosJobScheduleHistoryStoreTests()
    {
        _container.Id.Returns("job_schedule_history");
        _store = new CosmosJobScheduleHistoryStore(
            _container,
            NullLogger<CosmosJobScheduleHistoryStore>.Instance);
    }

    [Fact]
    public async Task GetLastScheduledSuccessAsync_RowPresent_ReturnsStoredInstant()
    {
        var success = new DateTimeOffset(2026, 12, 1, 4, 1, 0, TimeSpan.Zero);
        _container
            .ReadItemAsync<JobScheduleHistoryCosmosRecord>(
                Job, new PartitionKey(Job), Arg.Any<ItemRequestOptions>(), Arg.Any<CancellationToken>())
            .Returns(new FakeItemResponse<JobScheduleHistoryCosmosRecord>(new JobScheduleHistoryCosmosRecord
            {
                Id = Job,
                PartitionKey = Job,
                LastScheduledSuccessUtc = success,
                RecordedAtUtc = success.AddDays(1),
            }));

        Assert.Equal(success, await _store.GetLastScheduledSuccessAsync(Job, CancellationToken.None));
    }

    [Fact]
    public async Task GetLastScheduledSuccessAsync_RowAbsent_ReturnsNull()
    {
        SetupReadThrows(new CosmosException("not found", HttpStatusCode.NotFound, 0, "x", 0));

        Assert.Null(await _store.GetLastScheduledSuccessAsync(Job, CancellationToken.None));
    }

    // 404 substatus 1003 = "Owner resource does not exist" (the container), per
    // https://learn.microsoft.com/azure/cosmos-db/container-copy#known-and-common-issues
    [Fact]
    public async Task GetLastScheduledSuccessAsync_ContainerMissing_FailsWithRemediation()
    {
        SetupReadThrows(new CosmosException("Owner resource does not exist", HttpStatusCode.NotFound, 1003, "x", 0));

        var ex = await Assert.ThrowsAsync<JobScheduleHistoryException>(() =>
            _store.GetLastScheduledSuccessAsync(Job, CancellationToken.None));

        Assert.Contains("job_schedule_history", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--ensure-cosmos-containers", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetLastScheduledSuccessAsync_Forbidden_Fails()
    {
        SetupReadThrows(new CosmosException("forbidden", HttpStatusCode.Forbidden, 5301, "x", 0));

        await Assert.ThrowsAsync<JobScheduleHistoryException>(() =>
            _store.GetLastScheduledSuccessAsync(Job, CancellationToken.None));
    }

    [Fact]
    public async Task RecordLastScheduledSuccessAsync_UpsertsOneRowKeyedByJob()
    {
        var success = new DateTimeOffset(2026, 12, 1, 4, 1, 0, TimeSpan.Zero);
        JobScheduleHistoryCosmosRecord? written = null;
        _container
            .UpsertItemAsync(
                Arg.Do<JobScheduleHistoryCosmosRecord>(r => written = r),
                Arg.Any<PartitionKey?>(), Arg.Any<ItemRequestOptions>(), Arg.Any<CancellationToken>())
            .Returns(ci => new FakeItemResponse<JobScheduleHistoryCosmosRecord>(
                ci.ArgAt<JobScheduleHistoryCosmosRecord>(0)));

        await _store.RecordLastScheduledSuccessAsync(Job, success, CancellationToken.None);

        Assert.NotNull(written);
        Assert.Equal(Job, written.Id);
        Assert.Equal(Job, written.PartitionKey);
        Assert.Equal(success, written.LastScheduledSuccessUtc);
        await _container.Received(1).UpsertItemAsync(
            Arg.Any<JobScheduleHistoryCosmosRecord>(),
            new PartitionKey(Job), Arg.Any<ItemRequestOptions>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RecordLastScheduledSuccessAsync_ContainerMissing_FailsWithRemediation()
    {
        _container
            .UpsertItemAsync(
                Arg.Any<JobScheduleHistoryCosmosRecord>(),
                Arg.Any<PartitionKey?>(), Arg.Any<ItemRequestOptions>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new CosmosException("Owner resource does not exist", HttpStatusCode.NotFound, 1003, "x", 0));

        var ex = await Assert.ThrowsAsync<JobScheduleHistoryException>(() =>
            _store.RecordLastScheduledSuccessAsync(Job, DateTimeOffset.UnixEpoch, CancellationToken.None));

        Assert.Contains("--ensure-cosmos-containers", ex.Message, StringComparison.Ordinal);
    }

    private void SetupReadThrows(CosmosException ex) =>
        _container
            .ReadItemAsync<JobScheduleHistoryCosmosRecord>(
                Job, new PartitionKey(Job), Arg.Any<ItemRequestOptions>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(ex);

    // The SDK's ItemResponse<T> has no public ctor, so each test class carries its own
    // minimal stand-in (same shape as CosmosAdminSettingsRepositoryTests).
    private sealed class FakeItemResponse<TItem>(TItem resource) : ItemResponse<TItem>
    {
        public override TItem Resource => resource;
        public override HttpStatusCode StatusCode => HttpStatusCode.OK;
        public override double RequestCharge => 0;
        public override Headers Headers => new();
        public override CosmosDiagnostics Diagnostics => null!;
        public override string? ActivityId => null;
        public override string? ETag => null;
    }
}
