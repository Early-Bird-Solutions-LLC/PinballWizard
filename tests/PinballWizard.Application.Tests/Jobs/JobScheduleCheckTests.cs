using PinballWizard.Application.Jobs;
using Xunit;

namespace PinballWizard.Application.Tests.Jobs;

// JobScheduleCheck carries each job's last scheduled success forward in a durable
// store, because ARM keeps only ~30 days of Container Apps Job execution history.
// Measured live 2026-11-17/18: opdb's 2026-10-18 success was listed by ARM on the
// 17th and gone on the 18th. A monthly MaxGap of 768 h cannot be judged from a
// history that forgets after ~720 h.
public sealed class JobScheduleCheckTests
{
    private static readonly DateTimeOffset LongAgo = new(2026, 5, 25, 15, 53, 0, TimeSpan.Zero);

    // The day before barrelsoffun's next monthly run in a 31-day month: its last run
    // (Dec 1 04:00) is ~30 d 4 h old and may already have aged out of ARM history.
    [Fact]
    public async Task RunAsync_ArmHistoryAgedOut_UsesStoredSuccess()
    {
        var now = new DateTimeOffset(2026, 12, 31, 8, 0, 0, TimeSpan.Zero);
        var storedMonthly = new DateTimeOffset(2026, 12, 1, 4, 1, 0, TimeSpan.Zero);
        var expected = new[]
        {
            new ExpectedJobSchedule("pinwiz-job-barrelsoffun", ExpectedJobSchedules.MonthlyMaxGapHours),
            new ExpectedJobSchedule("pinwiz-job-linker", ExpectedJobSchedules.DailyMaxGapHours),
        };
        var observer = new FakeObserver(
            Observation("pinwiz-job-barrelsoffun", armSuccess: null),
            Observation("pinwiz-job-linker", armSuccess: now.AddHours(-6)));
        var store = new FakeHistoryStore(("pinwiz-job-barrelsoffun", storedMonthly));

        var result = await new JobScheduleCheck(observer, store, new FixedTimeProvider(now))
            .RunAsync(expected, CancellationToken.None);

        Assert.Empty(result.Overdue);
        Assert.Equal(now, result.CheckedAtUtc);
    }

    // The store fails safe: carrying a success forward never makes a stale one fresh.
    [Fact]
    public async Task RunAsync_StoredSuccessPastGap_IsOverdueWithStoredInstant()
    {
        var now = new DateTimeOffset(2026, 12, 31, 8, 0, 0, TimeSpan.Zero);
        var stale = now.AddHours(-800);
        var expected = new[]
        {
            new ExpectedJobSchedule("pinwiz-job-barrelsoffun", ExpectedJobSchedules.MonthlyMaxGapHours),
            new ExpectedJobSchedule("pinwiz-job-linker", ExpectedJobSchedules.DailyMaxGapHours),
        };
        var observer = new FakeObserver(
            Observation("pinwiz-job-barrelsoffun", armSuccess: null),
            Observation("pinwiz-job-linker", armSuccess: now.AddHours(-6)));
        var store = new FakeHistoryStore(("pinwiz-job-barrelsoffun", stale));

        var result = await new JobScheduleCheck(observer, store, new FixedTimeProvider(now))
            .RunAsync(expected, CancellationToken.None);

        var row = Assert.Single(result.Overdue);
        Assert.Equal("pinwiz-job-barrelsoffun", row.BareJobName);
        Assert.Equal(stale, row.LastScheduledSuccessUtc);
        Assert.Equal(800, row.ElapsedHours, precision: 0);
    }

    // ARM can list an older success than the store holds (the observer scans at most
    // 40 executions). The later instant wins and the store is not rolled back.
    [Fact]
    public async Task RunAsync_ArmOlderThanStore_UsesStoreAndWritesNothing()
    {
        var now = new DateTimeOffset(2026, 11, 29, 8, 0, 0, TimeSpan.Zero);
        var expected = new[]
        {
            new ExpectedJobSchedule("pinwiz-job-ap", 25),
            new ExpectedJobSchedule("pinwiz-job-linker", 25),
        };
        var observer = new FakeObserver(
            Observation("pinwiz-job-ap", armSuccess: now.AddHours(-50)),
            Observation("pinwiz-job-linker", armSuccess: now.AddHours(-40)));
        var store = new FakeHistoryStore(
            ("pinwiz-job-ap", now.AddHours(-10)),
            ("pinwiz-job-linker", now.AddHours(-12)));

        var result = await new JobScheduleCheck(observer, store, new FixedTimeProvider(now))
            .RunAsync(expected, CancellationToken.None);

        Assert.Empty(result.Overdue);
        Assert.Empty(store.Writes);
    }

    // A job deleted and re-created under the same name: ARM lists no executions for
    // the new resource, and the store still holds the old resource's last success.
    // The new resource has not yet had MaxGap hours to run, so it is not overdue.
    [Fact]
    public async Task RunAsync_StoredSuccessOlderThanJobCreation_MeasuresFromCreation()
    {
        var now = new DateTimeOffset(2026, 11, 29, 8, 0, 0, TimeSpan.Zero);
        var recreated = now.AddHours(-48);
        var expected = new[]
        {
            new ExpectedJobSchedule("pinwiz-job-cgc", 192),
            new ExpectedJobSchedule("pinwiz-job-opdb", 192),
        };
        var observer = new FakeObserver(
            new JobScheduleObservation("pinwiz-job-cgc", "pinwiz-job-cgc-buutj", null, JobCreatedUtc: recreated),
            new JobScheduleObservation("pinwiz-job-opdb", "pinwiz-job-opdb-buutj", null, JobCreatedUtc: now.AddHours(-300)));
        var store = new FakeHistoryStore(
            ("pinwiz-job-cgc", now.AddHours(-400)),     // before re-creation: ignored
            ("pinwiz-job-opdb", now.AddHours(-24)));    // after creation (300 h ago): still counts

        var result = await new JobScheduleCheck(observer, store, new FixedTimeProvider(now))
            .RunAsync(expected, CancellationToken.None);

        Assert.Empty(result.Overdue);
        Assert.Empty(store.Writes);
    }

    [Fact]
    public async Task RunAsync_MixedArmAndStoreHistory_WritesOnlyAdvancedSuccesses()
    {
        var now = new DateTimeOffset(2026, 11, 29, 8, 0, 0, TimeSpan.Zero);
        var expected = new[]
        {
            new ExpectedJobSchedule("pinwiz-job-ap", 25),       // store empty → seeded
            new ExpectedJobSchedule("pinwiz-job-linker", 25),   // ARM newer → advanced
            new ExpectedJobSchedule("pinwiz-job-jjp", 25),      // ARM equal → untouched
            new ExpectedJobSchedule("pinwiz-job-opdb", 192),    // ARM aged out → untouched
        };
        var observer = new FakeObserver(
            Observation("pinwiz-job-ap", armSuccess: now.AddHours(-2)),
            Observation("pinwiz-job-linker", armSuccess: now.AddHours(-6)),
            Observation("pinwiz-job-jjp", armSuccess: now.AddHours(-3)),
            Observation("pinwiz-job-opdb", armSuccess: null));
        var store = new FakeHistoryStore(
            ("pinwiz-job-linker", now.AddHours(-30)),
            ("pinwiz-job-jjp", now.AddHours(-3)),
            ("pinwiz-job-opdb", now.AddHours(-100)));

        await new JobScheduleCheck(observer, store, new FixedTimeProvider(now))
            .RunAsync(expected, CancellationToken.None);

        Assert.Equal(
            [("pinwiz-job-ap", now.AddHours(-2)), ("pinwiz-job-linker", now.AddHours(-6))],
            store.Writes);
        Assert.Equal(now.AddHours(-100), store.Rows["pinwiz-job-opdb"]);
    }

    // A deleted job must surface at once, as it did before the store existed. Its last
    // stored success says nothing about a resource that no longer exists.
    [Fact]
    public async Task RunAsync_MissingJobResource_IgnoresStoredSuccess()
    {
        var now = new DateTimeOffset(2026, 11, 29, 8, 0, 0, TimeSpan.Zero);
        var expected = new[]
        {
            new ExpectedJobSchedule("pinwiz-job-cgc", 192),
            new ExpectedJobSchedule("pinwiz-job-linker", 25),
        };
        var observer = new FakeObserver(
            new JobScheduleObservation("pinwiz-job-cgc", FullJobName: null, null, JobCreatedUtc: null),
            Observation("pinwiz-job-linker", armSuccess: now.AddHours(-6)));
        var store = new FakeHistoryStore(("pinwiz-job-cgc", now.AddHours(-24)));

        var result = await new JobScheduleCheck(observer, store, new FixedTimeProvider(now))
            .RunAsync(expected, CancellationToken.None);

        var row = Assert.Single(result.Overdue);
        Assert.Equal("pinwiz-job-cgc", row.BareJobName);
        Assert.Null(row.FullJobName);
    }

    // Invariant: a configured dependency that fails must fail the operation. A store
    // outage must not quietly degrade the check to ARM-only.
    [Fact]
    public async Task RunAsync_StoreFailure_FailsTheCheck()
    {
        var now = new DateTimeOffset(2026, 11, 29, 8, 0, 0, TimeSpan.Zero);
        var expected = new[] { new ExpectedJobSchedule("pinwiz-job-linker", 25) };
        var observer = new FakeObserver(Observation("pinwiz-job-linker", armSuccess: now.AddHours(-6)));
        var store = new FakeHistoryStore { FailWith = new JobScheduleHistoryException("store down") };

        var ex = await Assert.ThrowsAsync<JobScheduleHistoryException>(() =>
            new JobScheduleCheck(observer, store, new FixedTimeProvider(now))
                .RunAsync(expected, CancellationToken.None));

        Assert.Equal("store down", ex.Message);
    }

    // A failed write must fail the check too: the store would otherwise stop
    // advancing while every run still reported healthy from ARM.
    [Fact]
    public async Task RunAsync_StoreWriteFailure_FailsTheCheck()
    {
        var now = new DateTimeOffset(2026, 11, 29, 8, 0, 0, TimeSpan.Zero);
        var expected = new[]
        {
            new ExpectedJobSchedule("pinwiz-job-linker", 25),
            new ExpectedJobSchedule("pinwiz-job-ap", 25),
        };
        var observer = new FakeObserver(
            Observation("pinwiz-job-linker", armSuccess: now.AddHours(-6)),
            Observation("pinwiz-job-ap", armSuccess: now.AddHours(-2)));
        var store = new FakeHistoryStore(("pinwiz-job-linker", now.AddHours(-30)))
        {
            FailWritesWith = new JobScheduleHistoryException("write failed"),
        };

        var ex = await Assert.ThrowsAsync<JobScheduleHistoryException>(() =>
            new JobScheduleCheck(observer, store, new FixedTimeProvider(now))
                .RunAsync(expected, CancellationToken.None));

        Assert.Equal("write failed", ex.Message);
    }

    private static JobScheduleObservation Observation(string bare, DateTimeOffset? armSuccess) =>
        new(bare, bare + "-buutj", armSuccess, JobCreatedUtc: LongAgo);

    private sealed class FakeObserver(params JobScheduleObservation[] observations) : IJobScheduleObserver
    {
        public Task<IReadOnlyList<JobScheduleObservation>> ObserveAsync(
            IReadOnlyList<ExpectedJobSchedule> expected,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<JobScheduleObservation>>(observations);
    }

    private sealed class FakeHistoryStore : IJobScheduleHistoryStore
    {
        public FakeHistoryStore(params (string Bare, DateTimeOffset Success)[] rows)
        {
            foreach (var (bare, success) in rows)
                Rows[bare] = success;
        }

        public Dictionary<string, DateTimeOffset> Rows { get; } = new(StringComparer.Ordinal);

        public List<(string Bare, DateTimeOffset Success)> Writes { get; } = [];

        public JobScheduleHistoryException? FailWith { get; init; }

        public JobScheduleHistoryException? FailWritesWith { get; init; }

        public Task<DateTimeOffset?> GetLastScheduledSuccessAsync(string bareJobName, CancellationToken cancellationToken)
        {
            if (FailWith is not null)
                throw FailWith;

            return Task.FromResult<DateTimeOffset?>(Rows.TryGetValue(bareJobName, out var t) ? t : null);
        }

        public Task RecordLastScheduledSuccessAsync(
            string bareJobName,
            DateTimeOffset lastScheduledSuccessUtc,
            CancellationToken cancellationToken)
        {
            if ((FailWith ?? FailWritesWith) is { } failure)
                throw failure;

            Rows[bareJobName] = lastScheduledSuccessUtc;
            Writes.Add((bareJobName, lastScheduledSuccessUtc));
            return Task.CompletedTask;
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
