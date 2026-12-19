using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using PinballWizard.Application.Ai.Citations;
using PinballWizard.Application.Findability;
using PinballWizard.Application.Observability;
using PinballWizard.Application.Persistence;
using PinballWizard.Core.Domain;

namespace PinballWizard.Application.Ai.Tools;

// Foundry function tool exposed to all four Wave-2 agents per ADR-0014.
// The Microsoft Agent Framework's AIFunctionFactory.Create wraps the
// GetMachineByTitleAsync method into an AIFunction that the agent can
// invoke on demand; [Description] attributes flow into the JSON-Schema
// the model sees, so the agent prompt does not need to repeat the
// argument shape.
//
// PR 5 of the Cosmos for User Delight track (ADR-0025 § 4) replaced
// the cross-partition `STRINGEQUALS` query in this tool with a two-
// point-read path: first the `machine_title_lookups` materialized
// view to resolve title → (opdb_id, manufacturer), then the `machines`
// container to fetch the actual record. The original cross-partition
// query survives as a logged-warning fallback for the unmigrated-
// lookup case (post-deploy backfill pending, transient lookup-write
// failure during OPDB sync, etc.) so the tool degrades gracefully
// rather than refusing to answer.
//
// S5 (ADR-0029): after resolving the primary machine, if it carries a
// GroupId the tool fetches all sibling base-machine records sharing the
// same leading OPDB segment and includes them in the returned DTO.
// Siblings let the agent ask one targeted clarifying question
// (2–3 options) when the question is version-dependent (repair /
// rules-detail / price) without fabricating edition differences.
public sealed class MachineGroundingTool
{
    private readonly IMachineRepository _machines;
    private readonly IMachineTitleLookupRepository _titleLookups;
    private readonly ILogger<MachineGroundingTool> _logger;
    private readonly IRetrievalCitationMetadataSink? _metadataSink;

    // IMachineSearchIndex? is optional: it is null when AI Search is not configured
    // (local dev without AI Search endpoint, or hosts that only wire Cosmos). When
    // null the forgiving-resolution step falls straight through to the Cosmos
    // SearchByTitleContainsAsync fallback — same behavior as before phase 2b.
    // When non-null the AI Search path runs first; Cosmos CONTAINS is retained as
    // a safety net only for transport failures (never for honest misses). Mirrors
    // the IAgentPromptOverrideRepository? optional-injection pattern.
    private readonly IMachineSearchIndex? _machineSearchIndex;

    public MachineGroundingTool(
        IMachineRepository machines,
        IMachineTitleLookupRepository titleLookups,
        ILogger<MachineGroundingTool> logger,
        IMachineSearchIndex? machineSearchIndex = null,
        IRetrievalCitationMetadataSink? metadataSink = null)
    {
        ArgumentNullException.ThrowIfNull(machines);
        ArgumentNullException.ThrowIfNull(titleLookups);
        ArgumentNullException.ThrowIfNull(logger);
        _machines = machines;
        _titleLookups = titleLookups;
        _logger = logger;
        _machineSearchIndex = machineSearchIndex;
        _metadataSink = metadataSink;
    }

    // Tool tag value emitted on `pinwiz.ai.tool_duration_ms` and (when the
    // tool gains a catch boundary) `pinwiz.ai.tool_errors_total`. Matches
    // the JSON-Schema function name the Microsoft Agent Framework derives
    // from this method, so dashboards and prompts agree on the label.
    internal const string ToolTagValue = "getMachineByTitle";

    // Stop-words filtered out before token-overlap scoring in
    // RefusalRecoveryService. Kept here (not in the recovery service)
    // because this class is the canonical tokenization authority for
    // machine-title lookups — both the grounding tool and the recovery
    // service operate on the same vocabulary.
    // Lowercase only; TokenizeForOverlap lowercases input before splitting.
    internal static readonly HashSet<string> TokenStopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "and", "or", "of", "in", "on", "at", "to",
        "for", "with", "by", "from", "is", "it", "its", "this", "that",
        "my", "me", "i", "what", "how", "when", "where", "which", "who",
        "can", "could", "would", "should", "will", "do", "does", "did",
        "be", "been", "was", "were", "are", "am", "has", "have", "had",
        "not", "no", "but", "if", "as", "so", "up", "out", "about",
        "into", "than", "more", "other", "after", "before", "just",
        "tell", "know", "get", "give", "show", "find", "want",
    };

    // Tokenizes a free-text string for overlap scoring against machine
    // titles. Returns normalized, meaningful tokens — stop-words and
    // single-character tokens are excluded. Numerics are retained (e.g.,
    // "007", "2001") because they are often load-bearing in machine names.
    //
    // Splitting on whitespace and common punctuation (',', '.', '!', '?',
    // '(', ')', '-', '/', '\'', '"') produces tokens that match the
    // subword vocabulary of typical machine titles.
    //
    // `internal` (not private) so RefusalRecoveryService and tests can
    // share the exact same tokenizer without duplicating the logic.
    internal static IReadOnlyList<string> TokenizeForOverlap(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];

        var lower = text.ToLowerInvariant();

        // Split on whitespace and punctuation.
        var raw = lower.Split(
            [' ', '\t', ',', '.', '!', '?', '(', ')', '-', '/', '\'', '"', ':', ';'],
            StringSplitOptions.RemoveEmptyEntries);

        var result = new List<string>(raw.Length);
        foreach (var tok in raw)
        {
            if (tok.Length <= 1) continue;
            if (TokenStopWords.Contains(tok)) continue;
            result.Add(tok);
        }

        return result;
    }

    // Scores a collision-row entry (stored MatchTokens) against tokens extracted
    // from the user-supplied title string. Returns an integer score: +1 per
    // titleToken that appears in matchTokens (each titleToken counted at most
    // once per entry). Zero means no signal — when all entries tie at zero (e.g.
    // bare "Godzilla"), the content-intrinsic tie-break in
    // ResolveContentIntrinsicTieBreakAsync resolves the winner by completeness
    // and recency instead of insertion order (ADR-0049 Phase 1).
    //
    // Using the stored MatchTokens (e.g. ["jjp", "jersey", "jack"]) rather than
    // the raw manufacturer key ("jjp") means expanded display names like
    // "Jersey Jack Pirates" now resolve correctly to JJP entries.
    internal static int ScoreEntryAgainstTokens(
        IReadOnlyList<string> matchTokens,
        IReadOnlyList<string> titleTokens)
    {
        var score = 0;
        foreach (var token in titleTokens)
        {
            foreach (var matchToken in matchTokens)
            {
                if (string.Equals(token, matchToken, StringComparison.Ordinal))
                {
                    score++;
                    break; // count each titleToken at most once per entry
                }
            }
        }
        return score;
    }

    [Description("Look up a pinball machine by its title (case-insensitive). Returns the manufacturer, year, themes, designers, editions, OPDB source URL, and — when the machine belongs to a multi-edition group — sibling base-machine records sharing the same OPDB group AND manufacturer (Pro/Premium/LE) so the agent can ask a targeted clarifying question for version-dependent topics. The response may also include TitleCollisions: franchise-title collisions that are NOT same-manufacturer editions — (a) different OPDB groups (Sega Godzilla 1998 vs Stern Godzilla 2021), (b) same OPDB group segment but a different manufacturer / remake (Cactus Canyon Bally 1998 vs Chicago Gaming 2022, both group G4835), or (c) subtitle-superset across groups (Iron Maiden 1981 vs Iron Maiden: Legacy of the Beast 2018). When TitleCollisions is non-empty: if the user gave a qualifier (manufacturer, year, or full subtitle), ground definitively on that game; otherwise ask ONE targeted clarifying question naming 2–3 candidates (manufacturer + year/subtitle where they differ) before answering. Returns null if no machine matches the title.")]
    public async Task<MachineGroundingDto?> GetMachineByTitleAsync(
        [Description("The pinball-machine title to look up, case-insensitive. Include the manufacturer name if the user stated it (for example: 'Stern Godzilla', 'Foo Fighters', 'Attack from Mars Remake'). The manufacturer qualifier resolves ambiguity when multiple machines share the same franchise title (e.g. Sega vs Stern Godzilla). Keep the FULL game title, including any subtitle after a colon — a subtitle denotes a DISTINCT game, not an edition: pass 'Iron Maiden: Legacy of the Beast' (2018), NOT 'Iron Maiden' (the 1981 game); 'Transformers: More Than Meets the Eye', NOT 'Transformers'. Only Pro/Premium/LE/Standard are edition suffixes to omit on an initial lookup — those are surfaced via the returned Siblings list. When re-calling to resolve a specific edition named by the user, include the edition qualifier (e.g. 'Godzilla Premium', 'Attack from Mars Remake').")] string title,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var stopwatch = Stopwatch.StartNew();
        try
        {
            // Point-read path per ADR-0025 § 4 — `machine_title_lookups`
            // resolves title → (opdb_id, manufacturer), then `machines`
            // is point-read by (id, partitionKey). Two ~5ms reads vs the
            // pre-PR-5 ~50-150ms cross-partition query.
            var lookup = await _titleLookups.GetByTitleAsync(title, cancellationToken).ConfigureAwait(false);

            // Prefix-strip retry: the agent's [Description] instructs the LLM to
            // include both the manufacturer AND edition qualifier when re-calling for
            // a specific edition (e.g. "Stern Godzilla Premium"). However, the sync
            // service writes rows keyed on bare titles ("godzilla premium") and on
            // common manufacturer-prefixed titles ("stern godzilla", "godzilla") —
            // it does NOT write "{mfr} {title} {edition}" rows because the
            // combinatorial write amplification would be large (N mfr × M editions).
            // So "stern godzilla premium" is a 404 on the first point-read.
            //
            // Recovery: strip the leading whitespace-delimited token and retry
            // exactly once, stopping on the first hit. The remainder must have ≥ 2
            // tokens after stripping so we avoid degenerate single-word collisions
            // (e.g. "godzilla premium" → "premium" must NOT be tried).
            // One retry is one ~5ms point-read, only on misses.
            //
            // WHY exactly 1 strip (not 2): OPDB sync phase (e) writes
            // manufacturer-prefix rows keyed "{singleMfrToken} {Title}" for every
            // machine. Allowing strip=2 means a longer query like "Pokemon by Stern
            // Pinball" (4 tokens) can strip two leading tokens and land on "stern
            // pinball" — a real phase-(e) row for Stern's machine titled "Pinball"
            // — causing a false match and wrong grounding. Limiting to 1 strip
            // ensures only the immediate leading manufacturer token is peeled off,
            // which is the sole intended use case ("Stern Godzilla Premium" →
            // strip "Stern" → "godzilla premium" hits the edition-lookup row).
            //
            // Scoring after a retry hit uses tokens from the ORIGINAL full title so
            // "stern" still scores manufacturer matchTokens correctly — the stripped
            // key is only the lookup address, not the scoring input.
            if (lookup is null || lookup.OpdbIds.Count == 0)
            {
                // A non-null row with empty OpdbIds is a miss for retry purposes —
                // null it so the loop condition fires for it too.
                lookup = null;

                // "&" ↔ "and" variant retry — a cheap point-read on the same fast
                // path. OPDB stores titles with a literal ampersand ("Dungeons &
                // Dragons", "Willy Wonka & The Chocolate Factory"), but users type
                // "and". NormalizeTitle does NOT canonicalize the connective, so the
                // literal spelling misses. Try the alternate spelling(s) before the
                // more expensive prefix-strip / fuzzy paths. Scoring below still uses
                // the ORIGINAL title tokens, so a manufacturer qualifier in the
                // user's phrasing continues to resolve collisions correctly.
                foreach (var variant in GenerateConnectiveVariants(title))
                {
                    var variantLookup = await _titleLookups.GetByTitleAsync(variant, cancellationToken).ConfigureAwait(false);
                    if (variantLookup is not null && variantLookup.OpdbIds.Count > 0)
                    {
                        lookup = variantLookup;
                        _logger.LogDebug(
                            "MachineGroundingTool: '&'/'and' variant retry hit on '{Variant}' (original: '{OriginalTitle}').",
                            variant, title);
                        break;
                    }
                }

                if (lookup is null)
                {
                    var normalizedTokens = MachineTitleLookup.NormalizeTitle(title)
                        .Split(' ', StringSplitOptions.RemoveEmptyEntries);

                    for (var strip = 1; strip <= 1 && lookup is null; strip++)
                    {
                        var remaining = normalizedTokens.Length - strip;
                        if (remaining < 2)
                            break;

                        var retryKey = string.Join(" ", normalizedTokens, strip, remaining);
                        lookup = await _titleLookups.GetByTitleAsync(retryKey, cancellationToken).ConfigureAwait(false);
                        if (lookup is not null && lookup.OpdbIds.Count > 0)
                        {
                            _logger.LogDebug(
                                "MachineGroundingTool: prefix-strip retry hit on '{RetryKey}' (original: '{OriginalTitle}', strips={Strip}).",
                                retryKey, title, strip);
                        }
                        else
                        {
                            lookup = null; // treat empty OpdbIds as a miss so the loop continues
                        }
                    }
                }
            }

            Machine? match = null;
            var lookupHit = lookup is not null && lookup.OpdbIds.Count > 0;
            // Track which lookup row resolved the match so TitleCollisions can
            // read the other entries in that row after the primary is resolved.
            // Only the lookup-row path populates TitleCollisions; the cross-
            // partition fallback path cannot — it has no row to inspect.
            MachineTitleLookup? resolvedLookup = null;
            int resolvedLookupBestIdx = 0;

            // Guard: OpdbIds, Manufacturers, and (when present) MatchTokens must all
            // be the same length (maintained by UpsertEntry / RemoveEntry). A mismatch
            // indicates data corruption (direct Cosmos edit, buggy migration, or partial
            // write). Degrade to the cross-partition fallback so the user query still
            // resolves; the next OPDB sync will rewrite the row correctly.
            if (lookupHit)
            {
                var matchTokensLengthOk = lookup!.MatchTokens is null
                    || lookup.MatchTokens.Count == lookup.OpdbIds.Count;

                if (lookup.OpdbIds.Count != lookup.Manufacturers.Count || !matchTokensLengthOk)
                {
                    _logger.LogWarning(
                        "MachineGroundingTool: lookup row for '{Title}' has mismatched array lengths — OpdbIds={OpdbCount}, Manufacturers={ManufacturerCount}, MatchTokens={MatchTokensCount}. Possible data corruption. Falling back to cross-partition query. Re-run OPDB sync to remediate.",
                        title,
                        lookup.OpdbIds.Count,
                        lookup.Manufacturers.Count,
                        lookup.MatchTokens?.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null");
                    lookupHit = false;
                }
            }

            if (lookupHit)
            {
                // Phase 1: score every collision-row entry against tokens extracted
                // from the input title. MatchTokens (e.g. ["jjp", "jersey", "jack"])
                // are used when available so expanded display names ("Jersey Jack
                // Pirates") resolve correctly. Null fallback uses the raw manufacturer
                // key as a single-element list — backward-compatible for rows written
                // before MatchTokens was introduced.
                var titleTokens = TokenizeForOverlap(title);
                var scores = new int[lookup!.OpdbIds.Count];
                for (var i = 0; i < lookup.OpdbIds.Count; i++)
                {
                    scores[i] = ScoreEntryAgainstTokens(
                        lookup.MatchTokens?[i] ?? [lookup.Manufacturers[i]],
                        titleTokens);
                }

                // Phase 2: collect all entries tied at the best score. An unambiguous
                // winner (exactly one entry at the top score) takes the fast path
                // (single point-read). A tie — including the all-zero bare-franchise
                // case (e.g. bare "Godzilla") — goes to the content-intrinsic
                // tie-break instead of insertion order (ADR-0049 Phase 1).
                var bestScore = 0;
                foreach (var s in scores)
                    if (s > bestScore) bestScore = s;

                var tiedIndices = new List<int>(lookup.OpdbIds.Count);
                for (var i = 0; i < scores.Length; i++)
                    if (scores[i] == bestScore) tiedIndices.Add(i);

                int bestIdx;
                Machine? tieBreakWinner = null;

                if (tiedIndices.Count == 1)
                {
                    // No tie — unambiguous winner on token-overlap signal.
                    bestIdx = tiedIndices[0];
                }
                else
                {
                    // Multiple entries share the best score. Resolve by fetching the
                    // tied candidates and ranking them on content-intrinsic signals
                    // (completeness then recency) instead of write order (ADR-0049).
                    (bestIdx, tieBreakWinner) = await ResolveContentIntrinsicTieBreakAsync(
                        lookup, tiedIndices, cancellationToken).ConfigureAwait(false);
                }

                var opdbId = lookup.OpdbIds[bestIdx];
                var manufacturer = lookup.Manufacturers[bestIdx];
                // Reuse the Machine fetched during tie-break resolution to avoid a
                // redundant point-read on the bare-franchise-collision path.
                match = tieBreakWinner ?? await _machines.GetByOpdbIdAsync(opdbId, manufacturer, cancellationToken).ConfigureAwait(false);
                if (match is not null)
                {
                    resolvedLookup = lookup;
                    resolvedLookupBestIdx = bestIdx;
                }

                if (match is null)
                {
                    _logger.LogWarning(
                        "MachineGroundingTool: lookup '{Title}' pointed at opdb_id '{OpdbId}' / manufacturer '{Manufacturer}' (score={Score}) but the machine row is missing. Falling back to cross-partition QueryByTitleAsync. Stale lookup will self-correct on the next OPDB sync.",
                        title, opdbId, manufacturer, bestScore);
                }
            }

            if (match is null)
            {
                // Cross-partition fallback — the pre-PR-5 path. Retained
                // so the tool degrades gracefully when:
                //   • The lookup container hasn't been backfilled yet
                //     (post-deploy, before the first OPDB sync runs).
                //   • A transient lookup-write failure during OPDB sync
                //     left a gap.
                //   • A title-rename happened between the lookup read
                //     and the machine read (rare race).
                // If a fallback fires AND the lookup row was missing
                // entirely (not stale), log a warning so operators see
                // the gap and can decide whether to re-run the OPDB
                // sync. A stale lookup (lookupHit=true but machine row
                // gone) was already logged above — don't double-log.
                await foreach (var machine in _machines.QueryByTitleAsync(title, cancellationToken).ConfigureAwait(false))
                {
                    match = machine;
                    break;
                }

                if (match is not null && !lookupHit)
                {
                    _logger.LogWarning(
                        "MachineGroundingTool: title '{Title}' resolved via fallback cross-partition query because the lookup row is missing. Operator action: confirm OPDB sync has run since the last deploy. The lookup will populate on the next sync.",
                        title);
                }
            }

            // Forgiving-resolution fallback (ADR-0048). Every exact path missed —
            // point-read, '&'/'and' variant, prefix-strip, and the cross-partition
            // STRINGEQUALS query. Before giving up, substring-search machine titles
            // by the query's most distinctive tokens so nickname / partial-title
            // queries ("Wonka" → "Willy Wonka & The Chocolate Factory") resolve
            // instead of silently refusing. When the fuzzy match is ambiguous across
            // OPDB groups, the losing groups are surfaced as TitleCollisions so the
            // agent asks a clarifying question rather than guessing.
            IReadOnlyList<MachineSiblingGroundingDto> fuzzyTitleCollisions = [];
            if (match is null)
            {
                var fuzzy = await ResolveFuzzyByTitleAsync(title, cancellationToken).ConfigureAwait(false);
                if (fuzzy is not null)
                {
                    match = fuzzy.Value.Primary;
                    fuzzyTitleCollisions = fuzzy.Value.Collisions;
                    _logger.LogDebug(
                        "MachineGroundingTool: forgiving fuzzy fallback resolved '{Title}' to '{ResolvedTitle}' ({OpdbId}); {CollisionCount} cross-group collision(s).",
                        title, match.Title, match.Id, fuzzyTitleCollisions.Count);
                }
            }

            if (match is null)
            {
                _logger.LogDebug("MachineGroundingTool: no match for title '{Title}'.", title);
                return null;
            }

            var editions = ProjectEditions(match.Editions);

            // S5 (ADR-0029): fetch sibling base records when the resolved
            // machine has a GroupId. Siblings let the agent ask a single
            // targeted clarifying question (2–3 options max) for version-
            // dependent questions without fabricating edition differences.
            // Best-effort: a failure here must NOT abort the primary answer.
            var siblings = await ResolveSiblingsAsync(match, cancellationToken).ConfigureAwait(false);

            // Cross-group collision resolution (ADR-0029 follow-up 2026-06-10):
            // when the lookup row has multiple entries beyond the resolved match,
            // those are machines from DIFFERENT OPDB groups sharing the same
            // franchise title. Surface them so the agent can ask one targeted
            // clarifying question (manufacturer + year) for version-dependent
            // questions. Only populated via the lookup-row path.
            var titleCollisions = await ResolveTitleCollisionsAsync(
                match, resolvedLookup, resolvedLookupBestIdx, cancellationToken).ConfigureAwait(false);

            // The lookup-row path (resolvedLookup) and the fuzzy fallback are
            // mutually exclusive — fuzzy only runs when no lookup row resolved the
            // match — so at most one of these is non-empty.
            var effectiveCollisions = titleCollisions.Count > 0 ? titleCollisions : fuzzyTitleCollisions;

            // Thread the machine's OPDB-sync freshness (Machine.LastSeenAt = the last time
            // OpdbSyncService refreshed this record from opdb.org) to the citation surface
            // out-of-band. Freshness timestamps must stay model-invisible (see
            // RetrievalCitationMetadata remarks — the model must never meta-reason on them),
            // so we use the same side channel as corpus freshness rather than a DTO field.
            // Keyed by OpdbSourceUrl, which is the machine citation's SourceUrl in
            // ToolTraceCitationExtractor.AddCitationFromGroundingDto.
            if (!string.IsNullOrEmpty(match.OpdbSourceUrl))
            {
                // default(DateTimeOffset) = a record that predates LastSeenAt (never synced) —
                // surface it as null freshness ("freshness unknown") rather than a misleading
                // "synced ~2000 years ago" badge from DateTimeOffset.MinValue.
                DateTimeOffset? lastSynced = match.LastSeenAt == default ? null : match.LastSeenAt;
                _metadataSink?.Record(
                    match.OpdbSourceUrl,
                    new RetrievalCitationMetadata(LastScrapedUtc: lastSynced, RelevanceScore: null));
            }

            return new MachineGroundingDto(
                OpdbId: match.Id,
                Title: match.Title,
                Manufacturer: match.ManufacturerDisplayName,
                Year: match.Year,
                Themes: match.Themes.AsReadOnly(),
                Designers: match.Designers.AsReadOnly(),
                OpdbSourceUrl: match.OpdbSourceUrl,
                Editions: editions,
                GroupId: match.GroupId,
                Siblings: siblings,
                TitleCollisions: effectiveCollisions);
        }
        finally
        {
            stopwatch.Stop();
            PinballWizardTelemetry.AiToolDurationMs.Record(
                stopwatch.Elapsed.TotalMilliseconds,
                new KeyValuePair<string, object?>("tool", ToolTagValue));
        }
    }

    private async Task<IReadOnlyList<MachineSiblingGroundingDto>> ResolveSiblingsAsync(
        Machine primary,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(primary.GroupId))
            return [];

        var siblings = new List<MachineSiblingGroundingDto>();
        try
        {
            await foreach (var sibling in _machines
                .GetSiblingsByGroupIdAsync(primary.GroupId, cancellationToken)
                .ConfigureAwait(false))
            {
                // Exclude the primary machine from the sibling list —
                // the caller already has it as the top-level result.
                if (sibling.Id == primary.Id)
                    continue;

                // Same OPDB group segment + different manufacturer is a remake
                // collision (Cactus Canyon Bally vs CGC, #718), not a Pro/Premium
                // edition. Those surface via TitleCollisions; keep Siblings for
                // same-manufacturer edition families only.
                if (!string.Equals(sibling.PartitionKey, primary.PartitionKey, StringComparison.OrdinalIgnoreCase))
                    continue;

                siblings.Add(new MachineSiblingGroundingDto(
                    OpdbId: sibling.Id,
                    Title: sibling.Title,
                    Year: sibling.Year,
                    Editions: ProjectEditions(sibling.Editions),
                    // EditionLabel + EditionTokens (Task 7, AB#259) let the
                    // Wizard name a sibling's edition and match a user-named
                    // edition to the right base for R2/R3 reasoning.
                    EditionLabel: sibling.EditionLabel,
                    EditionTokens: sibling.EditionTokens.AsReadOnly()));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Sibling fetch is best-effort. A Cosmos failure here must
            // not prevent the agent from grounding the primary machine —
            // it degrades to single-machine mode (no clarifying question
            // for version-dependent topics). Logged at Warning + metered
            // so the gap surfaces on dashboards without polluting Error
            // budgets (invariant #17).
            _logger.LogWarning(ex,
                "MachineGroundingTool: sibling fetch for GroupId '{GroupId}' (primary '{OpdbId}') failed. Returning empty sibling list.",
                primary.GroupId, primary.Id);

            PinballWizardTelemetry.AiToolErrors.Add(
                1,
                new KeyValuePair<string, object?>("tool", ToolTagValue),
                new KeyValuePair<string, object?>("reason", "siblings_unavailable"));
        }

        return siblings;
    }

    // Fetches machines that share the franchise title but are NOT edition
    // siblings of the resolved primary — the other lookup-row entries that
    // were not scored as the best match.
    //
    // Exclusion rules (skip when any hold):
    //   • The entry IS the resolved match (same opdbId / same bestIdx).
    //   • Same GroupId AND same manufacturer (PartitionKey) — true
    //     Pro/Premium/LE edition siblings already reachable via Siblings.
    //     Same-group remakes from a DIFFERENT manufacturer (Cactus Canyon
    //     Bally 1998 vs CGC 2022 share OPDB group segment G4835, #718) are
    //     NOT editions — surface them here so the agent clarifies.
    //
    // Failures fetching a collision machine are silently skipped (logged
    // at Debug) so a stale/missing machine row does not poison the list or
    // abort the primary result. TitleCollisions is best-effort.
    private async Task<IReadOnlyList<MachineSiblingGroundingDto>> ResolveTitleCollisionsAsync(
        Machine primary,
        MachineTitleLookup? resolvedLookup,
        int bestIdx,
        CancellationToken cancellationToken)
    {
        // No lookup row means we came in via the cross-partition fallback.
        // TitleCollisions is not available without a row.
        if (resolvedLookup is null || resolvedLookup.OpdbIds.Count <= 1)
            return [];

        var collisions = new List<MachineSiblingGroundingDto>();
        for (var i = 0; i < resolvedLookup.OpdbIds.Count; i++)
        {
            if (i == bestIdx)
                continue; // this is the resolved match itself

            var opdbId = resolvedLookup.OpdbIds[i];
            var manufacturer = resolvedLookup.Manufacturers[i];

            try
            {
                var candidate = await _machines.GetByOpdbIdAsync(opdbId, manufacturer, cancellationToken).ConfigureAwait(false);
                if (candidate is null)
                {
                    // Promoted Debug → Warning (invariant #17 audit 2026-06-12):
                    // a stale lookup row pointing to a missing machine is a
                    // degraded path — the agent cannot offer this collision
                    // candidate in its disambiguation question. Will self-heal
                    // on the next OPDB sync.
                    _logger.LogWarning(
                        "MachineGroundingTool: TitleCollisions candidate opdb_id '{OpdbId}' / manufacturer '{Manufacturer}' not found — skipping. Stale lookup will self-correct on the next OPDB sync.",
                        opdbId, manufacturer);
                    continue;
                }

                // Same-group + same-manufacturer → edition sibling (Siblings).
                // Same-group + different manufacturer → remake collision (#718).
                // Different GroupId → classic cross-group collision (Godzilla).
                if (!string.IsNullOrEmpty(candidate.GroupId)
                    && string.Equals(candidate.GroupId, primary.GroupId, StringComparison.Ordinal)
                    && string.Equals(candidate.PartitionKey, primary.PartitionKey, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                collisions.Add(new MachineSiblingGroundingDto(
                    OpdbId: candidate.Id,
                    Title: candidate.Title,
                    Year: candidate.Year,
                    Editions: ProjectEditions(candidate.Editions),
                    EditionLabel: candidate.EditionLabel,
                    EditionTokens: candidate.EditionTokens.AsReadOnly()));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Promoted Debug → Warning (invariant #17 audit 2026-06-12):
                // a Cosmos failure on a collision candidate is a degraded path —
                // the agent cannot offer the user a disambiguation choice for
                // this candidate. Operators should see this on dashboards.
                _logger.LogWarning(ex,
                    "MachineGroundingTool: TitleCollisions fetch failed for opdb_id '{OpdbId}' / manufacturer '{Manufacturer}' — skipping.",
                    opdbId, manufacturer);
            }
        }

        return collisions;
    }

    // ── Content-intrinsic tie-break (ADR-0049 Phase 1) ──────────────────────

    // Breaks a token-overlap score tie among multiple lookup-row entries by
    // fetching the tied candidates' Machine records and ranking them on:
    //   (a) MachineCompleteness.Score — higher wins (richer record data),
    //   (b) Year descending — newer wins (newer titles tend to be richer),
    //   (c) tiedIndices insertion order — deterministic final fallback.
    //
    // Returns (bestIdx, winner) where winner is the Machine already fetched
    // so the caller avoids a redundant point-read on the most common path.
    //
    // Degrade gracefully: a null-fetch (stale lookup row) or Cosmos exception
    // on a candidate is skipped. If ALL candidates fail, returns the first
    // tied index and null — the caller will do a fresh fetch which may also
    // fail and trigger the cross-partition fallback (invariant #17: never
    // silent, never fabricate).
    private async Task<(int BestIdx, Machine? Winner)> ResolveContentIntrinsicTieBreakAsync(
        MachineTitleLookup lookup,
        List<int> tiedIndices,
        CancellationToken cancellationToken)
    {
        // (idx, machine, completeness) for every successfully-fetched candidate.
        var candidates = new List<(int Idx, Machine Machine, int Completeness)>(tiedIndices.Count);

        foreach (var idx in tiedIndices)
        {
            var opdbId = lookup.OpdbIds[idx];
            var manufacturer = lookup.Manufacturers[idx];
            try
            {
                var machine = await _machines
                    .GetByOpdbIdAsync(opdbId, manufacturer, cancellationToken)
                    .ConfigureAwait(false);

                if (machine is null)
                {
                    // Stale lookup-row entry — skip. Warning (not Debug) to match the
                    // invariant #17 audit level in ResolveTitleCollisionsAsync for the
                    // identical stale-candidate scenario: a missing row is a degraded
                    // path operators should see on dashboards. Self-heals on next OPDB sync.
                    _logger.LogWarning(
                        "MachineGroundingTool: tie-break candidate opdb_id '{OpdbId}' / manufacturer '{Manufacturer}' not found — skipping. Stale lookup will self-correct on the next OPDB sync.",
                        opdbId, manufacturer);
                    continue;
                }

                candidates.Add((idx, machine, MachineCompleteness.Score(machine)));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Cosmos failure on a single candidate — degrade, log, meter, skip.
                // The exception filter re-raises OperationCanceledException (never
                // swallow cancellation) while catching transient faults — the same
                // best-effort pattern as ResolveSiblingsAsync / ResolveFuzzyByTitleAsync.
                // Metered so the degraded tie-break path is visible on dashboards
                // (invariant #17), not just the aggregate all-failed case.
                _logger.LogWarning(ex,
                    "MachineGroundingTool: tie-break fetch failed for opdb_id '{OpdbId}' / manufacturer '{Manufacturer}' — skipping.",
                    opdbId, manufacturer);

                PinballWizardTelemetry.AiToolErrors.Add(
                    1,
                    new KeyValuePair<string, object?>("tool", ToolTagValue),
                    new KeyValuePair<string, object?>("reason", "tie_break_unavailable"));
            }
        }

        if (candidates.Count == 0)
        {
            // All candidate fetches degraded — fall back to insertion order
            // (first tied index). The caller will attempt its own fetch of
            // that entry and may fall through to the cross-partition path.
            _logger.LogWarning(
                "MachineGroundingTool: all {Count} tie-break candidate fetches failed. Falling back to insertion-order first tied index ({FallbackIdx}).",
                tiedIndices.Count, tiedIndices[0]);
            return (tiedIndices[0], null);
        }

        // Rank by: completeness score desc → year desc → original index asc.
        // The original index ascending provides a deterministic insertion-order
        // final fallback when completeness and year are also equal.
        var winner = candidates
            .OrderByDescending(c => c.Completeness)
            .ThenByDescending(c => c.Machine.Year ?? 0)
            .ThenBy(c => c.Idx)
            .First();

        _logger.LogDebug(
            "MachineGroundingTool: content-intrinsic tie-break chose opdb_id '{OpdbId}' / manufacturer '{Manufacturer}' (completeness={Completeness}, year={Year}) from {Count} tied candidate(s).",
            lookup.OpdbIds[winner.Idx], lookup.Manufacturers[winner.Idx],
            winner.Completeness, winner.Machine.Year, candidates.Count);

        return (winner.Idx, winner.Machine);
    }

    // ── Forgiving resolution (ADR-0048) ─────────────────────────────────────

    // Number of distinct OPDB groups surfaced as fuzzy TitleCollisions before
    // the agent's clarifying question would get unwieldy. Matches the 2–3
    // candidate ceiling the agent [Description] instructs for disambiguation.
    private const int MaxFuzzyCollisionGroups = 3;

    // How many of the query's tokens (longest first) to probe the substring
    // index with. Two bounds the cross-partition CONTAINS scans on this rare
    // miss-only path while still covering multi-word nicknames.
    private const int MaxFuzzyProbeTokens = 2;

    // Generates "&" ↔ "and" spelling variants of a title. OPDB stores the
    // literal ampersand; users type "and" (and vice versa). Word-boundary /
    // surrounding-whitespace anchored so we never rewrite a literal "&" inside
    // a token or the substring "and" inside a word (e.g. "Sandman"). Returns
    // only variants that actually differ from the input.
    internal static IEnumerable<string> GenerateConnectiveVariants(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
            yield break;

        var andToAmp = System.Text.RegularExpressions.Regex.Replace(
            title, @"\s+and\s+", " & ",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!string.Equals(andToAmp, title, StringComparison.Ordinal))
            yield return andToAmp;

        var ampToAnd = System.Text.RegularExpressions.Regex.Replace(
            title, @"\s*&\s*", " and ",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!string.Equals(ampToAnd, title, StringComparison.Ordinal))
            yield return ampToAnd;
    }

    // Result of a forgiving substring resolution: the primary machine to
    // ground on, plus zero or more DIFFERENT-group candidates to surface as
    // TitleCollisions so the agent can ask a clarifying question.
    private readonly record struct FuzzyMatch(
        Machine Primary,
        IReadOnlyList<MachineSiblingGroundingDto> Collisions);

    // ADR-0049 phase 2b: resolve via AI Search machine index when configured,
    // falling back to Cosmos SearchByTitleContainsAsync on transport failure or
    // when AI Search is not configured.
    //
    // AI Search path: single simple query across title / title_prefix /
    // title_phonetic with the machine-content-intrinsic scoring profile. The
    // index covers synonyms, prefix, phonetic typos, and content-intrinsic
    // ranking in one round-trip — replacing the multi-probe CONTAINS strategy.
    //
    // Degrade rules (invariant #17 — never silent, never fabricate):
    //   • AI Search not configured (_machineSearchIndex is null) → Cosmos CONTAINS
    //   • AI Search throws transport/service error → log + meter + Cosmos CONTAINS
    //   • AI Search returns zero hits → honest null (no further fallback — the
    //     index answer is authoritative; Cosmos CONTAINS is not a tie-breaker for
    //     misses, only a safety net for availability failures)
    private async Task<FuzzyMatch?> ResolveFuzzyByTitleAsync(
        string title,
        CancellationToken cancellationToken)
    {
        if (_machineSearchIndex is not null)
        {
            // AI Search primary path.
            try
            {
                // Request enough hits to populate the primary + MaxFuzzyCollisionGroups
                // distinct groups, with headroom for same-group duplicates that get
                // filtered. Top=MaxFuzzyCollisionGroups+4 keeps the request bounded.
                // Use SearchByTitleAsync (title-only) so getMachineByTitle never returns
                // a designer-matched hit as a confident title resolution (#611).
                var top = MaxFuzzyCollisionGroups + 4;
                var hits = await _machineSearchIndex
                    .SearchByTitleAsync(title, top, manufacturerKey: null, cancellationToken)
                    .ConfigureAwait(false);

                if (hits.Count == 0)
                {
                    // Authoritative miss from the index — do NOT fall through to Cosmos
                    // CONTAINS (that would fabricate a result the index says doesn't exist).
                    _logger.LogDebug(
                        "MachineGroundingTool: AI Search machine index returned 0 hits for '{Title}'.",
                        title);
                    return null;
                }

                return await MapSearchHitsToFuzzyMatchAsync(hits, title, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Transport / service failure — degrade visibly, meter, fall through
                // to the Cosmos CONTAINS safety net so availability issues don't
                // silently refuse otherwise-answerable queries.
                _logger.LogWarning(ex,
                    "MachineGroundingTool: AI Search machine index query for '{Title}' failed. Degrading to Cosmos CONTAINS fallback.",
                    title);
                PinballWizardTelemetry.MachineSearchErrors.Add(
                    1,
                    new KeyValuePair<string, object?>("reason", "query_failed"));
                PinballWizardTelemetry.AiToolErrors.Add(
                    1,
                    new KeyValuePair<string, object?>("tool", ToolTagValue),
                    new KeyValuePair<string, object?>("reason", "machine_search_unavailable"));
            }
        }

        // Cosmos CONTAINS fallback — the pre-phase-2b path. Reached when:
        //   (a) AI Search is not configured (_machineSearchIndex is null), or
        //   (b) AI Search threw a transport / service error above.
        // Behavior is unchanged from pre-phase-2b: probes the most distinctive
        // query tokens via unindexed CONTAINS, scores candidates by token overlap,
        // and surfaces distinct OPDB groups as TitleCollisions.
        return await ResolveViaCosmosContainsAsync(title, cancellationToken).ConfigureAwait(false);
    }

    // Builds a FuzzyMatch from ranked AI Search hits. The first hit is the
    // primary; subsequent hits from DIFFERENT OPDB groups become TitleCollisions
    // (same-group machines are already reachable via Siblings). Each collision
    // candidate requires a Cosmos point-read to retrieve Editions / EditionLabel /
    // EditionTokens that the index does not store.
    //
    // A stale index entry (hit present but machine missing from Cosmos) is skipped
    // with a Warning (invariant #17) — does not abort the primary result.
    private async Task<FuzzyMatch?> MapSearchHitsToFuzzyMatchAsync(
        IReadOnlyList<MachineSearchHit> hits,
        string title,
        CancellationToken cancellationToken)
    {
        var primaryHit = hits[0];
        var primaryMachine = await _machines
            .GetByOpdbIdAsync(primaryHit.OpdbId, primaryHit.ManufacturerKey, cancellationToken)
            .ConfigureAwait(false);

        if (primaryMachine is null)
        {
            // Stale index entry — the machine row is gone from Cosmos. Log at Warning
            // (invariant #17: stale state is a degraded path, not a Debug-level event).
            // Return null so the caller refusals honestly rather than fabricating.
            _logger.LogWarning(
                "MachineGroundingTool: AI Search top hit opdb_id='{OpdbId}' manufacturer_key='{ManufacturerKey}' (title='{HitTitle}') not found in Cosmos — stale index entry. Returning no fuzzy match.",
                primaryHit.OpdbId, primaryHit.ManufacturerKey, primaryHit.Title);
            return null;
        }

        _logger.LogDebug(
            "MachineGroundingTool: AI Search resolved '{Title}' → '{ResolvedTitle}' ({OpdbId}, score={Score:F3}).",
            title, primaryMachine.Title, primaryMachine.Id, primaryHit.Score);

        var primaryGroup = GroupKeyOf(primaryMachine);
        // Dedup key is (group, manufacturer): same-group remakes from a different
        // manufacturer (Cactus Canyon #718) must still surface as TitleCollisions.
        var seenGroupManufacturers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            $"{primaryGroup}\0{primaryMachine.PartitionKey}",
        };
        var collisions = new List<MachineSiblingGroundingDto>();

        foreach (var hit in hits.Skip(1))
        {
            var hitGroupKey = string.IsNullOrEmpty(hit.GroupId) ? hit.OpdbId : hit.GroupId;
            var hitDedupKey = $"{hitGroupKey}\0{hit.ManufacturerKey}";
            if (!seenGroupManufacturers.Add(hitDedupKey))
                continue;

            try
            {
                var candidate = await _machines
                    .GetByOpdbIdAsync(hit.OpdbId, hit.ManufacturerKey, cancellationToken)
                    .ConfigureAwait(false);

                if (candidate is null)
                {
                    _logger.LogWarning(
                        "MachineGroundingTool: AI Search TitleCollisions candidate opdb_id='{OpdbId}' manufacturer_key='{ManufacturerKey}' not found in Cosmos — stale index entry. Skipping.",
                        hit.OpdbId, hit.ManufacturerKey);
                    continue;
                }

                // Authoritative Cosmos check (index GroupId can be stale). Skip only
                // true edition siblings: same group AND same manufacturer. Same-group
                // remakes (#718) fall through into TitleCollisions.
                if (string.Equals(GroupKeyOf(candidate), primaryGroup, StringComparison.Ordinal)
                    && string.Equals(candidate.PartitionKey, primaryMachine.PartitionKey, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                collisions.Add(new MachineSiblingGroundingDto(
                    OpdbId: candidate.Id,
                    Title: candidate.Title,
                    Year: candidate.Year,
                    Editions: ProjectEditions(candidate.Editions),
                    EditionLabel: candidate.EditionLabel,
                    EditionTokens: candidate.EditionTokens.AsReadOnly()));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex,
                    "MachineGroundingTool: TitleCollisions Cosmos fetch failed for opdb_id='{OpdbId}' — skipping.",
                    hit.OpdbId);
            }

            if (collisions.Count >= MaxFuzzyCollisionGroups)
                break;
        }

        return new FuzzyMatch(primaryMachine, collisions);
    }

    // Cosmos CONTAINS fallback — pre-phase-2b substring resolution. Retained as
    // the safety net for AI Search transport failures and unconfigured environments.
    // Behavior is identical to the original ResolveFuzzyByTitleAsync logic.
    private async Task<FuzzyMatch?> ResolveViaCosmosContainsAsync(
        string title,
        CancellationToken cancellationToken)
    {
        var queryTokens = TokenizeForOverlap(title);
        if (queryTokens.Count == 0)
            return null;

        // Probe the longest tokens first — length is a cheap selectivity proxy
        // (a distinctive "wonka"/"houdini" scans far fewer rows than a common
        // short token). Distinct + capped to bound the unindexed CONTAINS scans.
        var probeTokens = queryTokens
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(t => t.Length)
            .Take(MaxFuzzyProbeTokens)
            .ToList();

        var candidatesById = new Dictionary<string, Machine>(StringComparer.Ordinal);
        try
        {
            foreach (var probe in probeTokens)
            {
                var results = _machines.SearchByTitleContainsAsync(probe, cancellationToken);
                if (results is null)
                    continue;

                await foreach (var candidate in results.WithCancellation(cancellationToken).ConfigureAwait(false))
                {
                    candidatesById[candidate.Id] = candidate;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "MachineGroundingTool: Cosmos CONTAINS fallback for '{Title}' failed. Returning no fuzzy match.",
                title);
            PinballWizardTelemetry.AiToolErrors.Add(
                1,
                new KeyValuePair<string, object?>("tool", ToolTagValue),
                new KeyValuePair<string, object?>("reason", "fuzzy_search_unavailable"));
            return null;
        }

        if (candidatesById.Count == 0)
            return null;

        // Score each candidate by how many query tokens appear in its title.
        // Stable OrderByDescending preserves discovery order for equal scores,
        // so a same-score tie is resolved deterministically (first found wins).
        var scored = candidatesById.Values
            .Select(m => (Machine: m, Score: ScoreEntryAgainstTokens(TokenizeForOverlap(m.Title), queryTokens)))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .ToList();

        if (scored.Count == 0)
            return null;

        var primary = scored[0].Machine;
        var primaryGroup = GroupKeyOf(primary);

        // Surface distinct (group, manufacturer) candidates as collisions —
        // same-group same-manufacturer editions stay on the Siblings path;
        // same-group remakes from another manufacturer (#718) still collide.
        var collisions = new List<MachineSiblingGroundingDto>();
        var seenGroupManufacturers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            $"{primaryGroup}\0{primary.PartitionKey}",
        };
        foreach (var (machine, _) in scored.Skip(1))
        {
            var group = GroupKeyOf(machine);
            var dedupKey = $"{group}\0{machine.PartitionKey}";
            if (!seenGroupManufacturers.Add(dedupKey))
                continue;

            // True edition sibling — already on Siblings; skip.
            if (string.Equals(group, primaryGroup, StringComparison.Ordinal)
                && string.Equals(machine.PartitionKey, primary.PartitionKey, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            collisions.Add(new MachineSiblingGroundingDto(
                OpdbId: machine.Id,
                Title: machine.Title,
                Year: machine.Year,
                Editions: ProjectEditions(machine.Editions),
                EditionLabel: machine.EditionLabel,
                EditionTokens: machine.EditionTokens.AsReadOnly()));

            if (collisions.Count >= MaxFuzzyCollisionGroups)
                break;
        }

        return new FuzzyMatch(primary, collisions);
    }

    // Identity for "same franchise release" grouping: the OPDB GroupId when
    // present, else the machine's own Id (a solo title is its own group).
    private static string GroupKeyOf(Machine machine) =>
        string.IsNullOrEmpty(machine.GroupId) ? machine.Id : machine.GroupId;

    private static List<MachineEditionGroundingDto> ProjectEditions(
        IEnumerable<MachineEdition> editions) =>
        editions
            .Select(e => new MachineEditionGroundingDto(
                Name: e.Name,
                Msrp: e.Msrp,
                Availability: e.Availability,
                Description: e.Description))
            .ToList();
}