using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PinballWizard.Core.Domain;

public sealed partial class MachineTitleLookup : IEntity
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("normalizedTitle")]
    public required string PartitionKey { get; init; }

    [JsonPropertyName("opdbIds")]
    public List<string> OpdbIds { get; set; } = [];

    [JsonPropertyName("manufacturers")]
    public List<string> Manufacturers { get; set; } = [];

    [JsonPropertyName("matchTokens")]
    public List<List<string>>? MatchTokens { get; set; }

    [JsonPropertyName("lastSyncedUtc")]
    public DateTimeOffset LastSyncedUtc { get; set; }

    [JsonPropertyName("_etag")]
    public string? ETag { get; set; }

    public static string NormalizeTitle(string title)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        var lowered = title.Trim().ToLowerInvariant();
        return new string([.. lowered.Select(c => c switch
        {
            '/' or '\\' or '?' or '#' => '_',
            _ => c,
        })]);
    }

    // Generates "&" ↔ "and" connective spelling variants for a title (ADR-0070,
    // amending ADR-0048). Single canonical source of truth shared between
    // OpdbSyncService (write-time variant rows) and MachineGroundingTool
    // (transitional miss-only query-time retry). Whitespace-anchored on both
    // sides so embedded substrings inside words/acronyms (e.g. "Sandman",
    // "AT&T", "D&D") are never rewritten. Returns only variants that differ
    // from the trimmed input (case-insensitively), deduplicated.
    public static IReadOnlyList<string> GenerateConnectiveVariants(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return [];
        }

        var trimmed = title.Trim();
        var variants = new List<string>(2);

        var andToAmp = AndConnectiveRegex().Replace(trimmed, " & ");
        if (!string.Equals(andToAmp, trimmed, StringComparison.OrdinalIgnoreCase))
        {
            variants.Add(andToAmp);
        }

        var ampToAnd = AmpConnectiveRegex().Replace(trimmed, " and ");
        if (!string.Equals(ampToAnd, trimmed, StringComparison.OrdinalIgnoreCase)
            && !variants.Contains(ampToAnd, StringComparer.OrdinalIgnoreCase))
        {
            variants.Add(ampToAnd);
        }

        return variants;
    }

    [GeneratedRegex(@"\s+and\s+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AndConnectiveRegex();

    [GeneratedRegex(@"\s+&\s+", RegexOptions.CultureInvariant)]
    private static partial Regex AmpConnectiveRegex();

    public void UpsertEntry(string opdbId, string manufacturer, IReadOnlyList<string> matchTokens)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(opdbId);
        ArgumentException.ThrowIfNullOrWhiteSpace(manufacturer);
        ArgumentNullException.ThrowIfNull(matchTokens);

        // Pad MatchTokens if it was null (legacy Cosmos row written before this field existed).
        // Must pad to OpdbIds.Count *before* the remove so RemoveAt(idx) is in-range.
        MatchTokens ??= Enumerable.Range(0, OpdbIds.Count).Select(_ => new List<string>()).ToList();

        var idx = OpdbIds.IndexOf(opdbId);
        if (idx >= 0)
        {
            OpdbIds.RemoveAt(idx);
            Manufacturers.RemoveAt(idx);
            MatchTokens.RemoveAt(idx);
        }
        OpdbIds.Add(opdbId);
        Manufacturers.Add(manufacturer);
        MatchTokens.Add([.. matchTokens]);
    }

    public bool RemoveEntry(string opdbId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(opdbId);
        if (OpdbIds is null || Manufacturers is null
            || OpdbIds.Count != Manufacturers.Count
            || (MatchTokens is not null && MatchTokens.Count != OpdbIds.Count))
        {
            throw new InvalidOperationException(
                $"MachineTitleLookup '{Id}' has corrupted parallel arrays " +
                $"(OpdbIds={OpdbIds?.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null"}, " +
                $"Manufacturers={Manufacturers?.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null"}, " +
                $"MatchTokens={MatchTokens?.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null"}).");
        }
        var idx = OpdbIds.IndexOf(opdbId);
        if (idx < 0)
        {
            return false;
        }
        // Pad MatchTokens if it was null (legacy Cosmos row written before this field existed)
        // so all three arrays stay in sync through remove + any subsequent upsert.
        if (MatchTokens is null && OpdbIds.Count > 0)
        {
            // Pad with separate empty lists (not Repeat — that aliases the same instance).
            MatchTokens = Enumerable.Range(0, OpdbIds.Count).Select(_ => new List<string>()).ToList();
        }
        OpdbIds.RemoveAt(idx);
        Manufacturers.RemoveAt(idx);
        MatchTokens?.RemoveAt(idx);
        return true;
    }
}
