using System.Net;
using System.Text.Json;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging;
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
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 8, 0, 0, TimeSpan.Zero);

    private readonly Container _container = Substitute.For<Container>();
    private readonly CapturingLogger _logger = new();
    private readonly CosmosJobScheduleHistoryStore _store;

    public CosmosJobScheduleHistoryStoreTests()
    {
        _container.Id.Returns("job_schedule_history");
        _store = new CosmosJobScheduleHistoryStore(
            _container,
            _logger,
            new FixedTimeProvider(Now));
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
    // (cause: https://learn.microsoft.com/azure/cosmos-db/troubleshoot-not-found).
    [Fact]
    public async Task GetLastScheduledSuccessAsync_ContainerMissing_FailsWithRemediation()
    {
        SetupReadThrows(new CosmosException("Owner resource does not exist", HttpStatusCode.NotFound, 1003, "x", 0));

        var ex = await Assert.ThrowsAsync<JobScheduleHistoryException>(() =>
            _store.GetLastScheduledSuccessAsync(Job, CancellationToken.None));

        Assert.Contains("job_schedule_history", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--ensure-cosmos-containers", ex.Message, StringComparison.Ordinal);
        // The metrics helper skips 404s, so the store's own log is the only one.
        Assert.Equal(1, _logger.ErrorCount);
    }

    [Fact]
    public async Task GetLastScheduledSuccessAsync_Forbidden_Fails()
    {
        SetupReadThrows(new CosmosException("forbidden", HttpStatusCode.Forbidden, 5301, "x", 0));

        await Assert.ThrowsAsync<JobScheduleHistoryException>(() =>
            _store.GetLastScheduledSuccessAsync(Job, CancellationToken.None));
        // Logged once, by the metrics helper with Cosmos diagnostics; not again by the store.
        Assert.Equal(1, _logger.ErrorCount);
    }

    // A corrupt row must fail the check with a reason (exit 2), not escape the
    // CLI's handlers as an unclassified exception.
    [Fact]
    public async Task GetLastScheduledSuccessAsync_MalformedRow_FailsAsHistoryError()
    {
        _container
            .ReadItemAsync<JobScheduleHistoryCosmosRecord>(
                Job, new PartitionKey(Job), Arg.Any<ItemRequestOptions>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new JsonException("missing required property"));

        var ex = await Assert.ThrowsAsync<JobScheduleHistoryException>(() =>
            _store.GetLastScheduledSuccessAsync(Job, CancellationToken.None));

        Assert.Contains("malformed", ex.Message, StringComparison.Ordinal);
        Assert.IsType<JsonException>(ex.InnerException);
        Assert.Equal(1, _logger.ErrorCount);
    }

    // The SDK reports its own request timeout as CosmosOperationCanceledException,
    // an OperationCanceledException that is not a CosmosException. Nobody asked
    // for cancellation, so it is a store failure.
    [Fact]
    public async Task GetLastScheduledSuccessAsync_CosmosTimeout_FailsAsHistoryError()
    {
        SetupReadThrowsTimeout();

        var ex = await Assert.ThrowsAsync<JobScheduleHistoryException>(() =>
            _store.GetLastScheduledSuccessAsync(Job, CancellationToken.None));

        Assert.Contains("timed out", ex.Message, StringComparison.Ordinal);
        Assert.Equal(1, _logger.ErrorCount);
    }

    [Fact]
    public async Task GetLastScheduledSuccessAsync_CallerCancelled_PropagatesCancellation()
    {
        SetupReadThrowsTimeout();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAsync<CosmosOperationCanceledException>(() =>
            _store.GetLastScheduledSuccessAsync(Job, cts.Token));
    }

    [Fact]
    public async Task RecordLastScheduledSuccessAsync_NewSuccess_UpsertsRowKeyedByJob()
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
        Assert.Equal(Now, written.RecordedAtUtc);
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
        // The metrics helper skips 404s, so the store's own log is the only one.
        Assert.Equal(1, _logger.ErrorCount);
    }

    [Fact]
    public async Task RecordLastScheduledSuccessAsync_Forbidden_FailsAndLogsOnce()
    {
        _container
            .UpsertItemAsync(
                Arg.Any<JobScheduleHistoryCosmosRecord>(),
                Arg.Any<PartitionKey?>(), Arg.Any<ItemRequestOptions>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new CosmosException("forbidden", HttpStatusCode.Forbidden, 5301, "x", 0));

        await Assert.ThrowsAsync<JobScheduleHistoryException>(() =>
            _store.RecordLastScheduledSuccessAsync(Job, DateTimeOffset.UnixEpoch, CancellationToken.None));

        // Logged once, by the metrics helper with Cosmos diagnostics; not again by the store.
        Assert.Equal(1, _logger.ErrorCount);
    }

    [Fact]
    public async Task RecordLastScheduledSuccessAsync_CosmosTimeout_FailsAsHistoryError()
    {
        _container
            .UpsertItemAsync(
                Arg.Any<JobScheduleHistoryCosmosRecord>(),
                Arg.Any<PartitionKey?>(), Arg.Any<ItemRequestOptions>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new CosmosOperationCanceledException(
                new OperationCanceledException("request timeout"), Substitute.For<CosmosDiagnostics>()));

        var ex = await Assert.ThrowsAsync<JobScheduleHistoryException>(() =>
            _store.RecordLastScheduledSuccessAsync(Job, DateTimeOffset.UnixEpoch, CancellationToken.None));

        Assert.Contains("timed out", ex.Message, StringComparison.Ordinal);
        Assert.Equal(1, _logger.ErrorCount);
    }

    private void SetupReadThrowsTimeout() =>
        _container
            .ReadItemAsync<JobScheduleHistoryCosmosRecord>(
                Job, new PartitionKey(Job), Arg.Any<ItemRequestOptions>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new CosmosOperationCanceledException(
                new OperationCanceledException("request timeout"), Substitute.For<CosmosDiagnostics>()));

    private void SetupReadThrows(CosmosException ex) =>
        _container
            .ReadItemAsync<JobScheduleHistoryCosmosRecord>(
                Job, new PartitionKey(Job), Arg.Any<ItemRequestOptions>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(ex);

    private sealed class CapturingLogger : ILogger<CosmosJobScheduleHistoryStore>
    {
        public int ErrorCount { get; private set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error)
                ErrorCount++;
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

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
