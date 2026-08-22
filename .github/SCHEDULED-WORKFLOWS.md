# Scheduled Workflows — 60-Day Auto-Disable Policy

GitHub [automatically disables][gh-docs] `schedule:` triggers in repositories with no
activity for 60 days. The schedule is silently skipped with no notification; push and
pull_request triggers on the same workflow are **not** affected.

[gh-docs]: https://docs.github.com/en/actions/writing-workflows/choosing-when-your-workflow-runs/events-that-trigger-workflows#schedule

## Affected workflows

| Workflow | Schedule | Label if it stops firing |
|---|---|---|
| `canary.yml` | Every 6 hours | Gaps between deploys go undetected — the highest-impact disable |
| `corpus-coverage.yml` | Daily at 06:41 UTC | RAG index gaps become invisible |
| `docs-agent.yml` | Mondays at 08:23 UTC | Weekly doc sweep stops (on-push trigger still fires) |
| `codeql.yml` | Mondays at 06:00 UTC | Weekly scan stops; push/PR scans still run |

## What resets the 60-day counter

Any activity on the **default branch** resets the counter: a push, a merged PR, a
release. PinballWizard is an active development repo so the risk is low during normal
sprints. The at-risk window is an extended quiet period (holiday, project pause).

## How to re-enable a disabled workflow

1. Go to **Actions** → find the disabled workflow (it shows a banner: _"This scheduled
   workflow is disabled."_).
2. Click **Enable workflow**.
3. Or trigger it manually via **Run workflow** to both re-enable and verify it still
   works.

## Cheap mitigation — no elaborate automation needed

The simplest protection is **awareness**: a developer who notices a workflow has been
quiet for several days should check whether it was disabled and re-enable it.

A calendar reminder or recurring Jira ticket set to fire at day 50 of any extended
quiet period is sufficient. A dedicated "keep-alive" workflow that commits on a
schedule would itself be subject to the same 60-day rule (and is circular), so it is
not recommended.

For `codeql.yml` specifically: only the weekly scan is at risk. The push/PR `analyze`
job is unaffected and covers every merge, which is the security-critical path. The
weekly scan's added value is catching new query results on the most recent CodeQL
release against the same code — a meaningful but not urgent gap.
