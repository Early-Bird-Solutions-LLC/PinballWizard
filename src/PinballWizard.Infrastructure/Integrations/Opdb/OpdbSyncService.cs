using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PinballWizard.Application.Catalog;
using PinballWizard.Application.Observability;
using PinballWizard.Application.Persistence;
using PinballWizard.Application.Sync;
using PinballWizard.Core.Configuration;
using PinballWizard.Core.Domain;
using PinballWizard.Core.Models;

namespace PinballWizard.Infrastructure.Integrations.Opdb;

/// <summary>
/// Drives the OPDB → Cosmos sync. Fetches the full machine catalog
/// from <see cref="OpdbClient"/>, maps each record to the project's
/// <see cref="Machine"/> aggregate, and upserts via
/// <see cref="IMachineRepository"/>.
/// </summary>
/// <remarks>
/// Idempotent — each run re-reads the OPDB catalog and overwrites the
/// machine repository state. Existing machines have OPDB-sourced
/// fields refreshed (title, year, designers, themes); project-owned
/// fields (manufacturer slugs, editions, first-seen timestamp) are
/// preserved.
/// </remarks>
public sealed class OpdbSyncService : IOpdbSyncService
{
    private readonly OpdbClient _client;
    private readonly IMachineRepository _machines;
    private readonly IIngestionSourceRepository _ingestionSources;
    private readonly IScrapeRunRepository _scrapeRuns;
    private readonly IMachineTitleLookupRepository _titleLookups;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<OpdbSyncService> _logger;
    private readonly int _cosmosWriteConcurrency;

    /// <summary>Initializes a new <see cref="OpdbSyncService"/>.</summary>
    public OpdbSyncService(
        OpdbClient client,
        IMachineRepository machines,
        IIngestionSourceRepository ingestionSources,
        IScrapeRunRepository scrapeRuns,
        IMachineTitleLookupRepository titleLookups,
        ILogger<OpdbSyncService> logger,
        IOptions<ScraperSettings>? scraperSettings = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(machines);
        ArgumentNullException.ThrowIfNull(ingestionSources);
        ArgumentNullException.ThrowIfNull(titleLookups);
        ArgumentNullException.ThrowIfNull(logger);
        _client = client;
        _machines = machines;
        _ingestionSources = ingestionSources;
        _scrapeRuns = scrapeRuns ?? throw new ArgumentNullException(nameof(scrapeRuns));
        _titleLookups = titleLookups;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _cosmosWriteConcurrency = scraperSettings?.Value.CosmosWriteConcurrency ?? 20;
    }

    /// <inheritdoc />
    public async Task<OpdbSyncResult> SyncAsync(OpdbSyncMode mode, CancellationToken cancellationToken)
    {
        var isDryRun = mode == OpdbSyncMode.DryRun;
        var modeAttr = new KeyValuePair<string, object?>(
            "pinwiz.opdb.sync.mode", isDryRun ? "dry_run" : "apply");

        using var activity = PinballWizardTelemetry.ActivitySource.StartActivity(
            PinballWizardTelemetry.OpdbSyncActivity, ActivityKind.Internal);
        activity?.SetTag(modeAttr.Key, modeAttr.Value);

        var stopwatch = Stopwatch.StartNew();
        var fetched = 0;
        var inserted = 0;
        var updated = 0;
        var skipped = 0;
        var aliasesAppended = 0;
        var aliasesOrphaned = 0;
        var stalePartitionsCleaned = 0;
        var runStartedAt = _timeProvider.GetUtcNow();
        Exception? failure = null;

        // Aliases (variant / LE editions) are buffered during the first pass
        // and applied as a second pass after every base machine is upserted.
        // Two-pass is necessary because OPDB streams aliases interleaved with
        // their base machines and we cannot assume any ordering — an alias
        // may arrive before its parent. Buffering only the alias DTOs (not
        // the full export) keeps memory bounded: ~205 aliases as of
        // 2026-05-04, each a small DTO with ~10 fields, peak well under
        // 1 MB. Base machines are not buffered — they're upserted as they
        // stream past, so pass-2 always sees them in Cosmos.
        var aliasBuffer = new List<OpdbMachineDto>();

        // Current id → partition attribution for every successfully mapped machine this run
        // (insert + update). Phase (g) uses this map to issue a single full-catalog
        // cross-partition scan and delete any Cosmos document whose id is in this map but
        // whose partition differs — covering re-attributions, previously failed deletes, and
        // any other source of duplicate-id corruption (#814). Machines whose id is NOT in
        // this map (not fetched this run) are left untouched.
        var currentAttributionById = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);

        // Per-run cache of OPDB group-segment → clean franchise title
        // (ADR-0029 D1). Match Play V1 export includes machineGroups;
        // OpdbClient seeds those into its cache before yielding machines,
        // so ResolveGroupTitleAsync is typically a memory hit (no HTTP).
        // A null value is a confirmed miss (absent from export / blank
        // name) so a segment is never re-fetched; the existing name/opdbId
        // title fallback then applies. Local, not a field — per-run
        // lifetime, GC'd after, and single-threaded by the sequential
        // await foreach.
        var groupTitleCache = new Dictionary<string, string?>(StringComparer.Ordinal);

        if (isDryRun)
        {
            _logger.LogInformation("OPDB sync starting (DRY RUN — fetch only, no Cosmos writes)...");
        }
        else
        {
            _logger.LogInformation("OPDB sync starting...");
        }

        try
        {
            var v2Enrichment = await _client.LoadV2EnrichmentAsync(cancellationToken).ConfigureAwait(false);

            // ── Pass 1 — base machines ──────────────────────────────────
            // Two-phase: (a) stream all DTOs sequentially — this resolves
            // group titles via polite HTTP calls and must stay sequential;
            // (b) dispatch Cosmos read+write pairs concurrently since those
            // are internal writes with no politeness constraint.
            var baseMachines = new List<(OpdbMachineDto Dto, Machine Mapped, DateTimeOffset Now)>();

            await foreach (var dto in _client.StreamAllMachinesAsync(cancellationToken).ConfigureAwait(false))
            {
                fetched++;

                if (OpdbMachineMapper.IsAlias(dto))
                {
                    aliasBuffer.Add(dto);
                    if (fetched % 100 == 0)
                        _logger.LogInformation("OPDB sync progress: fetched={Fetched} (+{Inserted} new, {Updated} updated, {Skipped} skipped, {AliasesBuffered} aliases buffered).",
                            fetched, inserted, updated, skipped, aliasBuffer.Count);
                    continue;
                }

                var now = _timeProvider.GetUtcNow();
                // Group title resolution is a polite HTTP call — stays sequential.
                var groupTitle = await ResolveGroupTitleAsync(dto.OpdbId, groupTitleCache, cancellationToken).ConfigureAwait(false);
                var mapped = OpdbMachineMapper.Map(dto, now, groupTitle);
                if (mapped is null) { skipped++; continue; }

                OpdbV2EnrichmentApplicator.Apply(mapped, v2Enrichment);
                baseMachines.Add((dto, mapped, now));

                if (fetched % 100 == 0)
                    _logger.LogInformation("OPDB sync progress: fetched={Fetched} (+{Inserted} new, {Updated} updated, {Skipped} skipped, {AliasesBuffered} aliases buffered).",
                        fetched, inserted, updated, skipped, aliasBuffer.Count);
            }

            // Phase (b): parallel Cosmos machine-upserts — internal writes, no politeness gate.
            // Title-lookup RMW is deferred to phase (c): multiple base machines can share a
            // normalized title (e.g. Metallica Pro / Premium / LE → same lookup row). Running
            // UpdateTitleLookupAsync concurrently would cause a classic read-modify-write race
            // where two parallel tasks both read the same row, each add their own entry, and
            // the last writer silently overwrites the other — violating ADR-0025 § 4's invariant
            // that all machine entries for a shared title coexist on one row.
            // groupTitleCacheReadOnly: populated exclusively in phase (a). Cast to IReadOnlyDictionary
            // so accidental writes from this lambda produce a compile error, not a data race.
            IReadOnlyDictionary<string, string?> groupTitleCacheReadOnly = groupTitleCache;
            var titleLookupQueue = new ConcurrentBag<(string MachineId, string PartitionKey, string? PriorTitle, string NewTitle, DateTimeOffset Now)>();

            // Edition-qualified title-lookup rows (AB#259, ADR-0032) are written in a
            // dedicated phase AFTER pass-2, not here in pass-1's drain. Reason: a base's
            // full EditionTokens set is only complete once pass-2 has folded its alias
            // edition names (e.g. GweeP-Ml9pZ's "70th" arrives from the "70th Anniversary"
            // alias, not the "Godzilla (Premium/LE)" label). Writing in pass-1's phase (c)
            // would silently drop alias-derived tokens. We accumulate every base machine
            // that flows through an upsert path (keyed by partitionKey/id, last-write-wins
            // so the post-pass-2 reference with the complete token set wins) and write
            // their qualified rows in phase (d). The bare-title rows stay in phase (c).
            var editionTokenBases = new ConcurrentDictionary<string, Machine>(StringComparer.Ordinal);

            await Parallel.ForEachAsync(
                baseMachines,
                new ParallelOptions { MaxDegreeOfParallelism = _cosmosWriteConcurrency, CancellationToken = cancellationToken },
                async (item, ct) =>
                {
                    var (dto, mapped, now) = item;

                    // Read existing in both modes — required to count inserts vs updates.
                    var existing = await _machines.GetByOpdbIdAsync(mapped.Id, mapped.PartitionKey, ct).ConfigureAwait(false);
                    if (existing is null)
                    {
                        mapped.RunId = ScrapeRunId.For(IngestionSourceIds.Opdb, runStartedAt);
                        if (!isDryRun)
                        {
                            await _machines.UpsertAsync(mapped, ct).ConfigureAwait(false);
                        }
                        titleLookupQueue.Add((mapped.Id, mapped.PartitionKey, null, mapped.Title, now));
                        editionTokenBases[$"{mapped.PartitionKey}/{mapped.Id}"] = mapped;
                        currentAttributionById.TryAdd(mapped.Id, mapped.PartitionKey);
                        Interlocked.Increment(ref inserted);
                    }
                    else
                    {
                        var priorTitle = existing.Title;
                        OpdbMachineMapper.MergeOpdbFieldsInto(existing, dto, now,
                            dto.OpdbId is not null
                                ? groupTitleCacheReadOnly.GetValueOrDefault(OpdbMachineMapper.ExtractGroupSegment(dto.OpdbId) ?? string.Empty)
                                : null);
                        OpdbV2EnrichmentApplicator.Apply(existing, v2Enrichment);
                        if (!isDryRun)
                        {
                            await _machines.UpsertAsync(existing, ct).ConfigureAwait(false);
                        }
                        titleLookupQueue.Add((existing.Id, existing.PartitionKey, priorTitle, existing.Title, now));
                        editionTokenBases[$"{existing.PartitionKey}/{existing.Id}"] = existing;
                        currentAttributionById.TryAdd(existing.Id, existing.PartitionKey);
                        Interlocked.Increment(ref updated);
                    }
                });

            // Phase (c): sequential title-lookup RMW. Each row is a shared document that maps
            // a normalized title to all machines with that title. Sequential execution is required
            // to avoid the lost-update race described above; the number of distinct titles (~2,400)
            // is small relative to the machine count so the serialization cost is negligible.
            if (!isDryRun)
            {
                foreach (var (machineId, partitionKey, priorTitle, newTitle, now) in titleLookupQueue)
                {
                    await UpdateTitleLookupAsync(machineId, partitionKey, priorTitle, newTitle, now, cancellationToken).ConfigureAwait(false);
                }
            }

            // ── Pass 2 — aliases as editions ────────────────────────────
            // Each alias appends one MachineEdition to its base machine's
            // Editions list, then upserts the base. Aliases whose base is
            // not in the repository are counted as orphaned and logged
            // (typically because the base record was filtered earlier in
            // pass 1 — missing manufacturer, etc.).
            //
            // Per-alias exception isolation: a single malformed alias (bad
            // mapping, transient Cosmos read failure, etc.) MUST NOT abort
            // the remainder of the buffer — the daily catalog refresh
            // shouldn't lose 158 aliases because alias 47 has a corrupt
            // name. Each iteration is wrapped in a try/catch that logs +
            // increments `skipped`; OperationCanceledException bypasses the
            // catch and propagates so caller-driven cancellation still
            // works.
            //
            // Idempotency: re-runs of the sync would otherwise duplicate
            // editions on every pass. The append step removes any existing
            // edition whose `OpdbAliasId` matches the new one (more precise
            // than name-matching, since OPDB can rename an edition without
            // changing its alias ID — the canonical record stays the
            // same). For legacy editions that pre-date this PR (no
            // OpdbAliasId set), fall back to Name match.
            //
            // Note: pass-2 does NOT bump `LastSeenAt` on the base machine.
            // LastSeenAt tracks "OPDB confirmed this base record exists";
            // an alias is a different record and has its own confirmation
            // signal via `OpdbAliasId` on the appended edition.
            var aliasIndex = 0;
            foreach (var aliasDto in aliasBuffer)
            {
                aliasIndex++;
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    if (string.IsNullOrWhiteSpace(aliasDto.OpdbId)) { skipped++; continue; }

                    var baseId = OpdbMachineMapper.GetBaseMachineOpdbId(aliasDto.OpdbId);
                    // Same ShortName → FullName → Name order as Map (stable
                    // partition keys vs pre-V1 Cosmos docs). Do not prefer
                    // V1 short `name` over `fullName`.
                    var manufacturerKeySource = aliasDto.Manufacturer is null
                        ? null
                        : OpdbMachineMapper.ResolveManufacturerKeySource(aliasDto.Manufacturer);
                    if (string.IsNullOrWhiteSpace(baseId) || string.IsNullOrWhiteSpace(manufacturerKeySource))
                    {
                        skipped++;
                        continue;
                    }

                    // Match Play V1 may emit ShortName="" (empty string);
                    // ResolveManufacturerKeySource / FirstNonBlank skip blanks
                    // so NormalizeManufacturerKey is never fed "".
                    var partitionKey = OpdbMachineMapper.NormalizeManufacturerKey(manufacturerKeySource);
                    var baseMachine = await _machines.GetByOpdbIdAsync(baseId, partitionKey, cancellationToken).ConfigureAwait(false);
                    if (baseMachine is null)
                    {
                        aliasesOrphaned++;
                        _logger.LogWarning("OPDB sync: alias '{AliasOpdbId}' has no base machine '{BaseOpdbId}' in repository — orphaned (likely the base was filtered out earlier).",
                            aliasDto.OpdbId, baseId);
                        continue;
                    }

                    var edition = OpdbMachineMapper.MapToEdition(aliasDto);
                    if (edition is null) { skipped++; continue; }

                    baseMachine.Editions.RemoveAll(e =>
                        (!string.IsNullOrWhiteSpace(edition.OpdbAliasId)
                         && string.Equals(e.OpdbAliasId, edition.OpdbAliasId, StringComparison.OrdinalIgnoreCase))
                        || (string.IsNullOrWhiteSpace(e.OpdbAliasId)
                            && string.Equals(e.Name, edition.Name, StringComparison.OrdinalIgnoreCase)));
                    baseMachine.Editions.Add(edition);

                    // Fold the alias edition's name into the base's EditionTokens
                    // so the linker can match a per-edition document (e.g. _70th_)
                    // to this base. Additive + de-duped (case-insensitive).
                    foreach (var token in OpdbMachineMapper.DeriveEditionTokens(edition.Name))
                    {
                        if (!baseMachine.EditionTokens.Contains(token, StringComparer.OrdinalIgnoreCase))
                        {
                            baseMachine.EditionTokens.Add(token);
                        }
                    }

                    if (!isDryRun)
                    {
                        await _machines.UpsertAsync(baseMachine, cancellationToken).ConfigureAwait(false);
                    }

                    // Record the post-fold base so phase (d) writes its edition-qualified
                    // title-lookup rows with the COMPLETE token set (label-derived +
                    // alias-folded, e.g. "70th"). Overwrites the pass-1 reference for the
                    // same id — the pass-2 object carries the folded tokens.
                    editionTokenBases[$"{baseMachine.PartitionKey}/{baseMachine.Id}"] = baseMachine;
                    aliasesAppended++;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception aliasEx)
                {
                    // Broad catch: per-alias failure must not abort the loop; OOM/cancellation
                    // still propagate via the runtime. One malformed alias must not lose 158 others.
                    skipped++;
                    _logger.LogWarning(
                        aliasEx,
                        "OPDB sync: failed to process alias '{AliasOpdbId}'; counted as skipped. Subsequent aliases continue.",
                        aliasDto.OpdbId);
                }

                if (aliasIndex % 50 == 0)
                {
                    _logger.LogInformation(
                        "OPDB sync alias progress: processed {Processed}/{Total} aliases ({Appended} appended, {Orphaned} orphaned, {Skipped} skipped).",
                        aliasIndex, aliasBuffer.Count, aliasesAppended, aliasesOrphaned, skipped);
                }
            }

            // ── Phase (d) — edition-qualified title-lookup rows ─────────────
            // Runs AFTER pass-2 so each base's EditionTokens is complete
            // (label-derived + alias-folded). Writes one lookup row per token
            // keyed NormalizeTitle("{Title} {token}") so a future
            // getMachineByTitle("Godzilla Premium") resolves to the correct
            // base (AB#259, ADR-0032). priorTitle is null — these rows are
            // purely additive and never participate in rename cleanup; the
            // bare-title entry (phase c) owns rename handling. Sequential for
            // the same lost-update-race protection as phase (c). Guarded by
            // !isDryRun so a projection run touches no lookup state.
            if (!isDryRun)
            {
                var editionLookupNow = _timeProvider.GetUtcNow();
                foreach (var baseMachine in editionTokenBases.Values)
                {
                    if (string.IsNullOrWhiteSpace(baseMachine.Title))
                    {
                        continue;
                    }

                    foreach (var token in baseMachine.EditionTokens)
                    {
                        if (string.IsNullOrWhiteSpace(token))
                        {
                            continue;
                        }

                        await UpdateTitleLookupAsync(
                            baseMachine.Id,
                            baseMachine.PartitionKey,
                            priorTitle: null,
                            newTitle: $"{baseMachine.Title} {token}",
                            editionLookupNow,
                            cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            // Phase (e): manufacturer-qualified title-lookup rows.
            // Writes "{mfrToken} {Title}" rows (e.g. "stern godzilla",
            // "jjp toy story 4", "jersey toy story 4") so getMachineByTitle
            // resolves manufacturer-prefixed user queries directly via the
            // fast point-read path instead of falling through to the slow
            // cross-partition fallback query. GetMatchTokens returns one token
            // per natural prefix ("jjp", "jersey", "jack"), producing one row
            // per token — together covering "JJP Toy Story 4", "Jersey Toy
            // Story 4", "Spooky Halloween", etc.
            // priorTitle is null — these rows are purely additive and never
            // participate in rename cleanup (same rationale as phase d).
            // Sequential for the same lost-update-race protection as phases (c) and (d).
            if (!isDryRun)
            {
                _logger.LogInformation(
                    "OPDB sync phase (e): writing manufacturer-qualified lookup rows for {BaseMachineCount} base machines.",
                    editionTokenBases.Count);
                var mfrLookupNow = _timeProvider.GetUtcNow();
                foreach (var baseMachine in editionTokenBases.Values)
                {
                    if (string.IsNullOrWhiteSpace(baseMachine.Title))
                    {
                        continue;
                    }

                    var mfrTokens = OpdbMachineMapper.GetMatchTokens(baseMachine.PartitionKey);
                    foreach (var mfrToken in mfrTokens)
                    {
                        if (string.IsNullOrWhiteSpace(mfrToken))
                        {
                            continue;
                        }

                        try
                        {
                            await UpdateTitleLookupAsync(
                                baseMachine.Id,
                                baseMachine.PartitionKey,
                                priorTitle: null,
                                newTitle: $"{mfrToken} {baseMachine.Title}",
                                mfrLookupNow,
                                cancellationToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(
                                ex,
                                "OPDB sync phase (e): failed to write lookup row '{MfrToken} {Title}' " +
                                "for machine {MachineId}; row absent until next sync " +
                                "(cross-partition fallback still resolves queries).",
                                mfrToken, baseMachine.Title, baseMachine.Id);
                        }
                    }
                }
            }

            // Phase (f): subtitle-superset collision registration.
            // For each pair (shorter-game X, longer-game "X: Subtitle") that belong to
            // DIFFERENT OPDB groups, add the longer machine's entries into the shorter
            // game's lookup row. This causes getMachineByTitle("Iron Maiden") to return
            // "Iron Maiden: Legacy of the Beast" in TitleCollisions — the existing
            // ask-to-clarify rule then fires and the agent never silently grounds the
            // wrong machine. Zero extra runtime query cost: the registration is baked
            // into the lookup row on the read path (one point-read either way; per
            // ADR-0025 § 4 no new cross-partition query is introduced at query time).
            //
            // Runs AFTER phase (e) so all lookup rows exist before we read them here.
            // Sequential by design (same lost-update-race protection as phases c/d/e).
            if (!isDryRun)
            {
                var supersetProfiles = editionTokenBases.Values
                    .Where(m => !string.IsNullOrWhiteSpace(m.Title) && !string.IsNullOrWhiteSpace(m.GroupId))
                    .Select(m => (m.Title!, (string?)m.GroupId))
                    .ToList();

                var supersetCollisions = TitleSupersetCollisionDetector.Detect(supersetProfiles);

                if (supersetCollisions.Count > 0)
                {
                    _logger.LogInformation(
                        "OPDB sync phase (f): registering {Count} title-superset collision pair(s) into lookup rows.",
                        supersetCollisions.Count);

                    var supersetNow = _timeProvider.GetUtcNow();
                    foreach (var collision in supersetCollisions)
                    {
                        try
                        {
                            // Read the longer game's lookup row to get its machine entries.
                            var longerRow = await _titleLookups.GetByTitleAsync(collision.LongerTitle, cancellationToken).ConfigureAwait(false);
                            if (longerRow is null || longerRow.OpdbIds.Count == 0)
                            {
                                _logger.LogWarning(
                                    "OPDB sync phase (f): no lookup row found for longer title '{LongerTitle}' (GroupId {LongerGroupId}); pair skipped.",
                                    collision.LongerTitle, collision.LongerGroupId);
                                continue;
                            }

                            // Enrich both the canonical shorter-title lookup row AND its "&"/"and"
                            // connective variant row(s) (ADR-0070) so a query like
                            // getMachineByTitle("Dungeons and Dragons") resolves on the first
                            // point-read with the exact same TitleCollisions as "Dungeons & Dragons".
                            foreach (var shorterTitle in ExpandLookupTitles(collision.ShorterTitle))
                            {
                                try
                                {
                                    // Read-modify-write the shorter game's lookup row.
                                    var shorterRow = await _titleLookups.GetByTitleAsync(shorterTitle, cancellationToken).ConfigureAwait(false);
                                    if (shorterRow is null)
                                    {
                                        _logger.LogWarning(
                                            "OPDB sync phase (f): no lookup row found for shorter title '{ShorterTitle}' (GroupId {ShorterGroupId}); target row skipped.",
                                            shorterTitle, collision.ShorterGroupId);
                                        continue;
                                    }

                                    // Add each longer-game machine entry; UpsertEntry is idempotent.
                                    for (var i = 0; i < longerRow.OpdbIds.Count; i++)
                                    {
                                        var mfr = longerRow.Manufacturers[i];
                                        IReadOnlyList<string> matchTokens = longerRow.MatchTokens?[i]
                                            ?? OpdbMachineMapper.GetMatchTokens(mfr);
                                        shorterRow.UpsertEntry(longerRow.OpdbIds[i], mfr, matchTokens);
                                    }

                                    shorterRow.LastSyncedUtc = supersetNow;
                                    await _titleLookups.UpsertAsync(shorterRow, cancellationToken).ConfigureAwait(false);

                                    _logger.LogDebug(
                                        "OPDB sync phase (f): registered '{LongerTitle}' ({LongerGroupId}) into lookup row for '{ShorterTitle}'.",
                                        collision.LongerTitle, collision.LongerGroupId, shorterTitle);
                                }
                                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                                {
                                    throw;
                                }
                                catch (Exception ex) when (ex is CosmosException or HttpRequestException
                                                               or OperationCanceledException or InvalidOperationException
                                                               or JsonException)
                                {
                                    _logger.LogWarning(
                                        ex,
                                        "OPDB sync phase (f): failed to register superset collision '{ShorterTitle}' ← '{LongerTitle}'; target row skipped. Will retry on next sync.",
                                        shorterTitle, collision.LongerTitle);
                                }
                            }
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(
                                ex,
                                "OPDB sync phase (f): failed to register superset collision '{ShorterTitle}' ← '{LongerTitle}'; pair skipped. Will retry on next sync.",
                                collision.ShorterTitle, collision.LongerTitle);
                        }
                    }
                }
            }

            // ── Phase (g): stale old-partition cleanup ─────────────────────
            // When OPDB re-attributes a machine to a different manufacturer the
            // upsert pass inserts a fresh copy under the NEW partition — but the
            // OLD-partition copy is left untouched (GetByOpdbIdAsync only reads
            // the CURRENT partition). Phase (g) finds and deletes those orphaned
            // copies so the DocumentLinker's id→machine dictionary never sees
            // duplicate ids (which caused a hard crash — GitHub #814).
            //
            // Self-healing: issues ONE full-catalog cross-partition scan per run
            // (~2.2 k docs / ~3 Cosmos pages live) and compares each row's id +
            // partition against currentAttributionById. Any document whose id is in
            // the map but partition differs is stale and is deleted. This covers:
            //   • re-attributions on this run (new partition, fresh insert)
            //   • a previously failed delete (next run sees UPDATE, still in map)
            //   • any other source of duplicate-id corruption
            // Machines whose id is NOT in the map are untouched.
            //
            // Error posture matches UpdateTitleLookupAsync: transient Cosmos failures
            // are logged at Warning and do not fail the overall sync — any remaining
            // stale copy converges on the next run. OperationCanceledException propagates.
            if (!isDryRun)
            {
                stalePartitionsCleaned = await PurgeStalePartitionCopiesAsync(
                    currentAttributionById, cancellationToken).ConfigureAwait(false);
                if (stalePartitionsCleaned > 0)
                {
                    PinballWizardTelemetry.OpdbSyncStalePartitionsCleaned.Add(stalePartitionsCleaned, modeAttr);
                }
            }
        }
        catch (Exception ex)
        {
            failure = ex;
            PinballWizardTelemetry.OpdbSyncFailed.Add(1, modeAttr);
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
        finally
        {
            stopwatch.Stop();

            // Emit run-totals (counters are monotonic across runs; one
            // observation per metric per run keeps cardinality predictable).
            PinballWizardTelemetry.OpdbSyncFetched.Add(fetched, modeAttr);
            PinballWizardTelemetry.OpdbSyncInserted.Add(inserted, modeAttr);
            PinballWizardTelemetry.OpdbSyncUpdated.Add(updated, modeAttr);
            PinballWizardTelemetry.OpdbSyncSkipped.Add(skipped, modeAttr);
            PinballWizardTelemetry.OpdbSyncDurationMs.Record(stopwatch.Elapsed.TotalMilliseconds, modeAttr);

            // Activity summary tags so a trace inspection shows the run shape
            // without correlating against the metric stream.
            if (activity is not null)
            {
                activity.SetTag("pinwiz.opdb.sync.fetched", fetched);
                activity.SetTag("pinwiz.opdb.sync.inserted", inserted);
                activity.SetTag("pinwiz.opdb.sync.updated", updated);
                activity.SetTag("pinwiz.opdb.sync.skipped", skipped);
                activity.SetTag("pinwiz.opdb.sync.duration_ms", stopwatch.Elapsed.TotalMilliseconds);
            }

            // Write-back to ingestion_sources only on apply runs — dry-run
            // shouldn't update operator-visible "last run" timestamps. A
            // write-back failure must not mask the original sync outcome,
            // hence the inner try/catch.
            if (!isDryRun)
            {
                try
                {
                    await _ingestionSources.RecordRunResultAsync(
                        IngestionSourceIds.Opdb,
                        new IngestionSourceRunResult
                        {
                            RunAt = runStartedAt,
                            Succeeded = failure is null,
                            DocumentsDiscovered = inserted + updated,
                        },
                        cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Cancellation already in flight: skip the write-back AND
                    // let the original cancellation propagate. The trade-off:
                    // a cancelled run does not produce a `lastRunAt` update
                    // or increment `TotalRunFailures`. This is intentional —
                    // cancellation is operator-driven (Ctrl-C, ACA shutdown),
                    // not a sync failure, and shouldn't be visible in the
                    // failure dashboards. To record cancelled runs as
                    // failures, pass CancellationToken.None to RecordRunResultAsync.
                }
                catch (Exception writeBackEx) when (writeBackEx is CosmosException or HttpRequestException
                                                                or OperationCanceledException or IOException
                                                                or InvalidOperationException)
                {
                    // Write-back failure must not mask the original sync outcome — the sync
                    // result is what the caller cares about; lastRunAt lag is recoverable.
                    _logger.LogError(
                        writeBackEx,
                        "OPDB sync completed{State} but recording the run result on " +
                        "ingestion_sources failed; the source's lastRunAt / counters may " +
                        "lag by one run.",
                        failure is null ? string.Empty : " with errors");
                }

                // Per-run history (feature #5a) — a best-effort SECONDARY write alongside the
                // accumulator. A failure here must NOT fail the sync (the run already happened
                // and the accumulator already recorded the outcome); log and swallow.
                try
                {
                    await _scrapeRuns.WriteAsync(
                        new ScrapeRunRecord
                        {
                            SourceId = IngestionSourceIds.Opdb,
                            RunAt = runStartedAt,
                            DurationSeconds = stopwatch.Elapsed.TotalSeconds,
                            Succeeded = failure is null,
                            DocumentsDiscovered = inserted + updated,
                            DocumentsNew = inserted,
                            ErrorMessage = failure?.Message,
                        },
                        cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Cancellation in flight — skip the history write (mirrors the accumulator).
                }
                catch (Exception historyEx)
                {
                    _logger.LogWarning(historyEx,
                        "Failed to write scrape-run history for the OPDB sync; the sync outcome is unaffected.");
                }
            }
        }

        var result = new OpdbSyncResult
        {
            Fetched = fetched,
            Inserted = inserted,
            Updated = updated,
            Skipped = skipped,
            AliasesAppended = aliasesAppended,
            AliasesOrphaned = aliasesOrphaned,
            StalePartitionsCleaned = stalePartitionsCleaned,
            Duration = stopwatch.Elapsed,
        };

        if (isDryRun)
        {
            _logger.LogInformation(
                "OPDB sync complete (DRY RUN — no writes performed) in {ElapsedMs} ms: {Fetched} fetched, would-insert {Inserted}, would-update {Updated}, {Skipped} skipped, {AliasesAppended} aliases-as-editions ({AliasesOrphaned} orphaned).",
                stopwatch.ElapsedMilliseconds, fetched, inserted, updated, skipped, aliasesAppended, aliasesOrphaned);
        }
        else
        {
            _logger.LogInformation(
                "OPDB sync complete in {ElapsedMs} ms: {Fetched} fetched, {Inserted} inserted, {Updated} updated, {Skipped} skipped, {AliasesAppended} aliases-as-editions ({AliasesOrphaned} orphaned), {StalePartitionsCleaned} stale old-partition copies removed (#814).",
                stopwatch.ElapsedMilliseconds, fetched, inserted, updated, skipped, aliasesAppended, aliasesOrphaned, stalePartitionsCleaned);
        }

        return result;
    }

    /// <summary>
    /// Phase (g) implementation: issues a single full-catalog cross-partition scan and
    /// deletes any document whose id is present in <paramref name="currentAttributionById"/>
    /// (id → current partition, built during the upsert pass for every fetched machine)
    /// but whose partition differs — self-healing across re-attributions, previously failed
    /// deletes, and any other source of duplicate-id corruption. See GitHub #814.
    /// </summary>
    /// <remarks>
    /// Error posture matches <see cref="UpdateTitleLookupAsync"/>: transient Cosmos /
    /// network failures are caught and logged at Warning, not rethrown — any remaining
    /// stale copy converges on the next sync run. OperationCanceledException propagates
    /// so a host-stop signal is not swallowed.
    /// </remarks>
    private async Task<int> PurgeStalePartitionCopiesAsync(
        ConcurrentDictionary<string, string> currentAttributionById,
        CancellationToken cancellationToken)
    {
        if (currentAttributionById.IsEmpty)
            return 0;

        var cleaned = 0;
        try
        {
            await foreach (var candidate in _machines.StreamCrossPartitionAsync(
                "SELECT * FROM c",
                null,
                cancellationToken).ConfigureAwait(false))
            {
                if (!currentAttributionById.TryGetValue(candidate.Id, out var currentPartitionKey))
                    continue; // not in this run's catalog — leave alone

                if (string.Equals(candidate.PartitionKey, currentPartitionKey, StringComparison.Ordinal))
                    continue; // already under the correct partition

                try
                {
                    // Clean up stale manufacturer-qualified lookup rows (canonical + "&"/"and"
                    // connective variants, ADR-0070) BEFORE deleting the stale machine copy.
                    // Transient failures defer deleting the stale machine so the next sync
                    // retries automatically; permanently corrupt lookup rows (JsonException /
                    // InvalidOperationException) are logged at warning without blocking stale
                    // machine deletion so duplicate-id cleanup (#814) cannot deadlock.
                    var hasTransientLookupFailure = false;
                    if (!string.IsNullOrWhiteSpace(candidate.Title))
                    {
                        var currentTokens = new HashSet<string>(
                            OpdbMachineMapper.GetMatchTokens(currentPartitionKey),
                            StringComparer.OrdinalIgnoreCase);
                        var purgeNow = _timeProvider.GetUtcNow();

                        foreach (var oldMfrToken in OpdbMachineMapper.GetMatchTokens(candidate.PartitionKey))
                        {
                            if (string.IsNullOrWhiteSpace(oldMfrToken) || currentTokens.Contains(oldMfrToken))
                            {
                                continue;
                            }

                            foreach (var staleLookupTitle in ExpandLookupTitles($"{oldMfrToken} {candidate.Title}"))
                            {
                                var outcome = await RemoveMachineFromLookupTitleAsync(
                                    candidate.Id,
                                    staleLookupTitle,
                                    purgeNow,
                                    contextDescription: $"stale old-partition '{candidate.PartitionKey}' manufacturer lookup '{staleLookupTitle}'",
                                    cancellationToken).ConfigureAwait(false);
                                if (outcome == LookupCleanupOutcome.TransientFailure)
                                {
                                    hasTransientLookupFailure = true;
                                }
                            }
                        }
                    }

                    if (hasTransientLookupFailure)
                    {
                        _logger.LogWarning(
                            "OPDB sync phase (g): one or more stale old-manufacturer lookup cleanups failed transiently " +
                            "for machine {MachineId} (old partition '{OldPartition}'); deferring deletion of " +
                            "stale machine copy so the next sync retries automatically.",
                            candidate.Id, candidate.PartitionKey);
                        continue;
                    }

                    await _machines.DeleteAsync(candidate.Id, candidate.PartitionKey, cancellationToken).ConfigureAwait(false);
                    _logger.LogInformation(
                        "OPDB sync phase (g): deleted stale old-partition copy of machine {MachineId} " +
                        "(old partition '{OldPartition}' → current partition '{CurrentPartition}').",
                        candidate.Id, candidate.PartitionKey, currentPartitionKey);
                    cleaned++;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception deleteEx) when (deleteEx is CosmosException or HttpRequestException
                                                              or InvalidOperationException or JsonException)
                {
                    _logger.LogWarning(
                        deleteEx,
                        "OPDB sync phase (g): failed to clean up stale partition copy {MachineId} from " +
                        "partition '{OldPartition}'; will retry on next sync.",
                        candidate.Id, candidate.PartitionKey);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is CosmosException or HttpRequestException)
        {
            _logger.LogWarning(
                ex,
                "OPDB sync phase (g): full-catalog scan for stale partition copies failed; " +
                "any duplicates will be cleaned up on the next sync run.");
        }
        return cleaned;
    }

    /// <summary>
    /// Maintains the <c>machine_title_lookups</c> materialized view per
    /// ADR-0025 § 4 and ADR-0070 (Option B connective-variant lookup keys).
    /// Two behaviors:
    /// <list type="number">
    ///   <item>Rename — when <paramref name="priorTitle"/> produces any
    ///     normalized key (canonical or <c>&amp;</c>↔<c>and</c> variant)
    ///     not present in <paramref name="newTitle"/>'s expanded key set,
    ///     the <c>(machineId, manufacturer)</c> entry is removed from each
    ///     superseded OLD lookup row (and the row deleted if empty). A pure
    ///     <c>&amp;</c>↔<c>and</c> spelling flip yields an empty difference
    ///     set so neither row is spuriously deleted.</item>
    ///   <item>Always — every NEW lookup row (canonical plus any
    ///     <c>&amp;</c>↔<c>and</c> connective variants from
    ///     <see cref="MachineTitleLookup.GenerateConnectiveVariants"/>) is
    ///     read-modify-written so this machine's entry is present (and the
    ///     LastSyncedUtc audit timestamp refreshed).</item>
    /// </list>
    /// </summary>
    /// <remarks>
    /// Per-key exceptions are caught and logged at warning, not
    /// rethrown — the canonical machine row has already landed by the
    /// time this helper runs, and a stale or missing lookup row is
    /// recoverable by:
    /// <list type="bullet">
    ///   <item><c>MachineGroundingTool.GetMachineByTitleAsync</c>'s
    ///     transitional connective-variant retry and cross-partition
    ///     fallback — the user query still resolves, just slower.</item>
    ///   <item>The next OPDB sync iteration, which RMW's the row and
    ///     converges automatically.</item>
    /// </list>
    /// Cancellation propagates so a host-stop signal isn't swallowed.
    /// </remarks>
    private async Task UpdateTitleLookupAsync(
        string machineId,
        string manufacturer,
        string? priorTitle,
        string newTitle,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(newTitle))
        {
            // OPDB shouldn't ever yield this; the OpdbMachineMapper
            // filters blank-title records into the `skipped` count
            // before reaching this helper. Defensive guard so a future
            // mapper bug doesn't write a lookup row with an empty key.
            _logger.LogWarning(
                "OPDB sync: machine {MachineId} has a blank title at lookup-write time — lookup row not updated.",
                machineId);
            return;
        }

        var newTitles = ExpandLookupTitles(newTitle);
        var newNormalizedKeys = new HashSet<string>(
            newTitles.Select(MachineTitleLookup.NormalizeTitle),
            StringComparer.Ordinal);

        // Rename detection: remove the machine entry from any prior canonical
        // or connective-variant key not retained by the new title's key set.
        if (!string.IsNullOrWhiteSpace(priorTitle))
        {
            foreach (var oldTitle in ExpandLookupTitles(priorTitle))
            {
                var oldNormalized = MachineTitleLookup.NormalizeTitle(oldTitle);
                if (newNormalizedKeys.Contains(oldNormalized))
                {
                    continue;
                }

                await RemoveMachineFromLookupTitleAsync(
                    machineId,
                    oldTitle,
                    now,
                    contextDescription: $"prior title '{oldTitle}' → new title '{newTitle}'",
                    cancellationToken).ConfigureAwait(false);
            }
        }

        // Upsert each NEW lookup row (canonical + any "&" ↔ "and" connective
        // variants; read-modify-write so multiple machines sharing a normalized
        // title coexist as parallel entries on the same row).
        var matchTokens = OpdbMachineMapper.GetMatchTokens(manufacturer);
        foreach (var targetTitle in newTitles)
        {
            var targetNormalized = MachineTitleLookup.NormalizeTitle(targetTitle);
            try
            {
                var lookup = await _titleLookups.GetByTitleAsync(targetTitle, cancellationToken).ConfigureAwait(false);
                lookup ??= new MachineTitleLookup
                {
                    Id = targetNormalized,
                    PartitionKey = targetNormalized,
                };
                lookup.UpsertEntry(machineId, manufacturer, matchTokens);
                lookup.LastSyncedUtc = now;
                await _titleLookups.UpsertAsync(lookup, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is CosmosException or HttpRequestException
                                           or OperationCanceledException or InvalidOperationException
                                           or JsonException)
            {
                // New-lookup upsert: transient Cosmos or network failure. The cross-partition
                // fallback in MachineGroundingTool resolves queries until the next sync.
                _logger.LogWarning(
                    ex,
                    "OPDB sync: failed to update title lookup row for machine {MachineId} title '{Title}'. The cross-partition fallback in MachineGroundingTool will resolve queries for this title until the next sync repopulates the lookup.",
                    machineId, targetTitle);
            }
        }
    }

    private enum LookupCleanupOutcome
    {
        Cleaned,
        TransientFailure,
        CorruptRowSkipped,
    }

    private async Task<LookupCleanupOutcome> RemoveMachineFromLookupTitleAsync(
        string machineId,
        string lookupTitle,
        DateTimeOffset now,
        string contextDescription,
        CancellationToken cancellationToken)
    {
        try
        {
            var oldLookup = await _titleLookups.GetByTitleAsync(lookupTitle, cancellationToken).ConfigureAwait(false);
            if (oldLookup is not null && oldLookup.RemoveEntry(machineId))
            {
                if (oldLookup.OpdbIds.Count == 0)
                {
                    await _titleLookups.DeleteByTitleAsync(lookupTitle, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    oldLookup.LastSyncedUtc = now;
                    await _titleLookups.UpsertAsync(oldLookup, cancellationToken).ConfigureAwait(false);
                }
            }

            return LookupCleanupOutcome.Cleaned;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is CosmosException or HttpRequestException or OperationCanceledException)
        {
            // Transient Cosmos/network failure: return TransientFailure so Phase (g)
            // defers deleting the stale machine copy and retries on the next sync.
            _logger.LogWarning(
                ex,
                "OPDB sync: failed to clean up old title lookup row for machine {MachineId} ({Context}). The stale entry will produce a logged-warning fallback in MachineGroundingTool until the next sync repopulates the row.",
                machineId, contextDescription);
            return LookupCleanupOutcome.TransientFailure;
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException)
        {
            // Malformed/corrupted Cosmos lookup row: log loudly without aborting the
            // sync and without deadlocking Phase (g) duplicate-id machine deletion.
            _logger.LogWarning(
                ex,
                "OPDB sync: skipped corrupted old title lookup row for machine {MachineId} ({Context}); manual inspection or row deletion may be required.",
                machineId, contextDescription);
            return LookupCleanupOutcome.CorruptRowSkipped;
        }
    }

    private static List<string> ExpandLookupTitles(string title)
    {
        var titles = new List<string>(3) { title };
        var seenNormalized = new HashSet<string>(StringComparer.Ordinal)
        {
            MachineTitleLookup.NormalizeTitle(title),
        };

        titles.AddRange(
            MachineTitleLookup.GenerateConnectiveVariants(title)
                .Where(variant => seenNormalized.Add(MachineTitleLookup.NormalizeTitle(variant))));

        return titles;
    }

    /// <summary>
    /// Resolves the clean franchise title for an OPDB record's group
    /// segment (ADR-0029 D1), memoized per run. Returns null when there
    /// is no derivable segment, no group record (OPDB 404 / non-group),
    /// the group name is blank, or the per-segment fetch fails — in every
    /// such case the caller (<see cref="OpdbMachineMapper.Map"/>) falls
    /// back to the record's own name/opdbId, exactly as before this
    /// feature. A failed or empty lookup is cached as null so a segment
    /// is fetched at most once per run.
    /// </summary>
    /// <remarks>
    /// Best-effort by design: a transient OPDB failure on the group
    /// endpoint MUST NOT abort the catalog refresh — it only means the
    /// affected records keep their edition-suffixed title until the next
    /// sync (the documented D1 degradation). Cancellation propagates so a
    /// host-stop signal still works.
    /// </remarks>
    private async Task<string?> ResolveGroupTitleAsync(
        string? opdbId,
        Dictionary<string, string?> cache,
        CancellationToken cancellationToken)
    {
        var segment = string.IsNullOrWhiteSpace(opdbId)
            ? null
            : OpdbMachineMapper.ExtractGroupSegment(opdbId);
        if (segment is null)
        {
            return null;
        }

        if (cache.TryGetValue(segment, out var cached))
        {
            return cached;
        }

        string? resolved = null;
        try
        {
            // GetMachineGroupTitleAsync consults the export-seeded /
            // on-disk group-title cache first. After StreamAllMachinesAsync
            // the Match Play V1 machineGroups array is already in memory,
            // so this is typically zero HTTP.
            resolved = await _client.GetMachineGroupTitleAsync(segment, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            // Warning (not debug): a 5xx / rate-limit / network failure is
            // actionable — a systematic OPDB outage during a cold-cache sync
            // would otherwise silently degrade every group's title with no
            // operator-visible signal. (404s never reach here — the client
            // returns null for those.)
            _logger.LogWarning(
                ex,
                "OPDB sync: group-title HTTP request failed for segment {Segment} (status {Status}); records in this group keep their edition-suffixed title until the next sync.",
                segment,
                ex.StatusCode);
            resolved = null;
        }
        catch (Exception ex)
        {
            // Best-effort: log at debug (not warning) — a missing group
            // title is an expected, non-actionable degradation for
            // singletons, not an operational fault.
            _logger.LogDebug(
                ex,
                "OPDB sync: group-title lookup failed for segment {Segment}; records in this group keep their edition-suffixed title until the next sync.",
                segment);
            resolved = null;
        }

        cache[segment] = resolved;
        return resolved;
    }
}
