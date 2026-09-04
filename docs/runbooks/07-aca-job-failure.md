# ACA Job Failure — Scraper Job Completed with `condition: Failed`
**Trigger:** `pinwiz-alert-aca-job-failure` fires — a `pinwiz-job-*` ACA Job logged "Saw completed job … condition: Failed" in the last 24-hour window
**Alert rule:** `pinwiz-alert-aca-job-failure`
**Time budget:** Next scheduled run + 24 hours (Sev 2; no immediate user impact unless the failing job gates RAG freshness or catalog currency)
**Last walked:** Not yet walked (first operational drill pending)

---

## Step 1 — Identify the failing job (2 min)

The alert email carries the `JobName_s` dimension naming each job that failed. Example value: `pinwiz-job-stern-games`.

If the email is missing the dimension or you need to confirm the current state:

```kql
// Application Insights — Log Analytics workspace
ContainerAppSystemLogs_CL
| where JobName_s startswith "pinwiz-job-"
| where Log_s startswith "Saw completed job"
| where Log_s contains "condition: Failed"
| where TimeGenerated > ago(48h)
| project TimeGenerated, JobName_s, Log_s
| order by TimeGenerated desc
```

If multiple jobs appear, triage them independently — each maps to a different manufacturer scraper with its own failure mode.

---

## Step 2 — Check execution history (5 min)

```powershell
$rg  = "rg-pinwiz-shared-dev"
$job = "pinwiz-job-stern-games"   # replace with the job name from Step 1

# List the most recent executions and their final status
az containerapp job execution list --name $job --resource-group $rg `
  --query "[0:10].{name:name, status:properties.status, started:properties.startTime, finished:properties.endTime}" `
  -o table
```

**Transient (single failure):** one or two `Failed` entries surrounded by `Succeeded`. Re-run manually (Step 6) and monitor the next scheduled run.

**Persistent (repeated failures):** `Failed` on every execution for multiple consecutive days. This is the pattern that produced 53 unacknowledged alert instances over 30 days before being noticed — do not assume it is transient.

Note the name of the most recent failed execution (e.g., `pinwiz-job-stern-games--abc1234`). You need it in Step 3.

---

## Step 3 — Pull console logs (5 min)

```powershell
$executionName = "<execution-name-from-step-2>"

# Show the final status of that execution
az containerapp job execution show --name $job --resource-group $rg `
  --job-execution-name $executionName `
  --query "properties.status" -o tsv

# Stream the full console output of that execution
az containerapp logs show --name $job --resource-group $rg `
  --type console --replica $executionName --tail 200
```

Look for the exit reason in the last 20–30 lines. Key patterns:

| Log pattern | Meaning | Next step |
| --- | --- | --- |
| `Yield guard fired (items)` or `guard=items` in tags | Scraper ran without crashing but collected nothing — item yield guard fired | Step 4 (yield-guard path) |
| `Yield guard fired (links)` or `guard=links` in tags | Scraper collected machine records but zero document links — link yield guard fired | Step 4 (yield-guard path) |
| Unhandled exception / stack trace before the guard | Crash before the yield guard could run | Step 5 (crash path) |
| `robots.txt Disallow` | Target site's robots.txt now disallows the scraper path | Step 5 (crash path → robots.txt sub-case) |
| `HttpRequestException` / `SocketException` | Transient network error reaching the manufacturer site | Re-run (Step 6); if persistent → `06-source-site-outage.md` |
| Playwright `TimeoutError` | Playwright browser context timed out (Stern game pages, Stern bulletins) | Re-run (Step 6); if persistent → check Azure Playwright Workspace |

---

## Step 4 — Diagnose a yield-guard failure (10 min)

The yield guard has **two** independent conditions, each tagged separately on `pinwiz.scraper.yield_guard_failures_total`:

| `guard` tag | Guard name | What it checks | Opt-out via |
| --- | --- | --- | --- |
| `items` | Item guard | Did the scraper collect **anything** at all? (document links + machine records; mixed scrapers: either counts) | `Scraper:MinimumYieldPerScraper = 0` |
| `links` | Link guard | Did the scraper collect **document links** specifically? (catches PDF extraction breaking while machine record extraction still works, masking the failure on a total-count view) | `Scraper:MinimumLinkYieldPerScraper = 0` |

The `guard` tag is the single correct signal for distinguishing the two conditions — do not rely on log text alone.

```kql
customMetrics
| where timestamp > ago(48h)
| where name == "pinwiz.scraper.yield_guard_failures_total"
| summarize failures = sum(valueSum)
    by scraper = tostring(customDimensions.scraper),
       guard   = tostring(customDimensions.guard)
| order by failures desc
```

**Interpreting the result:**

- `guard = items` — the scraper ran to completion but found nothing at all. The source site structure likely changed or the URL pattern is broken.
- `guard = links` — the scraper found machine records but no PDF links. The document section or PDF tab may have moved, or the CDN URL pattern for documents changed.
- No rows for this scraper — the job crashed before the guard ran. Check the exception in Step 3.

**Catalogue-only scrapers** (JJP, Pinball Brothers, Multimorphic, BoF) carry an explicit `Scraper:MinimumLinkYieldPerScraper = 0` in `appsettings.json` — they emit no document links by design. A `guard=links` hit from one of these scrapers is unexpected; check `appsettings.json` first.

To verify the target site is still reachable and the content still present:

```bash
# Quick check — does the discovery URL still return a 2xx?
curl -I -A "PinballWizard/1.0 (+https://pinwiz.ai)" "<discovery-url>"
```

---

## Step 5 — Diagnose a crash (5 min)

### Transient network or service errors

- `HttpRequestException` / `SocketException`: the manufacturer site was momentarily unreachable.
- Playwright `TimeoutError`: the Azure Playwright Workspace was slow or the page took longer than the configured timeout.

Action: re-run manually (Step 6) and watch the result. If it succeeds, the failure was transient. If it fails again with the same error, continue to `06-source-site-outage.md`.

### `robots.txt Disallow`

The scraper honored a `Disallow` directive that did not previously apply. This is correct behavior — the polite-by-construction invariant is enforced unconditionally.

Action: check whether the manufacturer's `robots.txt` has been updated. If the relevant path is now disallowed, the scraper cannot proceed without the manufacturer's permission. Disable the source (`AdminSources` → toggle disabled) and document the change in `docs/decision-log.md`. Do **not** override `robots.txt`.

### Other exceptions (schema change, Cosmos error, etc.)

Read the full stack trace from the console log. If the exception is reproducible and not a transient service blip, it requires a code fix — file a bug with the stack trace and the job name.

---

## Step 6 — Manual re-run (2 min)

After a transient failure, trigger an immediate re-run without waiting for the next scheduled execution:

```powershell
az containerapp job start --name $job --resource-group $rg
```

Monitor to completion:

```powershell
$timeout = [DateTimeOffset]::UtcNow.AddMinutes(15)
while ([DateTimeOffset]::UtcNow -lt $timeout) {
    $ex = az containerapp job execution list --name $job --resource-group $rg `
        --query "[0].{status:properties.status, name:name}" -o json | ConvertFrom-Json
    Write-Host "$($ex.name): $($ex.status)"
    if ($ex.status -in @("Succeeded", "Failed")) { break }
    Start-Sleep 30
}
```

---

## Step 7 — Verify resolution (5 min)

The job is resolved when:

1. The most recent execution shows `Succeeded`:

   ```powershell
   az containerapp job execution list --name $job --resource-group $rg `
     --query "[0].{status:properties.status}" -o tsv
   ```

2. The `pinwiz.scraper.yield_guard_failures_total` counter shows no new increments for this scraper since the re-run.

3. The alert does not re-fire the following night.

**Note on alert state:** `autoMitigate: false` is set on `pinwiz-alert-aca-job-failure`. The Azure portal will show the alert as `Fired` even after the job succeeds — it will not transition to "Resolved" automatically. This is intentional: each nightly evaluation is independent, and a self-resolving alert would mask new failures on subsequent nights. Do not wait for an Azure "Resolved" transition; the job's `Succeeded` execution status is the ground truth.

---

## Post-incident

1. If the failure persisted for multiple nights before being caught, append a dated entry to `docs/decision-log.md`:
   - Alert timestamp, `JobName_s` value, failure duration (first to last `Failed` execution), root cause, resolution, and PR reference if a code fix was needed.
2. If the failure was a site structure change, check whether other scrapers targeting the same manufacturer site are affected.
3. If the root cause was a yield guard firing on a structural change, note whether the expected content is truly gone or temporarily unavailable — the difference determines whether a scraper update is needed or whether a retry later is sufficient.
