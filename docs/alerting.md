# Alerting — PinballWizard

Catalog of the six deployed metric alert rules, their thresholds, what they mean, and what to do when they fire. For step-by-step remediation, follow the linked runbook.

**Signal path:** all six rules are Log Search alerts (`Microsoft.Insights/scheduledQueryRules@2023-03-15-preview`) in `infra/modules/shared.bicep` under `deployPhase2 = true`. All route to action group `pinwiz-ops-alerts-dev`, which has one receiver: `jim@earlybirdsolutions.com`. No SMS, webhook, or push notification exists in v1.

---

## Severity and escalation policy

This is a single-operator personal project. Response expectations reflect that:

| Severity | Meaning | Expected first response |
| --- | --- | --- |
| Sev 1 | Service down or unavailable to public users | ≤ 2 hours, any day |
| Sev 2 | Degraded service or budget risk — users may be affected or costs are running away | ≤ 8 hours during waking hours |
| Sev 3 | Non-urgent signal — data-plane issue, no immediate user impact | Next business day |

Escalation path: one operator (Jim Keeley), single email channel. There is no secondary on-call, PagerDuty integration, or SMS escalation. If the email is not acknowledged within the time window, the service remains in its degraded state.

**Noise budget:** ≤ 1 alert per week in steady state. An alert that fires more often than that is either mis-calibrated or tracking a persistent regression — both are addressed (retune threshold or fix root cause), not silenced.

See also `docs/quality-spec.md` § Alerting for the SLO targets these rules enforce, and `docs/guardrails.md` § Escalation triggers for the development-side (non-incident) escalation matrix.

---

## Alert catalog

### `pinwiz-alert-5xx-rate` — Sev 1

**What it means:** More than 5% of HTTP requests to `/api/wizard/` returned a 5xx status over the evaluation window. The Wizard API is actively failing for real users.

**Threshold:** > 5% of requests over PT5M evaluation / PT15M window.

**Why this number:** The Wizard is a showcase app — a sustained 5xx rate of 1-in-20 requests is visible to any user making a few queries. Below 5% falls within normal transient noise (cold starts, single retries). Above 5% means something structural has broken.

**What to do:** open [`docs/runbooks/01-incident-response.md`](runbooks/01-incident-response.md). Triage order: ACA app status → Cosmos connectivity → Foundry endpoint → AI Search endpoint.

**Confirmed resolved when:** the 5xx rate tile in the PinballWizard Ops workbook shows < 5% for two consecutive 5-minute windows and `/healthz` returns `200 Healthy`.

---

### `pinwiz-alert-availability` — Sev 1

**What it means:** The Application Insights URL availability test for `pinwiz.ai` has fallen below 99.5% success over the rolling evaluation window. Measured from multiple Azure locations.

**Threshold:** < 99.5% success over PT2880M rolling window, evaluated hourly (evaluationFrequency PT1H / windowSize PT2880M).

**Why this number:** 99.5% allows roughly 1 hour of downtime per week — acceptable for a single-region personal project without multi-region failover. The 48-hour window smooths transient probe blips; a single failed ping does not fire this rule. Dropping below 99.5% implies repeated or sustained failures visible to real users across multiple probe locations.

**What to do:** open [`docs/runbooks/01-incident-response.md`](runbooks/01-incident-response.md). Start at Step 1 (confirm with workbook availability tile); if the app is genuinely down, proceed through Steps 2–6.

**Confirmed resolved when:** the Application Insights availability tile shows ≥ 99.5% success for the rolling window and the alert returns to "Resolved" state in the Azure portal.

---

### `pinwiz-alert-latency-p95` — Sev 2

**What it means:** The 95th-percentile value of `pinwiz.ai.first_token_ms` — time from request entry to the first client-visible token on the streaming path — has exceeded 5 seconds in the evaluation window.

**Threshold:** p95 > 5 000 ms over PT5M evaluation / PT15M window.

**Why this number:** The Wizard SLO (see `docs/build-spec.md` § Phase 6) targets first-token p95 ≤ 3 s; 5 s is a "service is unusably slow" threshold rather than normal variation. This rule watches the streaming path because that is what live traffic uses — `pinwiz.ai.first_token_ms` had 126 observations over the same 30-day window in which `pinwiz.ai.duration_ms` had zero.

**What to do:** open [`docs/runbooks/01-incident-response.md`](runbooks/01-incident-response.md) Step 1, checking the Latency p95 tile for the spike shape. Common causes: Foundry cold start after scale-to-zero, AI Search throttling (`searchCorpus` tool errors), or a runaway escalation to `gpt-4.1`.

**Confirmed resolved when:** the Latency p95 tile shows sustained < 5 000 ms for two consecutive evaluation windows.

> **Full-answer latency is still uncovered.** `pinwiz.ai.duration_ms` (emitted only in `AiRouter.AnswerAsync`) remains at zero observations because live traffic streams. It is deliberately retained — it owns the full-answer SLO once `AnswerStreamingAsync` is instrumented, at which point a second rule covers it. See [Known gaps](#known-gaps) below.

---

### `pinwiz-alert-daily-cost` — Sev 2

**What it means:** The daily sum of `pinwiz.ai.cost_usd_cents` (per-query AI token cost) has exceeded 1 500 cents ($15/day) — 1.5× the daily budget implied by the $300/mo cap.

**Threshold:** sum > 1 500 cents over P1D window, evaluated hourly.

**Why this number:** $300/mo ÷ 30 days = $10/day budget. The threshold is 1.5× ($15/day) to allow for normal day-to-day variance while catching a real spend spike before it compounds over several days. A $30/day run rate would exhaust the monthly budget in 10 days.

**What to do:** open [`docs/runbooks/02-cost-anomaly.md`](runbooks/02-cost-anomaly.md). Check the cost tile in the PinballWizard Ops workbook, identify the spiking `model`/`sub_agent` dimension, check for retry loops, and throttle the responsible component if the rate is unsustainable.

**Confirmed resolved when:** the daily KQL aggregate (see `docs/observability.md` § Daily AI cost aggregation) shows < 1 500 cents for the current calendar day, and the 15-minute bucket trend is flat or declining.

> **Known gap — no real telemetry reaches this rule.** `AiRouter.cs` (~line 1078) states in its own comment that `_tokenUsageReader` is a no-op and "cost telemetry stays at zero until a real reader is wired." The daily sum is permanently 0 in production, so this rule is currently inert. **The live cost guardrail is the Azure Budget `pinwiz-budget-monthly`** (`infra/main-shared.bicep`), which alerts off actual Azure billing rather than application telemetry. This rule auto-activates once `ITokenUsageReader` is implemented. See [Known gaps](#known-gaps) below.

---

### `pinwiz-alert-dead-letters` — Sev 3

**What it means:** The `pinwiz.rag.changefeed_dead_letter_total` counter incremented by more than 50 in a 1-hour window — documents the RAG Ingestion Worker failed to index after exhausting its retry budget, now sitting unretried in the dead-letter store.

**Threshold:** sum > 50 over PT5M evaluation / PT1H window.

**Why this number:** A transient AI Search hiccup retries and heals without accumulating 50 dead letters in an hour. That rate implies a systemic error class (schema mismatch, AI Search endpoint failure, or sustained throttling) causing the worker to fail at scale, and the RAG index is diverging from the Cosmos catalog.

**What to do:** open [`docs/runbooks/04-ai-search-rebuild.md`](runbooks/04-ai-search-rebuild.md) Step 1 (triage). Check `pinwiz.rag.changefeed_dead_letter_total` by `error_class` dimension to identify the failure pattern before deciding between a transient-wait, a reconcile, or a full rebuild.

**Confirmed resolved when:** the dead-letter counter stops incrementing (rate returns to 0) and `pinwiz.rag.changefeed_lease_lag` trends toward 0, confirming the worker has caught up.

---

### `pinwiz-alert-aca-job-failure` — Sev 2

**What it means:** At least one scheduled `pinwiz-job-*` ACA Job completed with `condition: Failed` in the last 24-hour window. The alert email identifies the specific job(s) via the `JobName_s` dimension.

**Threshold:** failure count > 0 over P1D evaluation / P1D window, split by `JobName_s`; `autoMitigate: false`.

**Why this number:** Each scraper job is expected to succeed on every scheduled run. A single failure may be transient, but each failure represents a day's worth of content potentially missed. The P1D window produces exactly one alert email per failing night per job rather than flooding on each individual log line. `autoMitigate: false` prevents the rule from self-resolving while the job continues to fail nightly — without this, a job failing every night would produce only one email ever, then silence (see the detailed explanation in `infra/modules/shared.bicep` at the `alertAcaJobFailure` resource comment).

**What to do:** open [`docs/runbooks/07-aca-job-failure.md`](runbooks/07-aca-job-failure.md). Read the `JobName_s` value from the alert email, pull execution logs, distinguish a yield-guard failure from a crash, and verify the job succeeds on the next scheduled run.

**Confirmed resolved when:** `az containerapp job execution list` shows `Succeeded` for the named job's most recent execution and the rule does not re-fire the following night. Note: `autoMitigate: false` means the alert status stays `Fired` in the Azure portal — this is by design; do not expect an automatic "Resolved" transition.

> **Alert volume note.** In the 30 days measured before this document was written, `pinwiz-alert-aca-job-failure` was the only rule to have ever fired, producing 53 alert instances — 100% from this rule, 100% still in `Fired`/`New` state, firing 1–4× per day for 30 consecutive days. Each instance reflects a real job failure. The backlog of unacknowledged alerts is an ops debt item, not a signal-quality problem with the rule.

---

## Known gaps

### Prove vs. cover — two independent claims

`infra/scripts/Invoke-AlertProof.ps1` (306 lines) validates each alert rule by injecting synthetic telemetry with the exact metric names the rules query. This proves the RULE fires when data exists — a necessary pre-launch gate.

What the drill does **not** prove is that the application emits the same metric under real production load. These are two independent claims:

> **Injecting a metric proves the rule is correctly wired. It says nothing about whether the app emits that metric on the production code path.**

`infra/scripts/Test-AlertCoverage.ps1` is the complementary check: it asks whether real data from production actually reaches each rule's query against the live Log Analytics workspace. Use both together — `Invoke-AlertProof.ps1` to validate rule definitions, `Test-AlertCoverage.ps1` to validate the telemetry path. Neither alone is sufficient.

This is the same principle as the repo's `docs/` evidence-citation rule: a green run proves only what it actually exercised.

### `pinwiz-alert-latency-p95` — RESOLVED (first-token), full-answer still uncovered

**Status: COVERED.** The rule was repointed from `pinwiz.ai.duration_ms` (zero observations in 30 days) to `pinwiz.ai.first_token_ms` (126 observations over the same window), which `AnswerStreamingAsync` records on the first client-visible token.

**Residual gap:** *full-answer* latency remains unalerted. `pinwiz.ai.duration_ms` is still emitted only from `AiRouter.AnswerAsync`, so the full-answer SLO in `docs/build-spec.md` has no rule behind it.

**Remediation direction (not in scope):** instrument `AnswerStreamingAsync` to record `pinwiz.ai.duration_ms` at stream completion, then add a second rule for the full-answer SLO. The metric and the SLO row already exist; only the emission and the rule are missing.

### `pinwiz-alert-daily-cost` — no real data

**Status: NO INPUT.** Zero rows reached this rule in the 30-day production baseline.

**Root cause:** `AiRouter.cs` (~line 1078) states in its own comment that `_tokenUsageReader` is a no-op and "cost telemetry stays at zero until a real reader is wired." The Microsoft Agent Framework does not currently expose per-call token consumption in a form the application can read (tracked upstream as `agent-framework#2688`).

**Impact:** the metric-based rule cannot fire, so it is **not** the cost guardrail. That role is now held by the Azure Budget `pinwiz-budget-monthly` (`Microsoft.Consumption/budgets`, added in `infra/main-shared.bicep`), which alerts off actual Azure billing data at 80% / 100% actual and 110% forecasted of the $300/mo cap — independent of application telemetry. This rule stays deployed so it auto-activates once a real reader is wired.

**Remediation direction (not in scope for this PR):** implement `ITokenUsageReader` to read token counts from Foundry response metadata or OTel spans. The counter (`pinwiz.ai.cost_usd_cents`) and the alert rule are both in place; only the reader is missing.

### `pinwiz-alert-dead-letters` — unverified, not broken

**Status: UNVERIFIED.** Zero rows reached this rule in the 30-day baseline.

This is distinct from the two NO INPUT cases above. Those query metrics the app demonstrably never emits; this queries a counter that legitimately stays at zero when the RAG worker is healthy. Zero dead letters is a plausible correct steady-state, not evidence the counter is unwired.

Treat absence of dead-letter data as "indexing is healthy or corpus churn has been low" — not as "this counter is never emitted."

### Single notification channel

The `pinwiz-ops-alerts-dev` action group has exactly one receiver: email to `jim@earlybirdsolutions.com`. No SMS, webhook, PagerDuty, Teams channel, or push notification exists in v1. An alert that fires when email is not being actively monitored may go unnoticed for hours.

This is an accepted limitation for a single-operator hobby project. The noise budget (≤ 1 page/week) and the once-per-night ACA job alert cadence keep the email channel workable.

### No dead-man's switch

A `pinwiz-alert-aca-job-missing-run` rule (dead-man's switch: alert when a job produces no log output at all in the expected window) was designed and implemented but reverted in PR #888 because Azure Monitor's maximum `windowSize` is PT2880M (48 hours) and the required window to cover a weekly OPDB sync was P10D, which exceeds the platform limit. No alternative implementation exists in v1.

A scraper job that is silently disabled, misconfigured to never start, or stuck in a restart loop before ever producing a "Saw completed job" log line would not be detected by any current alert rule.

---

## Alert-proof pre-launch gate

Before launch, each alert must be proven to fire by inducing a synthetic condition in the dev environment. Record the proof as a dated entry in `docs/decision-log.md`. See `infra/scripts/Invoke-AlertProof.ps1` for the drill procedure and `infra/scripts/Test-AlertCoverage.ps1` for the complementary real-data coverage check.
