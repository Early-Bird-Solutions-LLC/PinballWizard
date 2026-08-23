<#
.SYNOPSIS
    Checks whether real production telemetry actually reaches each deployed
    alert rule's query. The complement to Invoke-AlertProof.ps1.

.DESCRIPTION
    Invoke-AlertProof.ps1 answers "will the rule fire if the data exists?" — it
    injects synthetic telemetry carrying the exact metric names the rules query
    and confirms an email arrives. That proves the RULE.

    It cannot prove the PIPELINE. Injecting pinwiz.ai.cost_usd_cents says
    nothing about whether the application ever emits pinwiz.ai.cost_usd_cents,
    and those are independent claims. On 2026-08-22 an audit found two rules
    whose queries no real telemetry had reached in 30 days:

      pinwiz-alert-daily-cost   — AiRouter's _tokenUsageReader is a documented
                                  no-op, so the counter never increments. This
                                  was the ONLY cost guardrail on a project with
                                  a $300-400/mo cap.
      pinwiz-alert-latency-p95  — pinwiz.ai.duration_ms is recorded only in
                                  AnswerAsync, but live traffic uses the
                                  streaming path (AnswerStreamingAsync).

    Both had passed the H-Alerts drill, and a passing drill was reasonably read
    as "covered". That gap between what evidence was gathered and what it
    supports is the failure class docs/../rules/evidence-citation.md names: a
    green run is evidence only for what it actually exercised.

    This script closes it by asking the other half of the question.

.NOTES
    HOW IT DECIDES — and why the obvious checks do not work.

    Not "did the query return rows": a bare `summarize` with no `by` clause
    returns exactly one row over an empty input, so every dead rule looks alive.

    Not "is the measure column non-null": `sum()` over an empty set returns 0,
    not null, so a metric that has never been emitted scores identically to one
    sitting legitimately at zero.

    What it does instead: take the rule's OWN query, truncated at its first
    `| summarize`, and count the rows that reach it. That is the rule's real
    input, derived mechanically from the rule's real text — not a
    reimplementation that can drift away from what the rule actually runs.

    Two windows, because they answer different questions:
      - the rule's own windowSize — is anything arriving right now?
      - a long baseline (default P30D) — has anything EVER arrived?
    A zero at the rule window with a healthy baseline is a quiet period. A zero
    at the baseline is a rule nothing has ever reached.

    A legitimately-zero rule (a counter that only increments on a failure that
    has not happened) declares itself in infra/alert-coverage.json with a reason
    and a review date. Undeclared zero is the finding. The declaration is
    deliberately a human judgement recorded in the repo: no mechanical test can
    tell "never emitted" from "never needed to be".

.PARAMETER SubscriptionId
    Subscription holding the alert rules.

.PARAMETER BaselineWindow
    ISO-8601 duration for the "has anything ever arrived" window. Default P30D.

.PARAMETER DeclarationPath
    JSON file declaring rules that are expected to have no input, with reasons.

.PARAMETER FailOnGap
    Exit non-zero when an undeclared rule has no input over the baseline window.
    Omit (the default) to report only — see the rollout note in
    .github/workflows/alert-coverage.yml.

.EXAMPLE
    pwsh ./infra/scripts/Test-AlertCoverage.ps1
    Reports coverage for every deployed rule. Always exits 0.

.EXAMPLE
    pwsh ./infra/scripts/Test-AlertCoverage.ps1 -FailOnGap
    Same, but exits 1 if any undeclared rule has never been reached.
#>

[CmdletBinding()]
param(
    [string]$SubscriptionId  = 'b1f33f17-74a9-4ecc-b46c-c4f31776b840',
    [string]$BaselineWindow  = 'P30D',
    [string]$DeclarationPath = (Join-Path $PSScriptRoot '..' 'alert-coverage.json'),
    [switch]$FailOnGap
)

$ErrorActionPreference = 'Stop'

function ConvertFrom-AzJson {
    # az emits its JSON as string[] (one element per line) when captured in
    # PowerShell, which ConvertFrom-Json rejects outright. Join before parsing.
    param($Raw)
    if (-not $Raw) { return $null }
    try { return (($Raw -join "`n") | ConvertFrom-Json) } catch { return $null }
}

function Invoke-Kql {
    <#
        Runs a KQL query against whichever data plane backs the rule's scope.
        Returns the scalar count, or $null when the query could not be run --
        which is reported as INCONCLUSIVE rather than being folded into "zero".
        An unreadable result is not evidence of absence.
    #>
    param(
        [Parameter(Mandatory)][string]$Query,
        [Parameter(Mandatory)][string]$Timespan,
        [Parameter(Mandatory)][string]$ScopeId
    )

    # POSTed as a JSON body, never as a query-string parameter. On Windows `az`
    # is az.cmd, so arguments are re-parsed by cmd.exe -- and an unquoted `&` in
    # a URL splits the command there. A GET of ...?timespan=X&query=Y therefore
    # loses everything from `&` onward and Azure answers with an EMPTY RESULT
    # SET rather than an error. That failure mode is indistinguishable from
    # "this alert has no data", which is precisely the conclusion this script
    # exists to draw, so it would have manufactured the very finding it reports.
    # The body file also sidesteps quoting the KQL through two shells.
    if ($ScopeId -match '(?i)/providers/microsoft\.insights/components/') {
        $component = ConvertFrom-AzJson (az rest --method get --url `
            "https://management.azure.com$ScopeId`?api-version=2020-02-02" -o json 2>$null)
        if (-not $component.properties.AppId) { return $null }
        $url = "https://api.applicationinsights.io/v1/apps/$($component.properties.AppId)/query"
        $resource = 'https://api.applicationinsights.io'
    }
    elseif ($ScopeId -match '(?i)/providers/microsoft\.operationalinsights/workspaces/') {
        $workspace = ConvertFrom-AzJson (az rest --method get --url `
            "https://management.azure.com$ScopeId`?api-version=2022-10-01" -o json 2>$null)
        if (-not $workspace.properties.customerId) { return $null }
        $url = "https://api.loganalytics.io/v1/workspaces/$($workspace.properties.customerId)/query"
        $resource = 'https://api.loganalytics.io'
    }
    else {
        return $null
    }

    $bodyFile = Join-Path ([IO.Path]::GetTempPath()) ("alert-coverage-" + [guid]::NewGuid().ToString('N') + '.json')
    [IO.File]::WriteAllText($bodyFile, (@{ query = $Query; timespan = $Timespan } | ConvertTo-Json -Compress))
    try {
        $raw = az rest --method post --resource $resource --url $url `
            --headers "Content-Type=application/json" --body "@$bodyFile" -o json 2>$null
    } finally {
        Remove-Item $bodyFile -Force -ErrorAction SilentlyContinue
    }

    if (-not $raw) { return $null }

    try {
        $parsed = ConvertFrom-AzJson $raw
        if ($null -eq $parsed) { return $null }
        $rows = $parsed.tables[0].rows
        if ($null -eq $rows -or $rows.Count -eq 0) { return 0 }
        return [int]$rows[0][0]
    } catch {
        return $null
    }
}

function Get-SourcePrefix {
    <#
        The rule's own query, truncated at its first `| summarize`, so what we
        count is the rule's real input rather than a hand-written approximation
        that can drift from it. A query with no summarize is used as-is.
    #>
    param([Parameter(Mandatory)][string]$Query)

    $match = [regex]::Match($Query, '(?i)\|\s*summarize\b')
    $prefix = if ($match.Success) { $Query.Substring(0, $match.Index) } else { $Query }
    return ($prefix.TrimEnd() -replace '\|\s*$', '').TrimEnd()
}

# ---------------------------------------------------------------------------

$declared = @{}
if (Test-Path $DeclarationPath) {
    $doc = Get-Content $DeclarationPath -Raw | ConvertFrom-Json
    if ($doc.expectedEmpty) {
        foreach ($property in $doc.expectedEmpty.PSObject.Properties) {
            $declared[$property.Name] = $property.Value
        }
    }
} else {
    Write-Warning "No declaration file at $DeclarationPath - every empty rule will report as a gap."
}

Write-Host ''
Write-Host 'Alert coverage - does real telemetry reach each rule?' -ForegroundColor Cyan
Write-Host "Baseline window: $BaselineWindow" -ForegroundColor DarkGray
Write-Host ''

$rulesJson = az rest --method get --url `
    "https://management.azure.com/subscriptions/$SubscriptionId/providers/Microsoft.Insights/scheduledQueryRules?api-version=2023-03-15-preview" `
    -o json 2>$null
if (-not $rulesJson) { throw 'Could not enumerate scheduledQueryRules - is the CLI authenticated to the right subscription?' }

$rules = (ConvertFrom-AzJson $rulesJson).value | Sort-Object name
if (-not $rules) { throw 'No scheduled query rules found. Refusing to report a clean run against an empty rule set.' }

$gaps = @()
$inconclusive = @()

foreach ($rule in $rules) {
    $scope  = $rule.properties.scopes[0]
    $window = $rule.properties.windowSize

    foreach ($criterion in $rule.properties.criteria.allOf) {
        $prefix        = Get-SourcePrefix -Query $criterion.query
        $atRuleWindow  = Invoke-Kql -Query "$prefix | count" -Timespan $window          -ScopeId $scope
        $atBaseline    = Invoke-Kql -Query "$prefix | count" -Timespan $BaselineWindow  -ScopeId $scope

        $declaration = $declared[$rule.name]

        if ($null -eq $atBaseline) {
            $verdict = 'INCONCLUSIVE'; $colour = 'Yellow'
            $inconclusive += $rule.name
        }
        elseif ($atBaseline -gt 0) {
            $verdict = if ($atRuleWindow -gt 0) { 'LIVE' } else { 'LIVE (quiet now)' }
            $colour  = 'Green'
        }
        elseif ($declaration) {
            $verdict = 'EMPTY (declared)'; $colour = 'DarkGray'
        }
        else {
            $verdict = 'NO INPUT - GAP'; $colour = 'Red'
            $gaps += [pscustomobject]@{ Rule = $rule.name; Measure = $criterion.metricMeasureColumn }
        }

        Write-Host ('  {0,-32} {1,-18} window={2,-8} baseline={3,-8} {4}' -f `
            $rule.name, $verdict, `
            $(if ($null -eq $atRuleWindow) { '?' } else { $atRuleWindow }), `
            $(if ($null -eq $atBaseline)   { '?' } else { $atBaseline }), `
            $(if ($declaration) { "($($declaration.reason))" } else { '' })) -ForegroundColor $colour
    }
}

Write-Host ''
Write-Host ("Rules: {0}   gaps: {1}   inconclusive: {2}" -f $rules.Count, $gaps.Count, $inconclusive.Count)

if ($gaps.Count -gt 0) {
    Write-Host ''
    Write-Host 'These rules cannot fire on a real condition - nothing has ever reached their query:' -ForegroundColor Red
    foreach ($gap in $gaps) { Write-Host "  - $($gap.Rule) (measure: $($gap.Measure))" -ForegroundColor Red }
    Write-Host ''
    Write-Host 'Fix the emitting code path, repoint the rule at a metric that is emitted, or -' -ForegroundColor Yellow
    Write-Host 'if zero is genuinely the healthy state - declare it in alert-coverage.json with a reason.' -ForegroundColor Yellow
}

if ($inconclusive.Count -gt 0) {
    # Deliberately not folded into gaps: a query that could not be run is not a
    # query that returned nothing, and reporting the first as the second is the
    # same substitution this whole script exists to catch.
    Write-Host ''
    Write-Host "Could not be evaluated (reported as neither pass nor gap): $($inconclusive -join ', ')" -ForegroundColor Yellow
}

if ($FailOnGap -and $gaps.Count -gt 0) { exit 1 }
exit 0
