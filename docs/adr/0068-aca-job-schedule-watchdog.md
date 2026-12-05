# 0068 — ACA job schedule watchdog via ARM (not Log Analytics)

**Status:** Accepted (amended 2026-11-29)
**Date:** 2026-11-16
**Issue:** #856

## Context

`pinwiz-alert-aca-job-failure` only fires when a job **runs and fails**. A job
that never runs is silent — no `Saw completed job` line, no alert, data goes
stale. #863 added a Log Analytics scheduled query rule with a seeded job
catalog and per-cadence `MaxGapH` thresholds. Azure Monitor rejected it at
deploy time: `windowSize` may not exceed **2880 minutes (48 h)**. Weekly jobs
need a 192 h lookback; monthly needs more. #888 reverted #863.

Moving the lookback into KQL with `ago()` does not help — the alert window
clamps the data plane regardless of the query text (measured against the live
workspace in #888).

## Decision

Ship a daily ACA job `pinwiz-job-watchdog` (≤32-char ACA name limit) that runs
`dotnet PinballWizard.Cli.dll --check-job-schedules`:

1. Seed expected cadences in Application (`ExpectedJobSchedules`) — daily /
   weekly / monthly MaxGapHours.
2. Observe last successful **scheduled** execution via ARM
   (`IJobScheduleObserver` / `ArmJobScheduleObserver`), not Log Analytics.
3. Treat CronJob-style numeric execution-name suffixes as scheduled;
   alphanumeric suffixes as manual. Manual success does **not** reset the
   clock (same semantic as #863).
4. Exit non-zero when any expected job is overdue. The existing
   `pinwiz-alert-aca-job-failure` rule surfaces the Failed completion — no
   seventh log-search alert, no 48 h window conflict.
5. Auth via the shared UAMI (`AZURE_CLIENT_ID`), which already holds Container
   Apps Jobs Operator at RG scope. `Cosmos:AccountResourceId` supplies sub/RG.

Excluded from the catalog: Manual-only jobs (`relink-all`, `gc-rag-index`),
paused Kineticist sync, and the watchdog itself.

## Consequences

- Weekly and monthly cadences are coverable (ARM execution history is not
  clamped to 48 h). *Superseded in part by the 2026-11-29 amendment: ARM keeps
  only ~30 days of executions, so monthly coverage needs a durable store.*
- First deploy of a brand-new scheduled job alerts until its first cron
  success — accepted (same as #863). *Reversed by the 2026-11-29 amendment.*
- Catalog drift is a code change (Application list + Bicep job list stay in
  sync by review).
- Platform CognitiveServices is untouched; this is a workload-stack job only.

## Alternatives considered

- **Split Log Analytics alerts (daily-only P2D).** Leaves weekly/monthly silent
  — the failure mode #856 exists to catch.
- **Custom metric heartbeat from every job.** Correct but requires touching
  every job command and a metric-absence alert design.
- **`windowSize` override / longer query range.** Not supported; service limit.

## Amendment (2026-11-29) — new-job grace and durable schedule history

Two consequences above did not hold up in the first two weeks of live runs.

**A new job was reported overdue until its first cron run.** `pinwiz-job-pintips` was
created 2026-11-15T22:24Z with a Sunday 17:00 cron. A job with no scheduled success was
treated as `MaxGapHours + 1` old, so the watchdog failed every day from 2026-11-16 until
the first cron success on 2026-11-22 — a week of `pinwiz-alert-aca-job-failure` emails
for a job that had done nothing wrong. "Accepted" turned out to mean "trains the
operator to ignore the alert".

**ARM execution history is clamped after all — at ~30 days.** The watchdog listed
opdb's 2026-10-18 scheduled success on its 2026-11-17 run and had lost it by the
2026-11-18 run. On 2026-11-29 the daily linker job's history started at 2026-10-31
(30 executions). The monthly `MaxGapHours` is 768 h, so the evidence for a healthy
monthly job can age out before the gap it is checked against — the last day of a
31-day month is ~30 d 4 h after `pinwiz-job-barrelsoffun`'s previous run.

### Decision

1. **The schedule clock of a job with no scheduled success starts at the job's
   creation** (ARM `systemData.createdAt`, stable across Deployment Stack redeploys).
   Creation never replaces a real success: a stale success stays stale. A missing
   resource is still overdue outright.
2. **The watchdog carries each job's last scheduled success forward** in the Cosmos
   container `job_schedule_history` (`/job_name`, one row per job, no TTL).
   `JobScheduleCheck` takes the later of ARM and the store, and writes ARM successes
   newer than the store back. Missing ACA resources are evaluated without the store, so
   a deleted job still alerts on the next run. A stored success older than the job's
   creation belongs to an earlier resource of the same name and is ignored, so a
   deleted-and-re-created job is measured from its re-creation (decision 1).
3. **Store failures fail the check** (exit 2), per the "fallbacks must not hide
   failures" invariant: Cosmos errors, a malformed stored row and a Cosmos request
   timeout alike, each logged with the job and reason. A missing container (404
   substatus 1003) reports the `--ensure-cosmos-containers` remediation instead of
   reading as an empty history.

Manual successes still do not reset the clock: the original Decision 3 (numeric
execution suffixes are scheduled, alphanumeric are manual) is unchanged.

### Consequences

- New scheduled jobs, and jobs deleted and re-created under the same name, stay quiet
  until they have had `MaxGapHours` to run.
- Monthly coverage no longer depends on ARM retention, provided the watchdog runs at
  least once while ARM still lists each monthly success (it runs daily).
- `job_schedule_history` must exist before the amended watchdog image first runs.
  `--ensure-cosmos-containers` creates it (`infra/scripts/Deploy-SharedResources.ps1`
  runs that after each shared deploy). Until then the watchdog exits 2 with the
  remediation, which the failure alert surfaces.
- The shared ACA identity already holds Cosmos data-plane access at account scope; no
  RBAC change.
- On its first run the store is empty, so it seeds from whatever ARM still lists.

## Related

- #856, #863 (reverted), #888
- `pinwiz-alert-aca-job-failure` in `infra/modules/shared.bicep`
- ADR-0060 (workload stack owns ACA jobs)
