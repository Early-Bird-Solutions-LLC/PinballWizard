# 0070 — Write `&`/`and` connective-variant lookup keys during OPDB sync (Option B)

**Status:** Accepted  
**Date:** 2026-12-19  
**Amends:** [0048](0048-forgiving-machine-title-resolution.md)  
**Related:** [0025](0025-cosmos-for-user-delight.md), [0049](0049-findability-and-relevance-ranking-program.md), [0054](0054-unified-machine-resolution.md)

## Context

[ADR-0048](0048-forgiving-machine-title-resolution.md) solved `&`/`and` phrasing
misses in `getMachineByTitle` (for example `"Dungeons and Dragons"` against
OPDB's stored `"Dungeons & Dragons"`) with a **query-time variant retry**: when
the initial `machine_title_lookups` point-read missed, `MachineGroundingTool`
generated the alternate spelling and issued a second `GetByTitleAsync`.

That closed the user-facing bug with zero migration cost, and ADR-0048
explicitly left moving `&`/`and` handling into stored keys for a follow-up
(tracked in GitHub #609). Two design options were evaluated:

- **Option A — Canonicalize inside `MachineTitleLookup.NormalizeTitle`.** Fold
  `&` → `and` (or vice versa) inside `NormalizeTitle` so writes and reads both
  map to a single key. Because `NormalizeTitle` produces both the Cosmos
  document `id` and the `/normalizedTitle` partition key, changing it invalidates
  every existing `&`-containing lookup row in live Cosmos. Shipping Option A
  would require a coordinated cutover, a full OPDB re-sync, and a one-time
  cross-partition sweep to purge orphaned old-spelling keys — plus a
  deploy-to-sync window where live queries compute the new key before Cosmos has
  been backfilled.
- **Option B — Write additive `&`↔`and` variant rows during OPDB sync.** Leave
  `MachineTitleLookup.NormalizeTitle` untouched, and materialize connective
  variant rows alongside the canonical rows in `OpdbSyncService` (the same
  additive pattern already used by phases (d) edition-qualified and (e)
  manufacturer-qualified lookup rows).

## Decision

Adopt **Option B**: leave `MachineTitleLookup.NormalizeTitle` unchanged and
materialize `&`↔`and` variant lookup rows during OPDB sync.

1. **Single canonical variant generator (`MachineTitleLookup.GenerateConnectiveVariants`).**
   Move connective-variant generation out of `MachineGroundingTool` and onto
   `PinballWizard.Core.Domain.MachineTitleLookup` so `OpdbSyncService`
   (`Infrastructure`) and `MachineGroundingTool` (`Application`) share one source
   of truth with no cross-layer duplication. Both regexes (`\s+and\s+` and
   `\s+&\s+`, compiled via `[GeneratedRegex]`) are whitespace-anchored on both
   sides so embedded substrings inside words or acronyms (`"Sandman"`, `"AT&T"`,
   `"D&D"`) are never rewritten — aligning the implementation with ADR-0048's
   original documented intent (replacing the looser `\s*&\s*` that would have
   written bogus rows for acronyms on the write path; unspaced inputs like
   `"Dungeons&Dragons"` now fall through to the AI Search / fuzzy fallback
   instead of the connective retry). Titles containing both `&` and `and` emit
   the two uniform variants (all-`&` and all-`and`) rather than a combinatorial
   cross-product.

2. **OPDB sync write, collision, and cleanup parity (phases c–g).**
   - **Phases (c) bare, (d) edition-qualified, and (e) manufacturer-qualified**
     all route through `UpdateTitleLookupAsync`, which expands each title into
     its canonical key plus `MachineTitleLookup.GenerateConnectiveVariants`
     (deduplicated by `NormalizeTitle`) and upserts each key with per-key error
     isolation.
   - **Phase (c) rename cleanup** computes the set difference between the
     expanded key set of `priorTitle` and the expanded key set of `newTitle`
     (`priorKeys \ newKeys`). A real rename (`"Dungeons & Dragons"` →
     `"Dragon Quest"`) removes the machine from (and deletes if empty) both the
     canonical bare row and its variant row; a pure `&`↔`and` spelling flip
     yields an empty difference set so neither row is spuriously deleted.
     (Phases (d) and (e) remain purely additive with `priorTitle: null`,
     matching their pre-existing design.)
   - **Phase (f) subtitle-superset collision registration** enriches both
     `collision.ShorterTitle` and its connective variant row(s) so first-read
     resolution of `"Dungeons and Dragons"` preserves the exact same
     `TitleCollisions` (`Dungeons & Dragons: The Tyrant's Eye`) as
     `"Dungeons & Dragons"`.
   - **Phase (g) stale old-partition cleanup** removes re-attributed machines
     from stale old-manufacturer Phase (e) lookup rows for both canonical and
     connective-variant spellings.

3. **Transitional query-time safety net in `MachineGroundingTool`.**
   Retain the miss-only connective-variant retry loop in `MachineGroundingTool`
   (delegating to `MachineTitleLookup.GenerateConnectiveVariants`) as a
   zero-cost transitional safety net rather than deleting it in the same PR.
   Once OPDB sync has written the variant rows, `"Dungeons and Dragons"` hits on
   the **first** point-read (`GetByTitleAsync` called once) and never enters the
   miss branch; between deploy and the next live OPDB sync (or if a transient
   Cosmos fault drops a variant write during sync), the safety net prevents any
   regression. Removal criterion: once live OPDB sync has run and debug
   telemetry shows zero connective-variant retry hits (or when ADR-0054's
   `MachineTextNormalizer` consumer migration replaces the lookup key path), the
   retry branch can be removed cleanly.

## Consequences

- **First-point-read resolution:** `getMachineByTitle("Dungeons and Dragons")`
  (and manufacturer/edition variants like `"Bally Dungeons and Dragons"`,
  `"Dungeons and Dragons: The Tyrant's Eye Pro"`) resolves on the first Cosmos
  point-read with zero variant retry and full `TitleCollisions` parity once OPDB
  sync has run.
- **Zero Cosmos migration and zero orphan-key breakage:** `NormalizeTitle` and
  all existing partition keys stay intact. No backfill script, no cross-partition
  orphan sweep, and no deploy-to-sync outage window are needed.
- **Bounded, negligible write amplification:** Only titles containing a
  standalone `" & "` or `" and "` connective (estimated at a small single-digit
  percentage of the ~2,400-machine OPDB catalog — roughly a few hundred extra
  lookup rows across phases c–e) produce variant rows. Titles without a
  standalone connective incur zero additional reads, writes, or storage.
- **Operational roll-out:** No manual migration is required. Live Cosmos
  populates the new variant rows automatically on the next scheduled OPDB sync
  ACA job run, or immediately by running `dotnet run --project src/PinballWizard.Cli -- --source opdb`
  (see [`docs/operations.md`](../operations.md)).
