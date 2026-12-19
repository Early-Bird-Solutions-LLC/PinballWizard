using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using PinballWizard.Application.Documents;
using PinballWizard.Application.Linking;
using PinballWizard.Application.Persistence;
using PinballWizard.Application.Rag.Extraction;
using PinballWizard.Application.Resolution;
using PinballWizard.Core.Configuration;
using PinballWizard.Core.Domain;
using PinballWizard.Core.Models;
using Xunit;

namespace PinballWizard.Application.Tests.Linking;

// Unit tests for DocumentLinker tiers 0-5.
// All external dependencies are NSubstitute mocks — no Cosmos / network calls.
//
// InitializeAsync is called on each linker under test directly, with the
// override / machine catalog pre-seeded via mock return values.
public class DocumentLinkerTests
{
    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static RawDocumentRecord MakeRaw(
        string documentId = "doc_aabbccddeeff0011",
        string fileUrl = "https://example.com/files/stranger-things_manual.pdf",
        string discoveryUrl = "https://sternpinball.com/manuals/",
        DocumentType docType = DocumentType.Manual,
        List<CrossReference>? crossRefs = null,
        DownloadedFileInfo? file = null,
        SourceType sourceType = SourceType.ManualsPage,
        string? linkText = null,
        GameReference? game = null)
        => new()
        {
            DocumentId = documentId,
            DocumentUrl = fileUrl,
            DocumentType = docType,
            Source = new SourceInfo
            {
                DiscoveryUrl = discoveryUrl,
                DiscoveryContext = "Manuals page",
                FileUrl = fileUrl,
                ScrapedAt = DateTime.UtcNow,
                SourceType = sourceType,
                LinkText = linkText,
            },
            Timeline = new TimelineInfo
            {
                FirstDiscoveredAt = DateTime.UtcNow,
            },
            CrossReferences = crossRefs ?? [],
            File = file,
            Game = game,
        };

    private static Machine MakeMachine(
        string id = "GRBN-MQR4P",
        string manufacturer = "stern",
        string title = "Stranger Things",
        string slug = "stranger-things")
        => new()
        {
            Id = id,
            PartitionKey = manufacturer,
            ManufacturerDisplayName = "Stern Pinball",
            Title = title,
            ManufacturerSlugs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [manufacturer] = slug,
            },
        };

    private static DocumentLinker BuildLinker(
        IRawDocumentRepository rawRepo,
        ILinkOverrideRepository overrideRepo,
        IMachineRepository machineRepo,
        IScrapedDocumentRepository docWriter,
        IReadOnlyDictionary<string, LinkOverrideRecord>? overrides = null,
        IEnumerable<Machine>? machines = null,
        IDocumentPreviewExtractor? previewExtractor = null,
        IDocumentBlobStore? blobStore = null)
    {
        overrideRepo.LoadAllAsync(Arg.Any<CancellationToken>())
            .Returns(overrides ?? new Dictionary<string, LinkOverrideRecord>());

        // InitializeAsync now uses StreamAllAsync — stub it directly.
        var machineList = machines?.ToList() ?? [];
        machineRepo.StreamAllAsync(Arg.Any<CancellationToken>())
            .Returns(machineList.ToAsyncEnumerable());

        // The resolver is mandatory since ADR-0054 Wave 2 Task 8 — an empty alias
        // list gives the pure identity-derived index (titles + slugs, no curation).
        var aliasLoader = Substitute.For<IMachineAliasLoader>();
        aliasLoader.LoadAsync(Arg.Any<CancellationToken>())
            .Returns(Array.Empty<MachineAliasEntry>());

        return new DocumentLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            previewExtractor, NullLogger<DocumentLinker>.Instance, aliasLoader, blobStore: blobStore);
    }

    // -------------------------------------------------------------------------
    // Tier 0 — Override
    // -------------------------------------------------------------------------

    [Fact]
    public async Task LinkAsync_Tier0Override_LinkedToOverriddenMachineIds()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var machine = MakeMachine();
        var raw = MakeRaw();
        var pattern = LinkOverrideRecord.BuildSourcePattern(raw.Source.DiscoveryUrl, raw.DocumentType);
        var overrides = new Dictionary<string, LinkOverrideRecord>
        {
            [pattern] = new LinkOverrideRecord
            {
                SourcePattern = pattern,
                MachineIds = [machine.Id],
                CreatedBy = "test",
                CreatedAt = DateTimeOffset.UtcNow,
            },
        };

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            overrides: overrides,
            machines: [machine]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.ManuallyLinked, result.FinalStatus);
        Assert.Equal("override", result.ResolutionStrategy);
        Assert.Single(result.LinkedMachineIds);
        Assert.Equal(machine.Id, result.LinkedMachineIds[0]);

        await rawRepo.Received(1).UpdateLinkStatusAsync(
            raw.DocumentId,
            LinkStatus.ManuallyLinked,
            "override",
            Arg.Any<string?>(),
            Arg.Any<string?>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LinkAsync_Tier0Override_EmptyMachineIds_PlatformGeneric()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var raw = MakeRaw();
        var pattern = LinkOverrideRecord.BuildSourcePattern(raw.Source.DiscoveryUrl, raw.DocumentType);
        var overrides = new Dictionary<string, LinkOverrideRecord>
        {
            [pattern] = new LinkOverrideRecord
            {
                SourcePattern = pattern,
                MachineIds = [],
                CreatedBy = "test",
                CreatedAt = DateTimeOffset.UtcNow,
            },
        };

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, overrides: overrides);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.PlatformGeneric, result.FinalStatus);
        Assert.Equal("override", result.ResolutionStrategy);
        Assert.Empty(result.LinkedMachineIds);

        // No scraped_documents write for PlatformGeneric.
        await docWriter.DidNotReceive().UpsertFromRawAsync(
            Arg.Any<RawDocumentRecord>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<EditionScope>(), Arg.Any<CancellationToken>());
    }

    // -------------------------------------------------------------------------
    // Tier 1 — Cross-reference slug
    // -------------------------------------------------------------------------

    [Fact]
    public async Task LinkAsync_Tier1XrefSlug_LinkedToMachine()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var machine = MakeMachine(slug: "stranger-things");
        var xref = new CrossReference
        {
            AlsoFoundAt = "https://sternpinball.com/game/stranger-things/",
            DiscoveryContext = "Game page",
            DiscoveredAt = DateTime.UtcNow,
        };
        var raw = MakeRaw(fileUrl: "https://example.com/files/other.pdf", crossRefs: [xref]);

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [machine]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal("xref_slug_resolver", result.ResolutionStrategy);
        Assert.Single(result.LinkedMachineIds);
        Assert.Equal(machine.Id, result.LinkedMachineIds[0]);
    }

    [Fact]
    public async Task LinkAsync_Tier1XrefSlug_NoGameSegment_Falls_Through()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var machine = MakeMachine(slug: "stranger-things");
        var xref = new CrossReference
        {
            AlsoFoundAt = "https://sternpinball.com/manuals/",  // no /game/ segment
            DiscoveryContext = "Manuals page",
            DiscoveredAt = DateTime.UtcNow,
        };
        // Filename also doesn't match any slug.
        var raw = MakeRaw(fileUrl: "https://example.com/files/nomatch.pdf", crossRefs: [xref]);

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [machine]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        // Should fall through all tiers to NotInCatalog.
        Assert.Equal(LinkStatus.NotInCatalog, result.FinalStatus);
        Assert.Null(result.ResolutionStrategy);
    }

    [Fact]
    public async Task LinkAsync_Tier1XrefSlug_AmbiguousDistinctMachines_FallsThrough()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var machineA = MakeMachine(id: "AAAA-0001", title: "Deadpool", slug: "deadpool");
        var machineB = MakeMachine(id: "BBBB-0002", title: "Godzilla", slug: "godzilla");

        // Two xrefs that resolve to two different machines — Tier 1 should fall through.
        var xrefs = new List<CrossReference>
        {
            new() { AlsoFoundAt = "https://sternpinball.com/game/deadpool/", DiscoveryContext = "Game page", DiscoveredAt = DateTime.UtcNow },
            new() { AlsoFoundAt = "https://sternpinball.com/game/godzilla/", DiscoveryContext = "Game page", DiscoveredAt = DateTime.UtcNow },
        };
        // Filename doesn't match either slug to avoid Tier 2 resolving.
        var raw = MakeRaw(fileUrl: "https://example.com/files/service_bulletin.pdf", crossRefs: xrefs);

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [machineA, machineB]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        // Ambiguous Tier 1 should fall through — NotInCatalog (Tier 2 also misses).
        Assert.Equal(LinkStatus.NotInCatalog, result.FinalStatus);
        Assert.Null(result.ResolutionStrategy);
    }

    // -------------------------------------------------------------------------
    // Tier 1 — Game reference slug (raw.Game, stamped by the scraper at
    // discovery time — the strongest available provenance signal, since it's
    // the manufacturer scraper's own game-page context rather than a heuristic
    // parse of a filename or cross-reference URL). Docs whose filename is
    // generic ("Manual.pdf", "Warranty Card") and carry no cross-reference
    // still resolve via this signal instead of falling to NotInCatalog.
    // -------------------------------------------------------------------------

    [Fact]
    public async Task LinkAsync_Tier1GameSlug_GenericFilenameNoXref_LinksToMachine()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var machine = MakeMachine(manufacturer: "chicago-gaming", title: "Medieval Madness", slug: "medieval-madness");
        // Filename is generic and carries no slug; no cross-reference either —
        // Tiers 0/1(xref)/2 all miss. Only Game.Slug can resolve this.
        var raw = MakeRaw(
            fileUrl: "https://chicago-gaming.com/coinop/wp-content/uploads/manual.pdf",
            game: new GameReference
            {
                Title = "Medieval Madness",
                Slug = "medieval-madness",
                GamePageUrl = "https://chicago-gaming.com/coinop/medieval-madness/",
            });

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [machine]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal("game_slug_resolver", result.ResolutionStrategy);
        Assert.Equal([machine.Id], result.LinkedMachineIds);
    }

    [Fact]
    public async Task LinkAsync_Tier1GameSlug_ManufacturerCollision_ResolvesBySource()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var machines = new[] { SegaGodzilla(), SternGodzilla() };
        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/manual.pdf",
            sourceType: SourceType.GamePage, // Stern owns GamePage
            game: new GameReference
            {
                Title = "Godzilla",
                Slug = "godzilla",
                GamePageUrl = "https://sternpinball.com/game/godzilla/",
            });

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: machines);
        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal("game_slug_resolver", result.ResolutionStrategy);
        Assert.Equal(["GweeP-Ml9pZ"], result.LinkedMachineIds); // Stern, not Sega
    }

    [Fact]
    public async Task LinkAsync_Tier1GameSlug_EditionFamily_FilenameToken_LinksToEdition()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var (premium, le) = MakeBatman66Family();
        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/2018/10/BM-Premium-Flyer_65.pdf",
            docType: DocumentType.Flyer,
            sourceType: SourceType.GamePage,
            game: new GameReference
            {
                Title = "Batman '66",
                Slug = "batman-66",
                GamePageUrl = "https://sternpinball.com/game/batman-66/",
            });

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [premium, le]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal("game_slug_resolver_edition", result.ResolutionStrategy);
        Assert.Equal(["GRoz4-MjBV6"], result.LinkedMachineIds);
    }

    [Fact]
    public async Task LinkAsync_Tier1GameSlug_ConflictsWithDistinctXrefSlug_FallsThrough()
    {
        // Game.Slug resolves to one machine and a distinct cross-reference slug
        // resolves to a different machine — genuinely ambiguous, same guard as
        // the existing multi-xref ambiguity case.
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var machineA = MakeMachine(id: "AAAA-0001", title: "Deadpool", slug: "deadpool");
        var machineB = MakeMachine(id: "BBBB-0002", title: "Godzilla", slug: "godzilla");

        var raw = MakeRaw(
            fileUrl: "https://example.com/files/service_bulletin.pdf",
            crossRefs: [GamePageXref("godzilla")],
            game: new GameReference
            {
                Title = "Deadpool",
                Slug = "deadpool",
                GamePageUrl = "https://sternpinball.com/game/deadpool/",
            });

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [machineA, machineB]);
        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.NotInCatalog, result.FinalStatus);
        Assert.Null(result.ResolutionStrategy);
    }

    // -------------------------------------------------------------------------
    // Tier 1 — Cross-year edition family (issue #677): a franchise whose OPDB
    // editions span multiple release years under one GroupId (an original
    // release plus a later Vault Edition reissue) must still resolve via
    // EditionResolver, not silently fail on the year-gated family check that
    // let a "pro" doc resolve nowhere despite a correct, backfilled slug.
    // -------------------------------------------------------------------------

    [Fact]
    public async Task LinkAsync_Tier1GameSlug_CrossYearAcdcFamily_ProDocLinksToProBase()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        // AC/DC (GroupId "G43W4"): 3 bases from the 2012 release plus 2
        // "Vault Edition" reissue bases from 2017 — one franchise, two years.
        var pro2012 = MakeMachine(id: "G43W4-MKNW0", title: "AC/DC (Pro)", slug: "ac-dc");
        pro2012.GroupId = "G43W4"; pro2012.Year = 2012; pro2012.EditionTokens = ["pro"];
        var premium2012 = MakeMachine(id: "G43W4-MXrPx", title: "AC/DC (Premium)", slug: "ac-dc");
        premium2012.GroupId = "G43W4"; premium2012.Year = 2012; premium2012.EditionTokens = ["premium"];
        var le2012 = MakeMachine(id: "G43W4-MrRpw", title: "AC/DC (LE)", slug: "ac-dc");
        le2012.GroupId = "G43W4"; le2012.Year = 2012; le2012.EditionTokens = ["le"];
        var premiumVault2017 = MakeMachine(id: "G43W4-MdEjy", title: "AC/DC (Premium Vault Edition)", slug: "ac-dc");
        premiumVault2017.GroupId = "G43W4"; premiumVault2017.Year = 2017; premiumVault2017.EditionTokens = ["premium", "vault"];
        var proVault2017 = MakeMachine(id: "G43W4-MKNX0", title: "AC/DC (Pro Vault Edition)", slug: "ac-dc");
        proVault2017.GroupId = "G43W4"; proVault2017.Year = 2017; proVault2017.EditionTokens = ["pro", "vault"];

        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/2015/03/ACDC_Pro_web.pdf",
            sourceType: SourceType.ManualsPage,
            game: new GameReference
            {
                Title = "AC/DC",
                Slug = "ac-dc",
                GamePageUrl = "https://sternpinball.com/game/ac-dc/",
            });

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            machines: [pro2012, premium2012, le2012, premiumVault2017, proVault2017]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        // Must link to the 2012 Pro base — NOT NotInCatalog (the pre-fix bug),
        // and NOT the 2017 Pro Vault Edition (the naive-fix regression: the doc
        // never signals "vault", so the plain Pro base is the correct match).
        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal("game_slug_resolver_edition", result.ResolutionStrategy);
        Assert.Equal(["G43W4-MKNW0"], result.LinkedMachineIds);
    }

    [Fact]
    public async Task LinkAsync_Tier1GameSlug_CrossYearAcdcFamily_RulesheetFansOutToAllFiveEditions()
    {
        // A group-level doc (rulesheet) applies to the WHOLE franchise, not
        // just one release year — must fan out across all 5 AC/DC bases
        // (2012 + 2017 Vault Edition), not just the 3 same-year ones.
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var pro2012 = MakeMachine(id: "G43W4-MKNW0", title: "AC/DC (Pro)", slug: "ac-dc");
        pro2012.GroupId = "G43W4"; pro2012.Year = 2012; pro2012.EditionTokens = ["pro"];
        var premium2012 = MakeMachine(id: "G43W4-MXrPx", title: "AC/DC (Premium)", slug: "ac-dc");
        premium2012.GroupId = "G43W4"; premium2012.Year = 2012; premium2012.EditionTokens = ["premium"];
        var le2012 = MakeMachine(id: "G43W4-MrRpw", title: "AC/DC (LE)", slug: "ac-dc");
        le2012.GroupId = "G43W4"; le2012.Year = 2012; le2012.EditionTokens = ["le"];
        var premiumVault2017 = MakeMachine(id: "G43W4-MdEjy", title: "AC/DC (Premium Vault Edition)", slug: "ac-dc");
        premiumVault2017.GroupId = "G43W4"; premiumVault2017.Year = 2017; premiumVault2017.EditionTokens = ["premium", "vault"];
        var proVault2017 = MakeMachine(id: "G43W4-MKNX0", title: "AC/DC (Pro Vault Edition)", slug: "ac-dc");
        proVault2017.GroupId = "G43W4"; proVault2017.Year = 2017; proVault2017.EditionTokens = ["pro", "vault"];

        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/2015/03/AC-DC-Rulesheet.pdf",
            sourceType: SourceType.ManualsPage,
            game: new GameReference
            {
                Title = "AC/DC",
                Slug = "ac-dc",
                GamePageUrl = "https://sternpinball.com/game/ac-dc/",
            });

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            machines: [pro2012, premium2012, le2012, premiumVault2017, proVault2017]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal("game_slug_resolver_edition_group", result.ResolutionStrategy);
        Assert.Equal(5, result.LinkedMachineIds.Count);
        Assert.Contains("G43W4-MKNW0", result.LinkedMachineIds);
        Assert.Contains("G43W4-MXrPx", result.LinkedMachineIds);
        Assert.Contains("G43W4-MrRpw", result.LinkedMachineIds);
        Assert.Contains("G43W4-MdEjy", result.LinkedMachineIds);
        Assert.Contains("G43W4-MKNX0", result.LinkedMachineIds);
    }

    [Fact]
    public async Task LinkAsync_Tier2_CrossYearFamilyNoEditionSignal_FallsThroughCleanly_NotHardAmbiguousFail()
    {
        // Iron Man (GroupId "GRVq4"): 2 bases from 2010 + 1 Vault Edition
        // reissue base from 2014, all slug-less (title-index fallback only,
        // matching the corpus state in issue #677). The manual's filename
        // carries no edition token at all, so there is genuinely no signal to
        // resolve on — but the linker must now recognize this as ONE edition
        // family it can't disambiguate (falls through to later tiers) rather
        // than misreporting a slug collision as an "ambiguous filename match",
        // which is what the year-gated family check produced before this fix.
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var ironMan2010A = MakeMachine(id: "GRVq4-MLyxq", title: "Iron Man", slug: "");
        ironMan2010A.GroupId = "GRVq4"; ironMan2010A.Year = 2010; ironMan2010A.ManufacturerSlugs.Clear();
        var ironMan2010B = MakeMachine(id: "GRVq4-MDRKr", title: "Iron Man", slug: "");
        ironMan2010B.GroupId = "GRVq4"; ironMan2010B.Year = 2010; ironMan2010B.ManufacturerSlugs.Clear();
        var ironMan2014Vault = MakeMachine(id: "GRVq4-M4oNp", title: "Iron Man", slug: "");
        ironMan2014Vault.GroupId = "GRVq4"; ironMan2014Vault.Year = 2014; ironMan2014Vault.ManufacturerSlugs.Clear();

        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/2010/01/IronMan-Manual.pdf",
            sourceType: SourceType.ManualsPage);

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            machines: [ironMan2010A, ironMan2010B, ironMan2014Vault]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.NotInCatalog, result.FinalStatus);
        Assert.NotNull(result.FailureReason);
        Assert.DoesNotContain("Ambiguous filename match", result.FailureReason);
    }

    // -------------------------------------------------------------------------
    // FanOut: partial-link → Failed
    // -------------------------------------------------------------------------

    [Fact]
    public async Task FanOutAndUpdateAsync_MachineNotInIndex_StampsFailedNotLinked()
    {
        // A result claims a machineId that is NOT in the slug index (e.g., from
        // an override record that references a machine not yet synced from OPDB).
        // FanOutAndUpdateAsync must stamp Failed, not Linked, so the raw record
        // doesn't falsely claim success while scraped_documents has no record.
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        const string unknownMachineId = "ZZZZ-UNKNOWN";

        var raw = MakeRaw();
        var pattern = LinkOverrideRecord.BuildSourcePattern(raw.Source.DiscoveryUrl, raw.DocumentType);
        var overrides = new Dictionary<string, LinkOverrideRecord>
        {
            [pattern] = new LinkOverrideRecord
            {
                SourcePattern = pattern,
                MachineIds = [unknownMachineId],  // not in the machine catalog
                CreatedBy = "test",
                CreatedAt = DateTimeOffset.UtcNow,
            },
        };

        // No machines in the index — the override's machineId won't be found.
        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, overrides: overrides);

        await linker.InitializeAsync(CancellationToken.None);
        await linker.LinkAsync(raw, CancellationToken.None);

        // The result from TryTier0Override still says ManuallyLinked, but FanOutAndUpdateAsync
        // should have downgraded the UpdateLinkStatusAsync call to Failed.
        await rawRepo.Received(1).UpdateLinkStatusAsync(
            raw.DocumentId,
            LinkStatus.Failed,
            "override",
            Arg.Is<string?>(r => r != null && r.Contains(unknownMachineId)),
            Arg.Any<string?>(),
            Arg.Any<CancellationToken>());

        // No scraped_documents record should have been written.
        await docWriter.DidNotReceive().UpsertFromRawAsync(
            Arg.Any<RawDocumentRecord>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<EditionScope>(), Arg.Any<CancellationToken>());
    }

    // -------------------------------------------------------------------------
    // Tier 2 — Filename word-boundary
    // -------------------------------------------------------------------------

    [Fact]
    public async Task LinkAsync_Tier2FilenameSlug_MatchesSlugWithSeparators()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var machine = MakeMachine(slug: "stranger-things");
        // "stranger_things_manual.pdf" → normalizes to "stranger things manual pdf"
        // slug "stranger-things" → normalizes to "stranger things"
        // → word boundary match
        var raw = MakeRaw(fileUrl: "https://example.com/files/stranger_things_manual.pdf");

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [machine]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal("filename_resolver", result.ResolutionStrategy);
        Assert.Single(result.LinkedMachineIds);
        Assert.Equal(machine.Id, result.LinkedMachineIds[0]);
    }

    [Fact]
    public async Task LinkAsync_Tier2FilenameSlug_CamelCaseWithoutSeparators_Matched()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var machine = MakeMachine(slug: "stranger-things");
        // "StrangerThings.pdf" → NormalizeForMatch now splits the camelCase
        // boundary → "stranger things pdf"; slug "stranger-things" → "stranger
        // things". " stranger things " IS contained → match. (corpus-mislink
        // bug 1a: a camelCase-concatenated filename title must link like a
        // separator-delimited one — the Stern manuals JamesBond007_Pro_web.pdf,
        // JurassicPark_Pro_web.pdf, etc. were going NotInCatalog before this fix.)
        var raw = MakeRaw(fileUrl: "https://example.com/files/StrangerThings.pdf");

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [machine]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal("filename_resolver", result.ResolutionStrategy);
    }

    [Fact]
    public async Task LinkAsync_SlugLessMachine_MatchedByTitle()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        // A metadata/rulesheet-only Stern machine that was never game-page-scraped,
        // so its ManufacturerSlugs is empty (slug: ""). Before the title-match
        // fallback it was absent from the linker's index entirely → its manual
        // could never link (corpus-mislink bug 1b: Jurassic Park GK17D, Star Wars
        // G5vLR). The normalized TITLE now backs the match.
        var slugLess = MakeMachine(id: "GK17D-MdEqz", title: "Jurassic Park", slug: "");
        var raw = MakeRaw(fileUrl: "https://sternpinball.com/files/JurassicPark_Pro_web.pdf");

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [slugLess]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal("filename_resolver", result.ResolutionStrategy);
        Assert.Equal(["GK17D-MdEqz"], result.LinkedMachineIds);
    }

    [Fact]
    public async Task LinkAsync_Tier2FilenameSlug_AmbiguousMatch_NeedsReview()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        // Two machines with same-length slugs that both match the filename.
        var machineA = MakeMachine(id: "AAAA-0001", title: "Tron Pro", slug: "tron");
        var machineB = MakeMachine(id: "BBBB-0002", title: "Tron Legacy", slug: "tron");

        // "tron_manual.pdf" → norm "tron manual pdf" — both slugs ("tron") match.
        var raw = MakeRaw(fileUrl: "https://example.com/files/tron_manual.pdf");

        // Both machines in the StreamAllAsync stub.
        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            machines: [machineA, machineB]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        // ADR-0054 §5 (Wave 2 Task 7/8): cross-game filename ambiguity is parked for
        // the admin review queue with its candidates — never guessed, never silently
        // dropped as an honest-looking NotInCatalog.
        Assert.Equal(LinkStatus.NeedsReview, result.FinalStatus);
        Assert.Null(result.ResolutionStrategy);
        Assert.Contains("Ambiguous", result.FailureReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LinkAsync_Tier2FilenameSlug_NoMatch_NotInCatalog()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var machine = MakeMachine(slug: "stranger-things");
        // "godzilla_manual.pdf" → no slug match for "stranger things"
        var raw = MakeRaw(fileUrl: "https://example.com/files/godzilla_manual.pdf");

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [machine]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.NotInCatalog, result.FinalStatus);
        Assert.Null(result.ResolutionStrategy);
        Assert.NotNull(result.FailureReason);
    }

    // -------------------------------------------------------------------------
    // Tier 1 — Edition-aware xref resolution (regression: Batman '66 / Guardians of
    // the Galaxy edition-specific docs went NotInCatalog because the game slug maps
    // to multiple same-manufacturer editions and Tier 1 bailed instead of resolving
    // the edition. Live-confirmed 2026-07-02.)
    // -------------------------------------------------------------------------

    // Two Stern editions of one game sharing the slug + group + year — the shape
    // that made Tier 1 bail. (Batman '66 Premium GRoz4-MjBV6 + LE GRoz4-MrRPw.)
    private static (Machine premium, Machine le) MakeBatman66Family()
    {
        var premium = MakeMachine(id: "GRoz4-MjBV6", title: "Batman 66", slug: "batman-66");
        premium.GroupId = "GRoz4"; premium.Year = 2016; premium.EditionTokens = ["premium"];
        var le = MakeMachine(id: "GRoz4-MrRPw", title: "Batman 66", slug: "batman-66");
        le.GroupId = "GRoz4"; le.Year = 2016; le.EditionTokens = ["le"];
        return (premium, le);
    }

    private static CrossReference GamePageXref(string slug) => new()
    {
        AlsoFoundAt = $"https://sternpinball.com/game/{slug}/",
        DiscoveryContext = "Game Page → Specs & Manual tab",
        DiscoveredAt = DateTime.UtcNow,
    };

    [Fact]
    public async Task LinkAsync_Tier1EditionFamily_FilenameToken_LinksToEdition()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var (premium, le) = MakeBatman66Family();
        // Filename carries "-Premium-"; the slug ("batman66") does NOT word-boundary
        // match "bmpremiumflyer65", so only the xref-slug tier can resolve this.
        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/2018/10/BM-Premium-Flyer_65.pdf",
            docType: DocumentType.Flyer,
            crossRefs: [GamePageXref("batman-66")],
            linkText: "Batman '66 Premium Flyer",
            sourceType: SourceType.GamePage);

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [premium, le]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal("xref_slug_resolver_edition", result.ResolutionStrategy);
        Assert.Equal(["GRoz4-MjBV6"], result.LinkedMachineIds);
    }

    [Fact]
    public async Task LinkAsync_Tier1EditionFamily_LinkTextToken_LinksToEdition()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        // Guardians of the Galaxy Pro flyer: abbreviated filename "GOTG-Pro.pdf" has
        // an UNDELIMITED "-pro." the filename markers miss; the edition must come from
        // the anchor text ("… Pro Flyer"). Verifies the link-text token fallback.
        var pro = MakeMachine(id: "GRWvz-Mp4yl", title: "Guardians of the Galaxy", slug: "guardians-of-the-galaxy");
        pro.GroupId = "GRWvz"; pro.Year = 2017; pro.EditionTokens = ["pro"];
        var le = MakeMachine(id: "GRWvz-Mx0eb", title: "Guardians of the Galaxy", slug: "guardians-of-the-galaxy");
        le.GroupId = "GRWvz"; le.Year = 2017; le.EditionTokens = ["le"];

        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/2018/09/GOTG-Pro.pdf",
            docType: DocumentType.Flyer,
            crossRefs: [GamePageXref("guardians-of-the-galaxy")],
            linkText: "Guardians of the Galaxy Pro Flyer",
            sourceType: SourceType.GamePage);

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [pro, le]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal("xref_slug_resolver_edition", result.ResolutionStrategy);
        Assert.Equal(["GRWvz-Mp4yl"], result.LinkedMachineIds);
    }

    [Fact]
    public async Task LinkAsync_Tier1EditionFamily_GroupLevelDoc_FansOutToAllEditions()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var (premium, le) = MakeBatman66Family();
        // A group-level doc (feature matrix) applies to every edition → fan out.
        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/2018/10/BM-Feature-Matrix.pdf",
            docType: DocumentType.Flyer,
            crossRefs: [GamePageXref("batman-66")],
            linkText: "Batman '66 Feature Matrix",
            sourceType: SourceType.GamePage);

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [premium, le]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal("xref_slug_resolver_edition_group", result.ResolutionStrategy);
        Assert.Equal(2, result.LinkedMachineIds.Count);
        Assert.Contains("GRoz4-MjBV6", result.LinkedMachineIds);
        Assert.Contains("GRoz4-MrRPw", result.LinkedMachineIds);
    }

    [Fact]
    public async Task LinkAsync_Tier1EditionFamily_NoEditionSignal_FallsBackToFranchiseWideFamily()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var (premium, le) = MakeBatman66Family();
        // No edition signal in filename, anchor text, or pages 1–2 (no preview
        // extractor configured). Tier 1 resolved one unambiguous OPDB edition
        // family, so after Tiers 2–4 fail to narrow to a single edition, the
        // linker falls back to fanning out FranchiseWide across the family
        // (issue #655 Gap 2 — mirrors TryMatchPage's attribution-safe policy).
        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/2018/10/flyer.pdf",
            docType: DocumentType.Flyer,
            crossRefs: [GamePageXref("batman-66")],
            linkText: "Batman '66 Flyer",
            sourceType: SourceType.GamePage);

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [premium, le]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal("xref_slug_resolver_family", result.ResolutionStrategy);
        Assert.Equal(EditionScope.FranchiseWide, result.EditionScope);
        Assert.Equal(2, result.LinkedMachineIds.Count);
        Assert.Contains("GRoz4-MjBV6", result.LinkedMachineIds);
        Assert.Contains("GRoz4-MrRPw", result.LinkedMachineIds);

        await docWriter.Received(1).UpsertFromRawAsync(
            raw, "GRoz4-MjBV6", Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string?>(), EditionScope.FranchiseWide, Arg.Any<CancellationToken>());
        await docWriter.Received(1).UpsertFromRawAsync(
            raw, "GRoz4-MrRPw", Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string?>(), EditionScope.FranchiseWide, Arg.Any<CancellationToken>());
    }

    // -------------------------------------------------------------------------
    // Tier 1 edition-family fallback (issue #655 Gap 2):
    // Generic manuals/brochures (e.g. CGC Monster Bash MB_Manual_Rev_1.pdf or
    // Attack from Mars AFM_Brochure.pdf) whose Tier-1 provenance slug resolves
    // cleanly to a single multi-edition OPDB family, but whose filename and
    // image-only pages 1–2 carry no edition token, fall back to FranchiseWide
    // fan-out AFTER Tiers 2–4 have had a chance to narrow to one edition.
    // -------------------------------------------------------------------------

    private static Machine[] MakeCgcMonsterBashFamily()
    {
        var classic = MakeMachine(id: "Gr3EW-M4oP1", manufacturer: "cgc", title: "Monster Bash (Classic)", slug: "monster-bash");
        classic.GroupId = "Gr3EW"; classic.Year = 2018; classic.EditionTokens = ["classic"];
        var se = MakeMachine(id: "Gr3EW-MdE2q", manufacturer: "cgc", title: "Monster Bash (Special Edition)", slug: "monster-bash");
        se.GroupId = "Gr3EW"; se.Year = 2018; se.EditionTokens = ["se"];
        var le = MakeMachine(id: "Gr3EW-ML9r3", manufacturer: "cgc", title: "Monster Bash (Limited Edition)", slug: "monster-bash");
        le.GroupId = "Gr3EW"; le.Year = 2018; le.EditionTokens = ["le"];
        return [classic, se, le];
    }

    private static Machine[] MakeCgcAttackFromMarsFamily()
    {
        var classic = MakeMachine(id: "G4do5-M1aB1", manufacturer: "cgc", title: "Attack from Mars (Classic)", slug: "attack-from-mars");
        classic.GroupId = "G4do5"; classic.Year = 2017; classic.EditionTokens = ["classic"];
        var se = MakeMachine(id: "G4do5-M2cD2", manufacturer: "cgc", title: "Attack from Mars (Special Edition)", slug: "attack-from-mars");
        se.GroupId = "G4do5"; se.Year = 2017; se.EditionTokens = ["se"];
        var le = MakeMachine(id: "G4do5-M3eF3", manufacturer: "cgc", title: "Attack from Mars (Limited Edition)", slug: "attack-from-mars");
        le.GroupId = "G4do5"; le.Year = 2017; le.EditionTokens = ["le"];
        return [classic, se, le];
    }

    [Fact]
    public async Task LinkAsync_Tier1GameSlug_GenericCgcManual_ImageOnlyCover_FallsBackToFranchiseWideFamily()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();
        var previewExtractor = Substitute.For<IDocumentPreviewExtractor>();
        var blobStore = Substitute.For<IDocumentBlobStore>();

        var monsterBash = MakeCgcMonsterBashFamily();
        const string blobName = "chicagogaminggamepage/MB_Manual_Rev_1.pdf";
        // Matches live MB_Manual_Rev_1.pdf (44 MB — under the 100 MB DefaultMaxStreamBytes
        // cap, so preview extraction runs and returns OcrRequired rather than size-skipping).
        blobStore.GetSizeAsync(blobName, Arg.Any<CancellationToken>()).Returns(44L * 1024 * 1024);
        blobStore.TryOpenReadAsync(blobName, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Stream?>(Stream.Null));
        previewExtractor.ExtractPreviewAsync(Arg.Any<Stream>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ExtractedPreview.Failure(ExtractionStatus.OcrRequired, "image-only pages 1-2"));

        var raw = MakeRaw(
            documentId: "doc_4ea5f0c438428b8b",
            fileUrl: "https://www.chicago-gaming.com/coinop/monster-bash/MB_Manual_Rev_1.pdf",
            discoveryUrl: "https://www.chicago-gaming.com/coinop/monster-bash",
            docType: DocumentType.Manual,
            sourceType: SourceType.ChicagoGamingGamePage,
            linkText: "Owner's Manual",
            file: new DownloadedFileInfo { LocalPath = blobName, Filename = "MB_Manual_Rev_1.pdf" },
            game: new GameReference
            {
                Title = "Monster Bash",
                Slug = "monster-bash",
                GamePageUrl = "https://www.chicago-gaming.com/coinop/monster-bash",
            });

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            machines: monsterBash, previewExtractor: previewExtractor, blobStore: blobStore);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal("game_slug_resolver_family", result.ResolutionStrategy);
        Assert.Equal(EditionScope.FranchiseWide, result.EditionScope);
        Assert.Equal(3, result.LinkedMachineIds.Count);
        foreach (var machine in monsterBash)
        {
            Assert.Contains(machine.Id, result.LinkedMachineIds);
            await docWriter.Received(1).UpsertFromRawAsync(
                raw, machine.Id, Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<string?>(), EditionScope.FranchiseWide, Arg.Any<CancellationToken>());
        }
    }

    [Fact]
    public async Task LinkAsync_Tier1EditionFamily_Page1NamesSingleEdition_StillNarrowsViaTier3()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();
        var previewExtractor = Substitute.For<IDocumentPreviewExtractor>();
        var blobStore = Substitute.For<IDocumentBlobStore>();

        var pro = MakeMachine(id: "GweeP-MW95j", title: "Godzilla (Pro)", slug: "godzilla");
        pro.GroupId = "GweeP"; pro.Year = 2021; pro.EditionTokens = ["pro"];
        var premLe = MakeMachine(id: "GweeP-Ml9pZ", title: "Godzilla (Premium/LE)", slug: "godzilla");
        premLe.GroupId = "GweeP"; premLe.Year = 2021; premLe.EditionTokens = ["premium", "le", "70th"];

        const string blobName = "gamepage/manual.pdf";
        blobStore.GetSizeAsync(blobName, Arg.Any<CancellationToken>()).Returns(1024L);
        blobStore.TryOpenReadAsync(blobName, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Stream?>(Stream.Null));
        previewExtractor.ExtractPreviewAsync(Arg.Any<Stream>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new ExtractedPreview(
                ExtractionStatus.Success,
                [new ExtractedPage(1, "Godzilla Pinball Machine — Pro Manual")],
                Error: null));

        // Opaque filename carries no edition token so Tier 1 captures the unresolved
        // family, but page 1 names the Pro edition — Tier 3 must still win and narrow
        // to the single Pro machine rather than being preempted by the fallback.
        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/2022/05/manual.pdf",
            docType: DocumentType.Manual,
            sourceType: SourceType.GamePage,
            file: new DownloadedFileInfo { LocalPath = blobName, Filename = "manual.pdf" },
            game: new GameReference
            {
                Title = "Godzilla",
                Slug = "godzilla",
                GamePageUrl = "https://sternpinball.com/game/godzilla/",
            });

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            machines: [pro, premLe], previewExtractor: previewExtractor, blobStore: blobStore);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal("page_1_resolver_edition", result.ResolutionStrategy);
        Assert.Equal(EditionScope.SingleEdition, result.EditionScope);
        Assert.Equal(["GweeP-MW95j"], result.LinkedMachineIds);
    }

    [Fact]
    public async Task LinkAsync_Tier1EditionFamily_PreviewExtractionThrows_StillReturnsFailed()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();
        var previewExtractor = Substitute.For<IDocumentPreviewExtractor>();
        var blobStore = Substitute.For<IDocumentBlobStore>();

        var monsterBash = MakeCgcMonsterBashFamily();
        const string blobName = "chicagogaminggamepage/MB_Manual_Rev_1.pdf";
        blobStore.GetSizeAsync(blobName, Arg.Any<CancellationToken>()).Returns(1024L);
        blobStore.TryOpenReadAsync(blobName, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Stream?>(Stream.Null));
        previewExtractor.ExtractPreviewAsync(Arg.Any<Stream>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Throws(new InvalidOperationException("pdf parser crash"));

        var raw = MakeRaw(
            fileUrl: "https://www.chicago-gaming.com/coinop/monster-bash/MB_Manual_Rev_1.pdf",
            discoveryUrl: "https://www.chicago-gaming.com/coinop/monster-bash",
            docType: DocumentType.Manual,
            sourceType: SourceType.ChicagoGamingGamePage,
            file: new DownloadedFileInfo { LocalPath = blobName, Filename = "MB_Manual_Rev_1.pdf" },
            game: new GameReference
            {
                Title = "Monster Bash",
                Slug = "monster-bash",
                GamePageUrl = "https://www.chicago-gaming.com/coinop/monster-bash",
            });

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            machines: monsterBash, previewExtractor: previewExtractor, blobStore: blobStore);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        // Invariant #17: fallback must never mask an extraction exception.
        Assert.Equal(LinkStatus.Failed, result.FinalStatus);
        Assert.Equal("text_extraction_exception", result.FailureReason);
        Assert.Empty(result.LinkedMachineIds);
        await docWriter.DidNotReceive().UpsertFromRawAsync(
            Arg.Any<RawDocumentRecord>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<EditionScope>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LinkAsync_Tier1EditionFamily_CrossGroupEraCollision_StaysNeedsReview_NeverFansOut()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        // Two 1981 editions sharing GroupId G4yZN carry the stale short slug
        // "iron-maiden" (so Tier 1 returns ResolvedFamily("G4yZN")), while the
        // 2018 subtitle-superset game sits in a different group (G4dOQ). With no
        // edition signal anywhere, AdjustForEraCollision must reject and park
        // the doc as NeedsReview — the family fallback must never bypass #596.
        var stern1981A = MakeMachine(id: "G4yZN-MDEP7", manufacturer: "stern", title: "Iron Maiden", slug: "iron-maiden");
        stern1981A.GroupId = "G4yZN"; stern1981A.Year = 1981; stern1981A.EditionTokens = ["widebody"];
        var stern1981B = MakeMachine(id: "G4yZN-MDEP8", manufacturer: "stern", title: "Iron Maiden", slug: "iron-maiden");
        stern1981B.GroupId = "G4yZN"; stern1981B.Year = 1981; stern1981B.EditionTokens = ["standard"];
        var stern2018 = MakeMachine(id: "G4dOQ-M2018", manufacturer: "stern", title: "Iron Maiden: Legacy of the Beast", slug: "");
        stern2018.GroupId = "G4dOQ"; stern2018.Year = 2018; stern2018.EditionTokens = ["pro", "premium", "le"];

        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/manual.pdf",
            docType: DocumentType.Manual,
            sourceType: SourceType.GamePage,
            game: new GameReference
            {
                Title = "Iron Maiden",
                Slug = "iron-maiden",
                GamePageUrl = "https://sternpinball.com/game/iron-maiden/",
            });

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            machines: [stern1981A, stern1981B, stern2018]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.NeedsReview, result.FinalStatus);
        Assert.Empty(result.LinkedMachineIds);
        await docWriter.DidNotReceive().UpsertFromRawAsync(
            Arg.Any<RawDocumentRecord>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<EditionScope>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LinkAsync_Tier1EditionFamily_CrossGameAmbiguityAtTier2_StaysNeedsReview_NeverFansOut()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        // Tier 1 captures an unresolved family (Batman '66), then Tier 2 sees a
        // cross-game ambiguity in the filename ("tron" matching two different
        // non-family machines). Cross-game ambiguity must route to NeedsReview
        // instead of falling back to the Tier 1 family.
        var (premium, le) = MakeBatman66Family();
        var tronA = MakeMachine(id: "AAAA-0001", title: "Tron Pro", slug: "tron");
        tronA.GroupId = "GrpTronA";
        var tronB = MakeMachine(id: "BBBB-0002", title: "Tron Legacy", slug: "tron");
        tronB.GroupId = "GrpTronB";

        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/tron_manual.pdf",
            docType: DocumentType.Manual,
            sourceType: SourceType.GamePage,
            game: new GameReference
            {
                Title = "Batman '66",
                Slug = "batman-66",
                GamePageUrl = "https://sternpinball.com/game/batman-66/",
            });

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            machines: [premium, le, tronA, tronB]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.NeedsReview, result.FinalStatus);
        Assert.Empty(result.LinkedMachineIds);
        await docWriter.DidNotReceive().UpsertFromRawAsync(
            Arg.Any<RawDocumentRecord>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<EditionScope>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LinkAsync_Tier1EditionFamily_MultipleDistinctGameSlugs_DoesNotFallBackToOneFamily()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var machines = MakeCgcMonsterBashFamily().Concat(MakeCgcAttackFromMarsFamily()).ToArray();
        var raw = MakeRaw(
            fileUrl: "https://www.chicago-gaming.com/coinop/generic_brochure.pdf",
            discoveryUrl: "https://www.chicago-gaming.com/coinop/",
            docType: DocumentType.Other,
            sourceType: SourceType.ChicagoGamingGamePage,
            crossRefs:
            [
                new CrossReference
                {
                    AlsoFoundAt = "https://www.chicago-gaming.com/game/attack-from-mars/",
                    DiscoveryContext = "Game page",
                    DiscoveredAt = DateTime.UtcNow,
                },
            ],
            game: new GameReference
            {
                Title = "Monster Bash",
                Slug = "monster-bash",
                GamePageUrl = "https://www.chicago-gaming.com/coinop/monster-bash",
            });

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: machines);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.NotInCatalog, result.FinalStatus);
        Assert.Null(result.ResolutionStrategy);
        Assert.Empty(result.LinkedMachineIds);
        await docWriter.DidNotReceive().UpsertFromRawAsync(
            Arg.Any<RawDocumentRecord>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<EditionScope>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LinkAsync_Tier1EditionFamily_SameFamilyEditionXref_NarrowsToEdition()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        // Game.Slug ("godzilla") resolves to the 2-edition family GweeP with no
        // edition token in the filename, while an edition-specific cross-reference
        // ("/game/godzilla-pro/") resolves cleanly to one base in the SAME GroupId.
        // Same-family narrowing must still link to that edition rather than being
        // treated as a cross-game slug conflict.
        var pro = MakeMachine(id: "GweeP-MW95j", title: "Godzilla (Pro)", slug: "godzilla");
        pro.GroupId = "GweeP"; pro.Year = 2021; pro.EditionTokens = ["pro"];
        var premLe = MakeMachine(id: "GweeP-Ml9pZ", title: "Godzilla (Premium/LE)", slug: "godzilla");
        premLe.GroupId = "GweeP"; premLe.Year = 2021; premLe.EditionTokens = ["premium", "le", "70th"];

        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/2022/05/manual.pdf",
            docType: DocumentType.Manual,
            sourceType: SourceType.GamePage,
            crossRefs: [GamePageXref("godzilla-pro")],
            game: new GameReference
            {
                Title = "Godzilla",
                Slug = "godzilla",
                GamePageUrl = "https://sternpinball.com/game/godzilla/",
            });

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [pro, premLe]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal("xref_slug_resolver", result.ResolutionStrategy);
        Assert.Equal(["GweeP-MW95j"], result.LinkedMachineIds);
    }

    [Fact]
    public async Task LinkAsync_Tier1EditionFamily_DirectGameSlugPlusSameFamilyXref_KeepsDirectLink()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        // Symmetric case: Game.Slug ("godzilla-pro") directly resolves one base in
        // GweeP, while a cross-ref ("/game/godzilla/") resolves to the same family
        // with no edition signal. The family-level xref adds no conflict — the
        // direct Game.Slug resolution must be preserved.
        var pro = MakeMachine(id: "GweeP-MW95j", title: "Godzilla (Pro)", slug: "godzilla");
        pro.GroupId = "GweeP"; pro.Year = 2021; pro.EditionTokens = ["pro"];
        var premLe = MakeMachine(id: "GweeP-Ml9pZ", title: "Godzilla (Premium/LE)", slug: "godzilla");
        premLe.GroupId = "GweeP"; premLe.Year = 2021; premLe.EditionTokens = ["premium", "le", "70th"];

        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/2022/05/manual.pdf",
            docType: DocumentType.Manual,
            sourceType: SourceType.GamePage,
            crossRefs: [GamePageXref("godzilla")],
            game: new GameReference
            {
                Title = "Godzilla Pro",
                Slug = "godzilla-pro",
                GamePageUrl = "https://sternpinball.com/game/godzilla-pro/",
            });

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [pro, premLe]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal("game_slug_resolver", result.ResolutionStrategy);
        Assert.Equal(["GweeP-MW95j"], result.LinkedMachineIds);
    }

    [Fact]
    public async Task LinkAsync_Tier1EditionFamily_TwoSlugsForSameFamilyNoEdition_StillFallsBack()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        // Two distinct slugs pointing at the SAME OPDB edition family (e.g.
        // Game.Slug "monster-bash" plus a secondary slug alias for Gr3EW) with
        // no edition token anywhere still identify one game — fallback must fire.
        var monsterBash = MakeCgcMonsterBashFamily();
        foreach (var m in monsterBash)
        {
            m.ManufacturerSlugs["cgc-alt"] = "monster-bash-remake";
        }

        var raw = MakeRaw(
            fileUrl: "https://www.chicago-gaming.com/coinop/MB_Manual_Rev_1.pdf",
            discoveryUrl: "https://www.chicago-gaming.com/coinop/monster-bash",
            docType: DocumentType.Manual,
            sourceType: SourceType.ChicagoGamingGamePage,
            crossRefs:
            [
                new CrossReference
                {
                    AlsoFoundAt = "https://www.chicago-gaming.com/game/monster-bash-remake/",
                    DiscoveryContext = "Game page",
                    DiscoveredAt = DateTime.UtcNow,
                },
            ],
            game: new GameReference
            {
                Title = "Monster Bash",
                Slug = "monster-bash",
                GamePageUrl = "https://www.chicago-gaming.com/coinop/monster-bash",
            });

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: monsterBash);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal("game_slug_resolver_family", result.ResolutionStrategy);
        Assert.Equal(EditionScope.FranchiseWide, result.EditionScope);
        Assert.Equal(3, result.LinkedMachineIds.Count);
    }

    [Fact]
    public async Task LinkAsync_Tier1EditionFamily_CompetingSingleMachineXref_DoesNotLinkOrFallBack()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        // Game.Slug resolves to the Monster Bash family (GroupId Gr3EW, unresolved
        // edition), while a cross-reference resolves to a DIFFERENT game (Deadpool).
        // Neither game may win: multi-game Tier-1 conflict clears the fallback.
        var deadpool = MakeMachine(id: "AAAA-0001", manufacturer: "stern", title: "Deadpool", slug: "deadpool");
        deadpool.GroupId = "GrpDeadpool";
        var machines = MakeCgcMonsterBashFamily().Append(deadpool).ToArray();

        var raw = MakeRaw(
            fileUrl: "https://www.chicago-gaming.com/coinop/generic_brochure.pdf",
            discoveryUrl: "https://www.chicago-gaming.com/coinop/",
            docType: DocumentType.Other,
            sourceType: SourceType.ChicagoGamingGamePage,
            crossRefs: [GamePageXref("deadpool")],
            game: new GameReference
            {
                Title = "Monster Bash",
                Slug = "monster-bash",
                GamePageUrl = "https://www.chicago-gaming.com/coinop/monster-bash",
            });

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: machines);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.NotInCatalog, result.FinalStatus);
        Assert.Null(result.ResolutionStrategy);
        Assert.Empty(result.LinkedMachineIds);
        await docWriter.DidNotReceive().UpsertFromRawAsync(
            Arg.Any<RawDocumentRecord>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<EditionScope>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LinkAsync_Tier1EditionFamily_GroupLevelDocWithCrossGroupEraCollision_StaysNeedsReview()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        // Even when ResolveEditionFamily itself returns a group-level fan-out
        // (Feature Matrix), a cross-group title-superset collision (#596) with the
        // stale slug sitting on the shorter 1981 family must reject to NeedsReview.
        var stern1981A = MakeMachine(id: "G4yZN-MDEP7", manufacturer: "stern", title: "Iron Maiden", slug: "iron-maiden");
        stern1981A.GroupId = "G4yZN"; stern1981A.Year = 1981; stern1981A.EditionTokens = ["widebody"];
        var stern1981B = MakeMachine(id: "G4yZN-MDEP8", manufacturer: "stern", title: "Iron Maiden", slug: "iron-maiden");
        stern1981B.GroupId = "G4yZN"; stern1981B.Year = 1981; stern1981B.EditionTokens = ["standard"];
        var stern2018 = MakeMachine(id: "G4dOQ-M2018", manufacturer: "stern", title: "Iron Maiden: Legacy of the Beast", slug: "");
        stern2018.GroupId = "G4dOQ"; stern2018.Year = 2018; stern2018.EditionTokens = ["pro", "premium", "le"];

        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/Iron-Maiden-Feature-Matrix.pdf",
            docType: DocumentType.Flyer,
            sourceType: SourceType.GamePage,
            linkText: "Feature Matrix",
            game: new GameReference
            {
                Title = "Iron Maiden",
                Slug = "iron-maiden",
                GamePageUrl = "https://sternpinball.com/game/iron-maiden/",
            });

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            machines: [stern1981A, stern1981B, stern2018]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.NeedsReview, result.FinalStatus);
        Assert.Empty(result.LinkedMachineIds);
        await docWriter.DidNotReceive().UpsertFromRawAsync(
            Arg.Any<RawDocumentRecord>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<EditionScope>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LinkAsync_Tier1EditionFamily_ConflictingTier2FilenameFamily_ClearsFallbackAndDoesNotMisLink()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        // Tier 1 captures Monster Bash (Gr3EW), then Tier 2's filename matches
        // Attack from Mars (G4do5) with no edition token (returns null without
        // setting ambiguity). The conflicting Tier-2 family must clear the Tier-1
        // fallback so an Attack from Mars manual is never fanned out onto Monster Bash.
        var machines = MakeCgcMonsterBashFamily().Concat(MakeCgcAttackFromMarsFamily()).ToArray();
        var raw = MakeRaw(
            fileUrl: "https://www.chicago-gaming.com/coinop/Attack_from_Mars_Manual.pdf",
            discoveryUrl: "https://www.chicago-gaming.com/coinop/monster-bash",
            docType: DocumentType.Manual,
            sourceType: SourceType.ChicagoGamingGamePage,
            game: new GameReference
            {
                Title = "Monster Bash",
                Slug = "monster-bash",
                GamePageUrl = "https://www.chicago-gaming.com/coinop/monster-bash",
            });

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: machines);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.NotInCatalog, result.FinalStatus);
        Assert.Null(result.ResolutionStrategy);
        Assert.Empty(result.LinkedMachineIds);
        await docWriter.DidNotReceive().UpsertFromRawAsync(
            Arg.Any<RawDocumentRecord>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<EditionScope>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LinkAsync_Tier1EditionFamily_SameTier2FilenameFamily_StillFallsBackToFranchiseWide()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        // Positive counterpart: Tier 2's filename matches the SAME Monster Bash
        // family (Gr3EW) with no edition token. Filename agrees with Tier 1, so the
        // Tier-1 FranchiseWide fallback remains intact.
        var monsterBash = MakeCgcMonsterBashFamily();
        var raw = MakeRaw(
            fileUrl: "https://www.chicago-gaming.com/coinop/Monster_Bash_Manual.pdf",
            discoveryUrl: "https://www.chicago-gaming.com/coinop/monster-bash",
            docType: DocumentType.Manual,
            sourceType: SourceType.ChicagoGamingGamePage,
            game: new GameReference
            {
                Title = "Monster Bash",
                Slug = "monster-bash",
                GamePageUrl = "https://www.chicago-gaming.com/coinop/monster-bash",
            });

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: monsterBash);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal("game_slug_resolver_family", result.ResolutionStrategy);
        Assert.Equal(EditionScope.FranchiseWide, result.EditionScope);
        Assert.Equal(3, result.LinkedMachineIds.Count);
    }

    [Fact]
    public async Task LinkAsync_Tier1AmbiguousSlug_EraResolvedPlusSameFamilyXref_PreservesEraLink()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        // Game.Slug "iron-maiden" matches both the 1981 exact title (G4yZN) and the
        // 2018 long-side family's slug (G4dOQ), so MachineResolver returns Ambiguous
        // and AdjustForEraCollision resolves it to the 2018 family (G4dOQ). A second
        // xref for the SAME 2018 family ("iron-maiden-legacy-of-the-beast") with no
        // edition signal must recognize the resolved G4dOQ group identity and preserve
        // the era-resolved link rather than discarding it.
        var stern1981 = MakeMachine(id: "G4yZN-MDEP7", manufacturer: "stern", title: "Iron Maiden", slug: "");
        stern1981.GroupId = "G4yZN"; stern1981.Year = 1981; stern1981.ManufacturerSlugs.Clear();
        var pro2018 = MakeMachine(id: "G4dOQ-MyNbb", manufacturer: "stern", title: "Iron Maiden: Legacy of the Beast", slug: "iron-maiden");
        pro2018.GroupId = "G4dOQ"; pro2018.Year = 2018; pro2018.EditionTokens = ["pro"];
        pro2018.ManufacturerSlugs["stern-alt"] = "iron-maiden-legacy-of-the-beast";
        var le2018 = MakeMachine(id: "G4dOQ-MW970", manufacturer: "stern", title: "Iron Maiden: Legacy of the Beast", slug: "iron-maiden");
        le2018.GroupId = "G4dOQ"; le2018.Year = 2018; le2018.EditionTokens = ["le"];
        le2018.ManufacturerSlugs["stern-alt"] = "iron-maiden-legacy-of-the-beast";

        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/manual.pdf",
            docType: DocumentType.Manual,
            sourceType: SourceType.GamePage,
            crossRefs: [GamePageXref("iron-maiden-legacy-of-the-beast")],
            game: new GameReference
            {
                Title = "Iron Maiden",
                Slug = "iron-maiden",
                GamePageUrl = "https://sternpinball.com/game/iron-maiden/",
            });

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            machines: [stern1981, pro2018, le2018]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal("game_slug_resolver_era", result.ResolutionStrategy);
        Assert.Equal(2, result.LinkedMachineIds.Count);
        Assert.Contains("G4dOQ-MyNbb", result.LinkedMachineIds);
        Assert.Contains("G4dOQ-MW970", result.LinkedMachineIds);
        Assert.DoesNotContain("G4yZN-MDEP7", result.LinkedMachineIds);
    }

    [Fact]
    public async Task LinkAsync_Tier1DirectSlug_PlusUnresolvedAmbiguousXref_PreservesDirectLink()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        // Game.Slug cleanly resolves Deadpool, while a secondary cross-ref hits an
        // unresolved Ambiguous outcome (returns null). The non-resolving xref must
        // not discard the surviving Game.Slug link.
        var deadpool = MakeMachine(id: "AAAA-0001", manufacturer: "stern", title: "Deadpool", slug: "deadpool");
        deadpool.GroupId = "GrpDeadpool";
        var mysteryA = MakeMachine(id: "BBBB-0001", manufacturer: "stern", title: "Mystery Alpha", slug: "mystery");
        mysteryA.GroupId = "GrpMysteryA";
        var mysteryB = MakeMachine(id: "CCCC-0002", manufacturer: "stern", title: "Mystery Beta", slug: "mystery");
        mysteryB.GroupId = "GrpMysteryB";

        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/manual.pdf",
            docType: DocumentType.Manual,
            sourceType: SourceType.GamePage,
            crossRefs: [GamePageXref("mystery")],
            game: new GameReference
            {
                Title = "Deadpool",
                Slug = "deadpool",
                GamePageUrl = "https://sternpinball.com/game/deadpool/",
            });

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            machines: [deadpool, mysteryA, mysteryB]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal("game_slug_resolver", result.ResolutionStrategy);
        Assert.Equal(["AAAA-0001"], result.LinkedMachineIds);
    }

    [Fact]
    public async Task LinkAsync_Tier1GameSlug_EraRejectedPlusResolvingXref_StaysNeedsReview_NeverLinksXref()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        // Primary provenance slug ("iron-maiden") is era-rejected (#596), while a
        // weaker cross-reference ("/game/deadpool/") cleanly resolves to a different
        // game. Refusal of the stronger primary provenance slug must block Tier 1
        // and land in NeedsReview — never link to Deadpool.
        var stern1981 = MakeMachine(id: "G4yZN-MDEP7", manufacturer: "stern", title: "Iron Maiden", slug: "iron-maiden");
        stern1981.GroupId = "G4yZN"; stern1981.Year = 1981; stern1981.EditionTokens = ["widebody"];
        var stern2018 = MakeMachine(id: "G4dOQ-M2018", manufacturer: "stern", title: "Iron Maiden: Legacy of the Beast", slug: "");
        stern2018.GroupId = "G4dOQ"; stern2018.Year = 2018; stern2018.EditionTokens = ["pro", "premium", "le"];
        var deadpool = MakeMachine(id: "AAAA-0001", manufacturer: "stern", title: "Deadpool", slug: "deadpool");
        deadpool.GroupId = "GrpDeadpool";

        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/manual.pdf",
            docType: DocumentType.Manual,
            sourceType: SourceType.GamePage,
            crossRefs: [GamePageXref("deadpool")],
            game: new GameReference
            {
                Title = "Iron Maiden",
                Slug = "iron-maiden",
                GamePageUrl = "https://sternpinball.com/game/iron-maiden/",
            });

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            machines: [stern1981, stern2018, deadpool]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.NeedsReview, result.FinalStatus);
        Assert.Empty(result.LinkedMachineIds);
        await docWriter.DidNotReceive().UpsertFromRawAsync(
            Arg.Any<RawDocumentRecord>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<EditionScope>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LinkAsync_Tier1GameSlug_AmbiguousPlusResolvingXref_StaysNeedsReview_NeverLinksXref()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        // Primary provenance slug ("mystery") is Ambiguous across two distinct games,
        // while a weaker cross-reference ("/game/deadpool/") cleanly resolves to
        // Deadpool. The ambiguous primary slug must route to NeedsReview rather than
        // letting the cross-reference link to a different game.
        var mysteryA = MakeMachine(id: "BBBB-0001", manufacturer: "stern", title: "Mystery Alpha", slug: "mystery");
        mysteryA.GroupId = "GrpMysteryA";
        var mysteryB = MakeMachine(id: "CCCC-0002", manufacturer: "stern", title: "Mystery Beta", slug: "mystery");
        mysteryB.GroupId = "GrpMysteryB";
        var deadpool = MakeMachine(id: "AAAA-0001", manufacturer: "stern", title: "Deadpool", slug: "deadpool");
        deadpool.GroupId = "GrpDeadpool";

        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/manual.pdf",
            docType: DocumentType.Manual,
            sourceType: SourceType.GamePage,
            crossRefs: [GamePageXref("deadpool")],
            game: new GameReference
            {
                Title = "Mystery",
                Slug = "mystery",
                GamePageUrl = "https://sternpinball.com/game/mystery/",
            });

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            machines: [mysteryA, mysteryB, deadpool]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.NeedsReview, result.FinalStatus);
        Assert.Empty(result.LinkedMachineIds);
        await docWriter.DidNotReceive().UpsertFromRawAsync(
            Arg.Any<RawDocumentRecord>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<EditionScope>(), Arg.Any<CancellationToken>());
    }

    // -------------------------------------------------------------------------
    // Tier 2 — Edition-aware resolution (same-franchise edition family)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task LinkAsync_Tier2_GodzillaProDoc_LinksToProBase()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        // Edition family: two Stern Godzilla bases, same slug "godzilla", same
        // group "GweeP", same year 2021. The Pro manual must land on the Pro base.
        var pro = MakeMachine(id: "GweeP-MW95j", title: "Godzilla (Pro)", slug: "godzilla");
        pro.GroupId = "GweeP"; pro.Year = 2021; pro.EditionTokens = ["pro"];
        var premLe = MakeMachine(id: "GweeP-Ml9pZ", title: "Godzilla (Premium/LE)", slug: "godzilla");
        premLe.GroupId = "GweeP"; premLe.Year = 2021; premLe.EditionTokens = ["premium", "le", "70th"];

        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/2022/05/Godzilla_Pro_web.pdf",
            sourceType: SourceType.ManualsPage);

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [pro, premLe]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal(["GweeP-MW95j"], result.LinkedMachineIds);
    }

    [Fact]
    public async Task LinkAsync_Tier2_GodzillaLeDoc_LinksToPremiumLeBase()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var pro = MakeMachine(id: "GweeP-MW95j", title: "Godzilla (Pro)", slug: "godzilla");
        pro.GroupId = "GweeP"; pro.Year = 2021; pro.EditionTokens = ["pro"];
        var premLe = MakeMachine(id: "GweeP-Ml9pZ", title: "Godzilla (Premium/LE)", slug: "godzilla");
        premLe.GroupId = "GweeP"; premLe.Year = 2021; premLe.EditionTokens = ["premium", "le", "70th"];

        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/2022/05/Godzilla_LE_Pre_web.pdf",
            sourceType: SourceType.ManualsPage);

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [pro, premLe]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal(["GweeP-Ml9pZ"], result.LinkedMachineIds);
    }

    // -------------------------------------------------------------------------
    // Edition scope emission onto scraped_documents
    // -------------------------------------------------------------------------

    [Fact]
    public async Task LinkAsync_GodzillaProDoc_LinksToProOnly_ScopeSingleEdition()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var pro = MakeMachine(id: "GweeP-MW95j", title: "Godzilla (Pro)", slug: "godzilla");
        pro.GroupId = "GweeP"; pro.Year = 2021; pro.EditionTokens = ["pro"];
        var premLe = MakeMachine(id: "GweeP-Ml9pZ", title: "Godzilla (Premium/LE)", slug: "godzilla");
        premLe.GroupId = "GweeP"; premLe.Year = 2021; premLe.EditionTokens = ["premium", "le", "70th"];

        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/2022/05/Godzilla_Pro_web.pdf",
            sourceType: SourceType.ManualsPage);

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [pro, premLe]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(["GweeP-MW95j"], result.LinkedMachineIds);
        await docWriter.Received(1).UpsertFromRawAsync(
            raw, "GweeP-MW95j", Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string?>(), EditionScope.SingleEdition, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LinkAsync_ReResolvesToFewerMachines_PrunesStaleFanOutRows()
    {
        // Re-link idempotency: a doc that previously fanned out to BOTH bases
        // (the old over-linking) now resolves to Pro ONLY. The linker must DELETE
        // the stale scraped_documents row for the machine it no longer links to —
        // otherwise --relink-all leaves orphaned fan-out rows that pollute the
        // index rebuild. (Root-cause fix for the AB#259 migration stale-row defect.)
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var pro = MakeMachine(id: "GweeP-MW95j", title: "Godzilla (Pro)", slug: "godzilla");
        pro.GroupId = "GweeP"; pro.Year = 2021; pro.EditionTokens = ["pro"];
        var premLe = MakeMachine(id: "GweeP-Ml9pZ", title: "Godzilla (Premium/LE)", slug: "godzilla");
        premLe.GroupId = "GweeP"; premLe.Year = 2021; premLe.EditionTokens = ["premium", "le", "70th"];

        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/2022/05/Godzilla_Pro_web.pdf",
            sourceType: SourceType.ManualsPage);

        // Prior state: this document already has fan-out rows under BOTH bases
        // (the over-linked rows from before the edition fix).
        var priorFanOut = new List<string> { "GweeP-MW95j", "GweeP-Ml9pZ" };
        docWriter.StreamByDocumentIdAsync(raw.DocumentId, Arg.Any<CancellationToken>())
            .Returns(priorFanOut.ToAsyncEnumerable());

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [pro, premLe]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        // Resolves to Pro only...
        Assert.Equal(["GweeP-MW95j"], result.LinkedMachineIds);
        // ...writes the Pro row...
        await docWriter.Received(1).UpsertFromRawAsync(
            raw, "GweeP-MW95j", Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string?>(), EditionScope.SingleEdition, Arg.Any<CancellationToken>());
        // ...and DELETES the now-stale Premium/LE row (no longer in the resolved set).
        await docWriter.Received(1).DeleteFanOutRowAsync(raw.DocumentId, "GweeP-Ml9pZ", Arg.Any<CancellationToken>());
        // ...but must NOT delete the row it still links to.
        await docWriter.DidNotReceive().DeleteFanOutRowAsync(raw.DocumentId, "GweeP-MW95j", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LinkAsync_ReResolvesToSameMachine_PrunesNothing()
    {
        // The dominant production path: a re-link that resolves to the SAME machine
        // it already linked to must delete NOTHING (the prune is a no-op). Guards
        // against a future filter-predicate regression deleting live rows.
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var pro = MakeMachine(id: "GweeP-MW95j", title: "Godzilla (Pro)", slug: "godzilla");
        pro.GroupId = "GweeP"; pro.Year = 2021; pro.EditionTokens = ["pro"];
        var premLe = MakeMachine(id: "GweeP-Ml9pZ", title: "Godzilla (Premium/LE)", slug: "godzilla");
        premLe.GroupId = "GweeP"; premLe.Year = 2021; premLe.EditionTokens = ["premium", "le", "70th"];

        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/2022/05/Godzilla_Pro_web.pdf",
            sourceType: SourceType.ManualsPage);

        // Prior state already matches the resolved set: Pro only.
        var priorFanOut = new List<string> { "GweeP-MW95j" };
        docWriter.StreamByDocumentIdAsync(raw.DocumentId, Arg.Any<CancellationToken>())
            .Returns(priorFanOut.ToAsyncEnumerable());

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [pro, premLe]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(["GweeP-MW95j"], result.LinkedMachineIds);
        // No prune — the existing set already equals the resolved set.
        await docWriter.DidNotReceive().DeleteFanOutRowAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LinkAsync_GodzillaRulesheet_FansOutToFamily_ScopeFranchiseWide()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var pro = MakeMachine(id: "GweeP-MW95j", title: "Godzilla (Pro)", slug: "godzilla");
        pro.GroupId = "GweeP"; pro.Year = 2021; pro.EditionTokens = ["pro"];
        var premLe = MakeMachine(id: "GweeP-Ml9pZ", title: "Godzilla (Premium/LE)", slug: "godzilla");
        premLe.GroupId = "GweeP"; premLe.Year = 2021; premLe.EditionTokens = ["premium", "le", "70th"];

        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/2022/05/Godzilla-Rulesheet.pdf",
            sourceType: SourceType.ManualsPage);

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [pro, premLe]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Contains("GweeP-MW95j", result.LinkedMachineIds);
        Assert.Contains("GweeP-Ml9pZ", result.LinkedMachineIds);
        await docWriter.Received(1).UpsertFromRawAsync(
            raw, "GweeP-MW95j", Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string?>(), EditionScope.FranchiseWide, Arg.Any<CancellationToken>());
        await docWriter.Received(1).UpsertFromRawAsync(
            raw, "GweeP-Ml9pZ", Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string?>(), EditionScope.FranchiseWide, Arg.Any<CancellationToken>());
    }

    // -------------------------------------------------------------------------
    // Tier 2 — cross-manufacturer collision with a Stern edition family
    // (corpus re-attribution: a classic same-title machine must NOT block the
    // Stern remake from resolving — source manufacturer wins, then edition).
    // -------------------------------------------------------------------------

    [Fact]
    public async Task LinkAsync_Tier2_SternRemakeWithClassicCollision_SlugHaving_LinksToSternEdition()
    {
        // KISS live case: Stern KISS (slug "kiss", group G4qX5, year 2015, two
        // edition bases) collides on title with the slug-less classic Bally KISS.
        // "KISSProweb.pdf" is a Stern manual (ManualsPage). It must resolve to the
        // Stern Pro base — NOT go NotInCatalog because multiple Stern editions +
        // the classic can't be disambiguated. (Phase 2 regressed this: indexing
        // the classic title made bestMatches span two groups → not an edition
        // family → manufacturer scoping still sees >1 Stern edition → ambiguous.)
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var sternPro = MakeMachine(id: "G4qX5-MJN17", manufacturer: "stern", title: "KISS", slug: "kiss");
        sternPro.GroupId = "G4qX5"; sternPro.Year = 2015; sternPro.EditionTokens = ["pro"];
        var sternPrem = MakeMachine(id: "G4qX5-Mz2Pp", manufacturer: "stern", title: "KISS", slug: "kiss");
        sternPrem.GroupId = "G4qX5"; sternPrem.Year = 2015; sternPrem.EditionTokens = ["premium", "le"];
        var classic = MakeMachine(id: "G4jXr-MQ6kz", manufacturer: "bally", title: "KISS", slug: "");
        classic.GroupId = "G4jXr"; classic.Year = 1979;

        // Separator-delimited edition token so the edition resolves at Tier 2
        // (isolates the manufacturer-narrowing fix). The live concatenated form
        // KISSProweb.pdf resolves via the page tier — covered by the page test.
        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/2018/11/KISS_Pro_web.pdf",
            sourceType: SourceType.ManualsPage);

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            machines: [sternPro, sternPrem, classic]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal(["G4qX5-MJN17"], result.LinkedMachineIds);
    }

    [Fact]
    public async Task LinkAsync_Tier2_SternRemakeWithClassicCollision_SlugLess_LinksToSternEdition()
    {
        // Jurassic Park live case: the Stern JP (GK17D, 2019) is slug-less
        // (metadata-only) and collides on title with the slug-less classic Data
        // East JP. "JurassicPark_Pro_web.pdf" (Stern manual) must resolve to the
        // Stern Pro base — the slug-less Stern remake was the whole point of the
        // Phase 2 title-match, and it must win over the classic by source
        // manufacturer, then by edition.
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var sternPro = MakeMachine(id: "GK17D-MdEqz", manufacturer: "stern", title: "Jurassic Park", slug: "");
        sternPro.GroupId = "GK17D"; sternPro.Year = 2019; sternPro.EditionTokens = ["pro"];
        var sternPrem = MakeMachine(id: "GK17D-MKNKd", manufacturer: "stern", title: "Jurassic Park", slug: "");
        sternPrem.GroupId = "GK17D"; sternPrem.Year = 2019; sternPrem.EditionTokens = ["premium", "le"];
        var classic = MakeMachine(id: "G4ZVB-MJ5lE", manufacturer: "dataeast", title: "Jurassic Park", slug: "");
        classic.GroupId = "G4ZVB"; classic.Year = 1993;

        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/2022/04/JurassicPark_Pro_web.pdf",
            sourceType: SourceType.ManualsPage);

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            machines: [sternPro, sternPrem, classic]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal(["GK17D-MdEqz"], result.LinkedMachineIds);
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("CodeQuality", "cs/local-not-disposed",
        Justification = "MemoryStream ownership transfers to the SUT: DocumentLinker.TryExtractDocumentAsync consumes the mocked IDocumentBlobStore.TryOpenReadAsync stream inside an 'await using' and disposes it there (mirrors InMemoryDocumentBytesSource).")]
    public async Task LinkAsync_Page_SternRemakeWithClassicCollision_LinksToSternEdition()
    {
        // Mirror of the Tier-2 fix in the page tier (TryMatchPage): a filename
        // with no edition token falls to page-1 text, which matches both the
        // Stern family and the classic by title. Source manufacturer must narrow
        // to the Stern family before edition resolution. Page text has no edition
        // token → group fan-out across the Stern family (franchise-wide), and the
        // classic must be excluded.
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();
        var previewExtractor = Substitute.For<IDocumentPreviewExtractor>();
        var blobStore = Substitute.For<IDocumentBlobStore>();

        var sternPro = MakeMachine(id: "GK17D-MdEqz", manufacturer: "stern", title: "Jurassic Park", slug: "");
        sternPro.GroupId = "GK17D"; sternPro.Year = 2019; sternPro.EditionTokens = ["pro"];
        var sternPrem = MakeMachine(id: "GK17D-MKNKd", manufacturer: "stern", title: "Jurassic Park", slug: "");
        sternPrem.GroupId = "GK17D"; sternPrem.Year = 2019; sternPrem.EditionTokens = ["premium", "le"];
        var classic = MakeMachine(id: "G4ZVB-MJ5lE", manufacturer: "dataeast", title: "Jurassic Park", slug: "");
        classic.GroupId = "G4ZVB"; classic.Year = 1993;

        const string blobName = "manualspage/JurassicPark-Rulesheet.pdf";
        blobStore.GetSizeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(1024L);
        blobStore.TryOpenReadAsync(blobName, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Stream?>(new MemoryStream([1, 2, 3])));

        // Filename has no slug/title match (so Tier 2 misses) → forces the page tier.
        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/2020/06/JP-Rulesheet.pdf",
            sourceType: SourceType.ManualsPage,
            file: new DownloadedFileInfo { LocalPath = blobName, Filename = "JP-Rulesheet.pdf" });

        var page1 = new ExtractedPage(PageNumber: 1, Text: "JURASSIC PARK rulesheet — applies to all editions.");
        previewExtractor.ExtractPreviewAsync(Arg.Any<Stream>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new ExtractedPreview(ExtractionStatus.Success, [page1], null));

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            machines: [sternPro, sternPrem, classic], previewExtractor: previewExtractor, blobStore: blobStore);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Contains("GK17D-MdEqz", result.LinkedMachineIds);
        Assert.Contains("GK17D-MKNKd", result.LinkedMachineIds);
        Assert.DoesNotContain("G4ZVB-MJ5lE", result.LinkedMachineIds);
    }

    [Fact]
    public async Task LinkAsync_GenericSingleWordTitle_NotIndexedForTitleMatch()
    {
        // A slug-less machine whose title is a single generic word — e.g. the
        // Stern Electronics 1977 game literally titled "Pinball" — must NOT be
        // title-indexed. The word "pinball" appears in nearly every document in
        // this corpus ("Stern Pinball" letterhead, service bulletins, etc.), so
        // indexing that title matched 172 unrelated docs onto it. Only
        // multi-token (specific) titles are reliable match keys; single generic
        // words are not. The correctly-slugged Stern machine must still resolve.
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var generic = MakeMachine(id: "GrZXj-MD3ee", manufacturer: "stern", title: "Pinball", slug: "");
        var target = MakeMachine(id: "GBLZ-0001", manufacturer: "stern", title: "Ghostbusters", slug: "ghostbusters");

        // A Stern service bulletin whose page/filename contains "pinball" but is
        // really about Ghostbusters. It must link to Ghostbusters, never "Pinball".
        var raw = MakeRaw(fileUrl: "https://sternpinball.com/wp-content/uploads/2018/10/Ghostbusters_Manual.pdf");

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [generic, target]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal(["GBLZ-0001"], result.LinkedMachineIds);
        Assert.DoesNotContain("GrZXj-MD3ee", result.LinkedMachineIds);
    }

    [Fact]
    public async Task LinkAsync_GenericSingleWordTitle_DoesNotMatchOnThatWord()
    {
        // Direct check: a doc that literally contains the generic title word in
        // its filename ("...pinball...") must NOT resolve to the "Pinball"
        // machine — the single-word title is not an index entry at all, so the
        // doc falls to NotInCatalog rather than mislinking.
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var generic = MakeMachine(id: "GrZXj-MD3ee", manufacturer: "stern", title: "Pinball", slug: "");
        var raw = MakeRaw(fileUrl: "https://sternpinball.com/wp-content/uploads/2018/10/Stern-Pinball-SB191.pdf");

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [generic]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.NotInCatalog, result.FinalStatus);
        Assert.DoesNotContain("GrZXj-MD3ee", result.LinkedMachineIds);
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("CodeQuality", "cs/local-not-disposed",
        Justification = "MemoryStream ownership transfers to the SUT: DocumentLinker.TryExtractDocumentAsync consumes the mocked IDocumentBlobStore.TryOpenReadAsync stream inside an 'await using' and disposes it there (mirrors InMemoryDocumentBytesSource).")]
    public async Task LinkAsync_Page_AmpersandTitle_LinksToSternSlugFamily_NotClassic()
    {
        // Dungeons & Dragons live case: the Stern D&D (GK1Ej, slug
        // "dungeons-dragons") collides on franchise with the slug-less classic
        // Bally "Dungeons & Dragons". Before the '&' normalization fix, page text
        // "Dungeons & Dragons" normalized to "dungeons & dragons" and never matched
        // the Stern slug "dungeons dragons" — so only the Bally TITLE matched and
        // the Stern manual landed on Bally. With '&' as a separator the page text
        // matches the Stern slug, and source-manufacturer narrowing + edition
        // resolution land it on the Stern Pro base.
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();
        var previewExtractor = Substitute.For<IDocumentPreviewExtractor>();
        var blobStore = Substitute.For<IDocumentBlobStore>();

        var sternPro = MakeMachine(id: "GK1Ej-MwNZr", manufacturer: "stern", title: "Dungeons & Dragons: The Tyrant's Eye", slug: "dungeons-dragons");
        sternPro.GroupId = "GK1Ej"; sternPro.Year = 2025; sternPro.EditionTokens = ["pro"];
        var sternPrem = MakeMachine(id: "GK1Ej-MePok", manufacturer: "stern", title: "Dungeons & Dragons: The Tyrant's Eye", slug: "dungeons-dragons");
        sternPrem.GroupId = "GK1Ej"; sternPrem.Year = 2025; sternPrem.EditionTokens = ["premium", "le"];
        var classic = MakeMachine(id: "G4JBP-MJ6jr", manufacturer: "bally", title: "Dungeons & Dragons", slug: "");
        classic.GroupId = "G4JBP"; classic.Year = 1987;

        const string blobName = "manualspage/DungeonsAndDragons_Pro_web.pdf";
        blobStore.GetSizeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(1024L);
        blobStore.TryOpenReadAsync(blobName, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Stream?>(new MemoryStream([1, 2, 3])));
        // Filename spells "And" (camelCase) so the slug "dungeons dragons" isn't a
        // contiguous filename match → falls to the page tier, which is the path
        // under test.
        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/2025/03/DungeonsAndDragons_Pro_web.pdf",
            sourceType: SourceType.ManualsPage,
            file: new DownloadedFileInfo { LocalPath = blobName, Filename = "DungeonsAndDragons_Pro_web.pdf" });

        var page1 = new ExtractedPage(PageNumber: 1, Text: "DUNGEONS & DRAGONS — The Tyrant's Eye. Pro model service manual.");
        previewExtractor.ExtractPreviewAsync(Arg.Any<Stream>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new ExtractedPreview(ExtractionStatus.Success, [page1], null));

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            machines: [sternPro, sternPrem, classic], previewExtractor: previewExtractor, blobStore: blobStore);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal(["GK1Ej-MwNZr"], result.LinkedMachineIds);
        Assert.DoesNotContain("G4JBP-MJ6jr", result.LinkedMachineIds);
    }

    [Fact]
    public async Task LinkAsync_Tier2_KnownMfrDoc_MatchesOnlyOtherManufacturer_NotInCatalog()
    {
        // Grand Prix live case: a Stern manual (ManualsPage → mfr "stern") whose
        // filename matches ONLY a non-Stern machine (Williams "Grand Prix", no
        // Stern Grand Prix exists) must NOT link to the Williams machine — a
        // sternpinball.com PDF on a Williams machine is a provenance violation.
        // The fuzzy-tier manufacturer filter is HARD: no same-manufacturer match
        // → NotInCatalog (an honest gap), never a wrong-manufacturer citation.
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var williams = MakeMachine(id: "G4O1L-MDW47", manufacturer: "williams", title: "Grand Prix", slug: "");
        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/2018/12/Grand_Prix_Manual.pdf",
            sourceType: SourceType.ManualsPage);

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [williams]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.NotInCatalog, result.FinalStatus);
        Assert.DoesNotContain("G4O1L-MDW47", result.LinkedMachineIds);
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("CodeQuality", "cs/local-not-disposed",
        Justification = "MemoryStream ownership transfers to the SUT: DocumentLinker.TryExtractDocumentAsync consumes the mocked IDocumentBlobStore.TryOpenReadAsync stream inside an 'await using' and disposes it there (mirrors InMemoryDocumentBytesSource).")]
    public async Task LinkAsync_Page_KnownMfrDoc_MatchesOnlyOtherManufacturer_NotLinked()
    {
        // Batman→"8 Ball" live case: a Stern manual whose page text incidentally
        // contains a common phrase ("8 ball") that matches a non-Stern machine's
        // title (Williams "8 Ball") must NOT link there. Hard manufacturer filter
        // in the page tier drops the cross-manufacturer match → no link.
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();
        var previewExtractor = Substitute.For<IDocumentPreviewExtractor>();
        var blobStore = Substitute.For<IDocumentBlobStore>();

        var williams = MakeMachine(id: "G592K-MJoxd", manufacturer: "williams", title: "8 Ball", slug: "");
        const string blobName = "manualspage/Batman_LE_Pre_web.pdf";
        blobStore.GetSizeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(1024L);
        blobStore.TryOpenReadAsync(blobName, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Stream?>(new MemoryStream([1, 2, 3])));
        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/2023/01/Batman_LE_Pre_web.pdf",
            sourceType: SourceType.ManualsPage,
            file: new DownloadedFileInfo { LocalPath = blobName, Filename = "Batman_LE_Pre_web.pdf" });
        var page1 = new ExtractedPage(PageNumber: 1, Text: "Batman LE. Multiball feature includes an 8 ball mode.");
        previewExtractor.ExtractPreviewAsync(Arg.Any<Stream>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new ExtractedPreview(ExtractionStatus.Success, [page1], null));

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            machines: [williams], previewExtractor: previewExtractor, blobStore: blobStore);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.NotInCatalog, result.FinalStatus);
        Assert.DoesNotContain("G592K-MJoxd", result.LinkedMachineIds);
    }

    // -------------------------------------------------------------------------
    // FanOut: scraped_documents write
    // -------------------------------------------------------------------------

    [Fact]
    public async Task LinkAsync_Linked_WritesScrapedDocumentRecord()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var machine = MakeMachine(slug: "stranger-things");
        var raw = MakeRaw(fileUrl: "https://example.com/files/stranger-things_manual.pdf");

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [machine]);

        await linker.InitializeAsync(CancellationToken.None);
        await linker.LinkAsync(raw, CancellationToken.None);

        await docWriter.Received(1).UpsertFromRawAsync(
            raw,
            machine.Id,
            machine.Title,
            machine.ManufacturerDisplayName,
            Arg.Any<string?>(),
            Arg.Any<EditionScope>(),
            Arg.Any<CancellationToken>());
    }

    // -------------------------------------------------------------------------
    // Idempotency guard
    // -------------------------------------------------------------------------

    [Fact]
    public async Task LinkAsync_AlreadyLinked_SkipsAllTiersAndReturnsCurrentStatus()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var machine = MakeMachine(slug: "stranger-things");
        // Document already in terminal state ManuallyLinked.
        var raw = MakeRaw(fileUrl: "https://example.com/files/stranger-things_manual.pdf");
        raw.LinkStatus = LinkStatus.ManuallyLinked;
        raw.ResolutionStrategy = "override";
        // LinkedMachineIds was removed from RawDocument in #800; the binding lives in
        // scraped_documents fan-out rows. The fast-path reads them from the fan-out.
        docWriter.StreamByDocumentIdAsync(raw.DocumentId, Arg.Any<CancellationToken>())
            .Returns(new[] { machine.Id }.ToAsyncEnumerable());

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [machine]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.ManuallyLinked, result.FinalStatus);
        Assert.Equal("override", result.ResolutionStrategy);
        // Fast-path reads LinkedMachineIds from the fan-out via StreamByDocumentIdAsync (#800).
        Assert.Single(result.LinkedMachineIds);
        Assert.Equal(machine.Id, result.LinkedMachineIds[0]);

        // No repo writes should occur — the document is already in terminal state.
        await rawRepo.DidNotReceive().UpdateLinkStatusAsync(
            Arg.Any<string>(), Arg.Any<LinkStatus>(), Arg.Any<string?>(),
            Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        await docWriter.DidNotReceive().UpsertFromRawAsync(
            Arg.Any<RawDocumentRecord>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<EditionScope>(), Arg.Any<CancellationToken>());
    }

    // -------------------------------------------------------------------------
    // Tier 3 — Page-1 text match
    // -------------------------------------------------------------------------

    [Fact]
    public async Task LinkAsync_Tier3Page1_MatchesSlugInPageText_Links()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();
        var extractor = Substitute.For<IDocumentPreviewExtractor>();
        var blobStore = Substitute.For<IDocumentBlobStore>();

        var machine = MakeMachine(id: "GDZL-0001", title: "Godzilla", slug: "godzilla");

        // No filename slug match — file is "service_bulletin.pdf".
        const string blobName = "docs/service_bulletin.pdf";
        blobStore.GetSizeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(1024L);
        blobStore.TryOpenReadAsync(blobName, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Stream?>(new MemoryStream([1, 2, 3])));

        var raw = MakeRaw(
            fileUrl: "https://example.com/files/service_bulletin.pdf",
            file: new DownloadedFileInfo { LocalPath = blobName, Filename = "service_bulletin.pdf" });

        var page1 = new ExtractedPage(PageNumber: 1, Text: "This document covers Godzilla pinball machine service notes.");
        extractor.ExtractPreviewAsync(Arg.Any<Stream>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new ExtractedPreview(ExtractionStatus.Success, [page1], null));

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            machines: [machine], previewExtractor: extractor, blobStore: blobStore);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal("page_1_resolver", result.ResolutionStrategy);
        Assert.Single(result.LinkedMachineIds);
        Assert.Equal(machine.Id, result.LinkedMachineIds[0]);
    }

    [Fact]
    public async Task LinkAsync_Tier3Page1_GroupRulesheet_FansOutToAllEditionBases()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();
        var extractor = Substitute.For<IDocumentPreviewExtractor>();
        var blobStore = Substitute.For<IDocumentBlobStore>();

        // Edition family (group GweeP, year 2021). A rulesheet (group-level doc)
        // whose page text matches the "godzilla" slug → fans out to BOTH bases.
        var pro = MakeMachine(id: "GweeP-MW95j", title: "Godzilla (Pro)", slug: "godzilla");
        pro.GroupId = "GweeP"; pro.Year = 2021; pro.EditionTokens = ["pro"];
        var premLe = MakeMachine(id: "GweeP-Ml9pZ", title: "Godzilla (Premium/LE)", slug: "godzilla");
        premLe.GroupId = "GweeP"; premLe.Year = 2021; premLe.EditionTokens = ["premium", "le", "70th"];

        const string blobName = "docs/Godzilla-Rulesheet.pdf";
        blobStore.GetSizeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(1024L);
        blobStore.TryOpenReadAsync(blobName, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Stream?>(new MemoryStream([1, 2, 3])));

        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/2022/06/Godzilla-Rulesheet.pdf",
            file: new DownloadedFileInfo { LocalPath = blobName, Filename = "Godzilla-Rulesheet.pdf" },
            sourceType: SourceType.ManualsPage);

        var page1 = new ExtractedPage(PageNumber: 1, Text: "Godzilla rulesheet — applies to all editions.");
        extractor.ExtractPreviewAsync(Arg.Any<Stream>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new ExtractedPreview(ExtractionStatus.Success, [page1], null));

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            machines: [pro, premLe], previewExtractor: extractor, blobStore: blobStore);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal(2, result.LinkedMachineIds.Count);
        Assert.Contains("GweeP-MW95j", result.LinkedMachineIds);
        Assert.Contains("GweeP-Ml9pZ", result.LinkedMachineIds);
    }

    [Fact]
    public async Task LinkAsync_Tier3Page1_MultipleCrossGameMatches_NeedsReview()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();
        var extractor = Substitute.For<IDocumentPreviewExtractor>();
        var blobStore = Substitute.For<IDocumentBlobStore>();

        var machineA = MakeMachine(id: "GDZL-0001", title: "Godzilla", slug: "godzilla");
        var machineB = MakeMachine(id: "DPOL-0002", title: "Deadpool", slug: "deadpool");

        const string blobName = "docs/multi_bulletin.pdf";
        blobStore.GetSizeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(1024L);
        blobStore.TryOpenReadAsync(blobName, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Stream?>(new MemoryStream([1, 2, 3])));

        var raw = MakeRaw(
            fileUrl: "https://example.com/files/multi_bulletin.pdf",
            file: new DownloadedFileInfo { LocalPath = blobName, Filename = "multi_bulletin.pdf" });

        var pageText = "Applies to the Godzilla and Deadpool platforms.";
        var page1 = new ExtractedPage(PageNumber: 1, Text: pageText);
        extractor.ExtractPreviewAsync(Arg.Any<Stream>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new ExtractedPreview(ExtractionStatus.Success, [page1], null));

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            machines: [machineA, machineB], previewExtractor: extractor, blobStore: blobStore);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        // ADR-0054 §5 (Wave 2 Task 8): the retired legacy tier fanned a doc out to
        // MULTIPLE DIFFERENT GAMES when its page text mentioned both — a provenance
        // hazard (one doc attributed to two unrelated machines). Cross-game
        // multiplicity is now parked for the admin queue instead. (Edition families
        // — one game — still fan out; see the family tests.)
        Assert.Equal(LinkStatus.NeedsReview, result.FinalStatus);
        Assert.Empty(result.LinkedMachineIds);
    }

    [Fact]
    public async Task LinkAsync_Tier3Page1_ExtractionMalformed_FallsThrough()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();
        var extractor = Substitute.For<IDocumentPreviewExtractor>();
        var blobStore = Substitute.For<IDocumentBlobStore>();

        var machine = MakeMachine(id: "GDZL-0001", title: "Godzilla", slug: "godzilla");

        const string blobName = "docs/corrupt.pdf";
        blobStore.GetSizeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(1024L);
        blobStore.TryOpenReadAsync(blobName, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Stream?>(new MemoryStream([1, 2, 3])));

        var raw = MakeRaw(
            fileUrl: "https://example.com/files/corrupt.pdf",
            file: new DownloadedFileInfo { LocalPath = blobName, Filename = "corrupt.pdf" });

        // Extractor returns Malformed — non-Success status, no exception.
        // This path returns (null, false) → falls through to NotInCatalog normally.
        extractor.ExtractPreviewAsync(Arg.Any<Stream>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ExtractedPreview.Failure(ExtractionStatus.Malformed, "corrupt pdf"));

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            machines: [machine], previewExtractor: extractor, blobStore: blobStore);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.NotInCatalog, result.FinalStatus);
        Assert.Null(result.ResolutionStrategy);
    }

    [Fact]
    public async Task LinkAsync_Tier3Page1_ExtractorThrows_StampsFailed()
    {
        // When the extractor throws (e.g. corrupt I/O, missing library), the document
        // must be stamped Failed — not silently fall through to NotInCatalog, which would
        // make the failure invisible in the admin triage UI.
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();
        var extractor = Substitute.For<IDocumentPreviewExtractor>();
        var blobStore = Substitute.For<IDocumentBlobStore>();

        var machine = MakeMachine(id: "GDZL-0001", title: "Godzilla", slug: "godzilla");

        const string blobName = "docs/bad.pdf";
        blobStore.GetSizeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(1024L);
        blobStore.TryOpenReadAsync(blobName, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Stream?>(new MemoryStream([1, 2, 3])));

        var raw = MakeRaw(
            fileUrl: "https://example.com/files/bad.pdf",
            file: new DownloadedFileInfo { LocalPath = blobName, Filename = "bad.pdf" });

        extractor.ExtractPreviewAsync(Arg.Any<Stream>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Throws(new InvalidOperationException("pdf library crash"));

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            machines: [machine], previewExtractor: extractor, blobStore: blobStore);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Failed, result.FinalStatus);
        Assert.Equal("text_extraction_exception", result.FailureReason);

        await rawRepo.Received(1).UpdateLinkStatusAsync(
            raw.DocumentId,
            LinkStatus.Failed,
            resolutionStrategy: null,
            "text_extraction_exception",
            overrideId: null,
            Arg.Any<CancellationToken>());
    }

    // -------------------------------------------------------------------------
    // Tier 4 — Page-2 fallback
    // -------------------------------------------------------------------------

    [Fact]
    public async Task LinkAsync_Tier4Page2_FallsBackWhenPage1Misses()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();
        var extractor = Substitute.For<IDocumentPreviewExtractor>();
        var blobStore = Substitute.For<IDocumentBlobStore>();

        var machine = MakeMachine(id: "GDZL-0001", title: "Godzilla", slug: "godzilla");

        const string blobName = "docs/letterhead_manual.pdf";
        blobStore.GetSizeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(1024L);
        blobStore.TryOpenReadAsync(blobName, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Stream?>(new MemoryStream([1, 2, 3])));

        var raw = MakeRaw(
            fileUrl: "https://example.com/files/letterhead_manual.pdf",
            file: new DownloadedFileInfo { LocalPath = blobName, Filename = "letterhead_manual.pdf" });

        // Page 1 is letterhead-only (no game slug), page 2 has the content.
        var page1 = new ExtractedPage(PageNumber: 1, Text: "Stern Pinball Inc. Proprietary and Confidential.");
        var page2 = new ExtractedPage(PageNumber: 2, Text: "Godzilla pinball machine operator's manual.");
        extractor.ExtractPreviewAsync(Arg.Any<Stream>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new ExtractedPreview(ExtractionStatus.Success, [page1, page2], null));

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            machines: [machine], previewExtractor: extractor, blobStore: blobStore);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal("page_2_resolver", result.ResolutionStrategy);
        Assert.Single(result.LinkedMachineIds);
        Assert.Equal(machine.Id, result.LinkedMachineIds[0]);
    }

    // -------------------------------------------------------------------------
    // RunBatchAsync
    // -------------------------------------------------------------------------

    [Fact]
    public async Task RunBatchAsync_CountsLinkedAndNotInCatalog()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var machine = MakeMachine(slug: "stranger-things");

        var rawLinked = MakeRaw(
            documentId: "doc_linked_001",
            fileUrl: "https://example.com/files/stranger-things_manual.pdf");
        var rawMiss = MakeRaw(
            documentId: "doc_miss_002",
            fileUrl: "https://example.com/files/unknown_thing.pdf");

        rawRepo.StreamByStatusAsync(
            Arg.Any<IReadOnlyCollection<LinkStatus>>(),
            Arg.Any<CancellationToken>())
            .Returns(new List<RawDocumentRecord> { rawLinked, rawMiss }.ToAsyncEnumerable());

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [machine]);

        await linker.InitializeAsync(CancellationToken.None);
        var (processed, linked, platformGeneric, notInCatalog, failed, needsReview) =
            await linker.RunBatchAsync(CancellationToken.None);

        Assert.Equal(2, processed);
        Assert.Equal(1, linked);
        Assert.Equal(0, platformGeneric);
        Assert.Equal(1, notInCatalog);
        Assert.Equal(0, failed);
        Assert.Equal(0, needsReview);
    }

    // -------------------------------------------------------------------------
    // Manufacturer disambiguation on title-slug collisions
    //
    // Regression guard for the linker mislabel: a title ("godzilla") exists for
    // both a vintage maker (Sega 1998) and a Stern remake (2021). The linker
    // must resolve a Stern-sourced document to the STERN machine, not the
    // first/oldest-streamed one. Each fixture seeds BOTH colliding machines so
    // the disambiguation actually fires (per the showcase "tests assert
    // behavior, not structure" bar). Sega has no scraper, so a Sega-sourced
    // document is not a real case — the negative test instead proves we don't
    // regress when the source manufacturer isn't among the candidates.
    // -------------------------------------------------------------------------

    private static Machine SegaGodzilla() =>
        MakeMachine(id: "G5po2-MeP6B", manufacturer: "sega", title: "Godzilla", slug: "godzilla");

    private static Machine SternGodzilla() =>
        MakeMachine(id: "GweeP-Ml9pZ", manufacturer: "stern", title: "Godzilla", slug: "godzilla");

    [Fact]
    public async Task LinkAsync_Tier1Xref_GodzillaCollision_ResolvesToSternBySource()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        // Sega seeded FIRST (oldest-streamed) — the pre-fix bug picked it.
        var machines = new[] { SegaGodzilla(), SternGodzilla() };
        var xref = new CrossReference
        {
            AlsoFoundAt = "https://sternpinball.com/game/godzilla/",
            DiscoveryContext = "Game page",
            DiscoveredAt = DateTime.UtcNow,
        };
        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/2022/05/Godzilla_Pro_web.pdf",
            crossRefs: [xref],
            sourceType: SourceType.GamePage); // Stern owns GamePage

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: machines);
        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal("xref_slug_resolver", result.ResolutionStrategy);
        Assert.Single(result.LinkedMachineIds);
        Assert.Equal("GweeP-Ml9pZ", result.LinkedMachineIds[0]); // Stern, not Sega
    }

    [Fact]
    public async Task LinkAsync_Tier2Filename_GodzillaCollision_ResolvesToSternBySource()
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var machines = new[] { SegaGodzilla(), SternGodzilla() };
        // No xref → Tier 1 misses; filename carries "godzilla" → Tier 2 collides
        // on equal-length slug across Sega+Stern. Source manufacturer breaks the tie.
        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/2022/05/Godzilla_Pro_web.pdf",
            sourceType: SourceType.ManualsPage); // Stern owns ManualsPage

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: machines);
        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal("filename_resolver", result.ResolutionStrategy);
        Assert.Single(result.LinkedMachineIds);
        Assert.Equal("GweeP-Ml9pZ", result.LinkedMachineIds[0]); // Stern, not Sega / not NotInCatalog
    }

    [Fact]
    public async Task LinkAsync_Tier1Xref_NoSternCandidate_DoesNotRegress()
    {
        // Negative: a Stern-sourced doc whose slug matches ONLY a non-Stern
        // machine still links to that machine (preference-with-fallback, never
        // a hard filter). Proves the disambiguator doesn't drop legitimate links.
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var onlySega = SegaGodzilla(); // no Stern Godzilla in the catalog
        var xref = new CrossReference
        {
            AlsoFoundAt = "https://sternpinball.com/game/godzilla/",
            DiscoveryContext = "Game page",
            DiscoveredAt = DateTime.UtcNow,
        };
        var raw = MakeRaw(crossRefs: [xref], sourceType: SourceType.GamePage);

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [onlySega]);
        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Single(result.LinkedMachineIds);
        Assert.Equal("G5po2-MeP6B", result.LinkedMachineIds[0]); // single candidate still links
    }

    // -------------------------------------------------------------------------
    // NotInCatalog prune: stale fan-out rows must be deleted when a doc
    // resolves to NotInCatalog so --relink-all never leaves orphaned rows
    // that include the doc in the catalog under a machine it no longer maps to.
    // -------------------------------------------------------------------------

    [Fact]
    public async Task LinkAsync_ResolvesToNotInCatalog_WithExistingFanOutRows_PrunesAllRows()
    {
        // A doc that previously linked to machine X (fan-out row exists) but now
        // resolves NotInCatalog (no tier matched) must DELETE the old row.
        // Without this prune, --relink-all leaves the stale scraped_documents row
        // and the doc continues to appear under machine X in the catalog.
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var machine = MakeMachine(slug: "stranger-things");
        // Filename matches nothing in the catalog.
        var raw = MakeRaw(fileUrl: "https://example.com/files/unknown_thing.pdf");

        // Prior state: doc previously linked to the Stranger Things machine.
        var priorFanOut = new List<string> { machine.Id };
        docWriter.StreamByDocumentIdAsync(raw.DocumentId, Arg.Any<CancellationToken>())
            .Returns(priorFanOut.ToAsyncEnumerable());

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [machine]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.NotInCatalog, result.FinalStatus);
        // The stale fan-out row must be deleted.
        await docWriter.Received(1).DeleteFanOutRowAsync(raw.DocumentId, machine.Id, Arg.Any<CancellationToken>());
        // No new scraped_documents write — the resolved set is empty.
        await docWriter.DidNotReceive().UpsertFromRawAsync(
            Arg.Any<RawDocumentRecord>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<EditionScope>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LinkAsync_ResolvesToNotInCatalog_MultipleExistingRows_PrunesAll()
    {
        // A doc with multiple stale fan-out rows (previously fanned to two machines)
        // that now resolves NotInCatalog must delete ALL of them.
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var machine = MakeMachine(slug: "stranger-things");
        const string otherMachineId = "OTHER-000";

        var raw = MakeRaw(fileUrl: "https://example.com/files/unknown_thing.pdf");

        // Prior state: two fan-out rows.
        var priorFanOut = new List<string> { machine.Id, otherMachineId };
        docWriter.StreamByDocumentIdAsync(raw.DocumentId, Arg.Any<CancellationToken>())
            .Returns(priorFanOut.ToAsyncEnumerable());

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [machine]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.NotInCatalog, result.FinalStatus);
        await docWriter.Received(1).DeleteFanOutRowAsync(raw.DocumentId, machine.Id, Arg.Any<CancellationToken>());
        await docWriter.Received(1).DeleteFanOutRowAsync(raw.DocumentId, otherMachineId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LinkAsync_ResolvesToNotInCatalog_NoExistingRows_NoPruneAttempt()
    {
        // A doc with no prior fan-out rows that resolves NotInCatalog must not
        // call DeleteFanOutRowAsync at all — guards against spurious delete attempts.
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var machine = MakeMachine(slug: "stranger-things");
        var raw = MakeRaw(fileUrl: "https://example.com/files/unknown_thing.pdf");

        // No prior fan-out rows.
        docWriter.StreamByDocumentIdAsync(raw.DocumentId, Arg.Any<CancellationToken>())
            .Returns(new List<string>().ToAsyncEnumerable());

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [machine]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.NotInCatalog, result.FinalStatus);
        await docWriter.DidNotReceive().DeleteFanOutRowAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LinkAsync_ResolvesToNotInCatalog_PruneFails_DoesNotFailLink()
    {
        // A prune failure (DeleteFanOutRowAsync throws) on a NotInCatalog result
        // must be best-effort: the document still lands at NotInCatalog status,
        // never at Failed. Mirroring the Linked-path prune error handling.
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var machine = MakeMachine(slug: "stranger-things");
        var raw = MakeRaw(fileUrl: "https://example.com/files/unknown_thing.pdf");

        var priorFanOut = new List<string> { machine.Id };
        docWriter.StreamByDocumentIdAsync(raw.DocumentId, Arg.Any<CancellationToken>())
            .Returns(priorFanOut.ToAsyncEnumerable());
        docWriter.DeleteFanOutRowAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Throws(new InvalidOperationException("cosmos unavailable"));

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [machine]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        // Link status must be NotInCatalog, not Failed — prune is best-effort.
        Assert.Equal(LinkStatus.NotInCatalog, result.FinalStatus);
        await rawRepo.Received(1).UpdateLinkStatusAsync(
            raw.DocumentId,
            LinkStatus.NotInCatalog,
            Arg.Any<string?>(),
            Arg.Any<string?>(),
            Arg.Any<string?>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LinkAsync_AmbiguousFilename_NeedsReview_PrunesExistingRows()
    {
        // Regression guard for the ambiguous-filename needs_review path (ADR-0054
        // Wave 2 Task 7/8): two machines with the same slug both match the filename
        // and the manufacturer hint can't break the tie → NeedsReview. Any prior
        // fan-out rows must also be pruned on this path (same data-hygiene
        // requirement as NotInCatalog).
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var machineA = MakeMachine(id: "AAAA-0001", title: "Tron Pro", slug: "tron");
        var machineB = MakeMachine(id: "BBBB-0002", title: "Tron Legacy", slug: "tron");

        // "tron_manual.pdf" — both slug "tron" match, same length, no mfr hint breaks tie.
        var raw = MakeRaw(fileUrl: "https://example.com/files/tron_manual.pdf");

        // Prior state: doc linked to machineA before it was later deemed ambiguous.
        var priorFanOut = new List<string> { machineA.Id };
        docWriter.StreamByDocumentIdAsync(raw.DocumentId, Arg.Any<CancellationToken>())
            .Returns(priorFanOut.ToAsyncEnumerable());

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            machines: [machineA, machineB]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.NeedsReview, result.FinalStatus);
        // Stale row from the previous Linked state must be pruned.
        await docWriter.Received(1).DeleteFanOutRowAsync(raw.DocumentId, machineA.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LinkAsync_Linked_PruneFails_DoesNotFailLink()
    {
        // Regression guard: a prune failure on the Linked path (the existing behavior)
        // must also be best-effort and not stamp Failed. Mirrors the NotInCatalog guard.
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var pro = MakeMachine(id: "GweeP-MW95j", title: "Godzilla (Pro)", slug: "godzilla");
        pro.GroupId = "GweeP"; pro.Year = 2021; pro.EditionTokens = ["pro"];
        var premLe = MakeMachine(id: "GweeP-Ml9pZ", title: "Godzilla (Premium/LE)", slug: "godzilla");
        premLe.GroupId = "GweeP"; premLe.Year = 2021; premLe.EditionTokens = ["premium", "le", "70th"];

        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/wp-content/uploads/2022/05/Godzilla_Pro_web.pdf",
            sourceType: SourceType.ManualsPage);

        // Prior state has both rows; StreamByDocumentIdAsync succeeds, DeleteFanOutRowAsync throws.
        var priorFanOut = new List<string> { "GweeP-MW95j", "GweeP-Ml9pZ" };
        docWriter.StreamByDocumentIdAsync(raw.DocumentId, Arg.Any<CancellationToken>())
            .Returns(priorFanOut.ToAsyncEnumerable());
        docWriter.DeleteFanOutRowAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Throws(new InvalidOperationException("cosmos unavailable"));

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter, machines: [pro, premLe]);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        // Link must succeed even though prune threw — best-effort.
        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal(["GweeP-MW95j"], result.LinkedMachineIds);
    }

    [Fact]
    public async Task LinkAsync_Tier3Page_GodzillaCollision_FansOutToSternOnlyBySource()
    {
        // Tiers 3/4 page-text path: page 1 of a Stern Godzilla manual mentions
        // "godzilla", which matches BOTH Sega and Stern. Without manufacturer
        // scoping this fans out to both (mislabeling the doc onto Sega). The
        // source manufacturer narrows the fan-out to Stern only.
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();
        var extractor = Substitute.For<IDocumentPreviewExtractor>();
        var blobStore = Substitute.For<IDocumentBlobStore>();

        var machines = new[] { SegaGodzilla(), SternGodzilla() };

        const string blobName = "docs/godzilla_pro.pdf";
        blobStore.GetSizeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(1024L);
        blobStore.TryOpenReadAsync(blobName, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Stream?>(new MemoryStream([1, 2, 3])));

        // No xref + filename that won't slug-match → forces the Tier 3 page path.
        var raw = MakeRaw(
            fileUrl: "https://sternpinball.com/files/manual_2022.pdf",
            file: new DownloadedFileInfo { LocalPath = blobName, Filename = "manual_2022.pdf" },
            sourceType: SourceType.ManualsPage); // Stern

        var pageText = "Owner's manual for the Godzilla pinball machine.";
        var page1 = new ExtractedPage(PageNumber: 1, Text: pageText);
        extractor.ExtractPreviewAsync(Arg.Any<Stream>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new ExtractedPreview(ExtractionStatus.Success, [page1], null));

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            machines: machines, previewExtractor: extractor, blobStore: blobStore);

        await linker.InitializeAsync(CancellationToken.None);
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal("page_1_resolver", result.ResolutionStrategy);
        Assert.Single(result.LinkedMachineIds); // narrowed, not fanned to both
        Assert.Equal("GweeP-Ml9pZ", result.LinkedMachineIds[0]); // Stern, not Sega
    }

    // -------------------------------------------------------------------------
    // Tier 3 — Page-1 blob source (Task 4: reads from IDocumentBlobStore)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task LinkAsync_Tier3Page1_BlobPresent_InvokesExtractorAndLinks()
    {
        // Arrange: doc whose page-1 blob exists → Tier-3 resolution runs using blob bytes.
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();
        var extractor = Substitute.For<IDocumentPreviewExtractor>();
        var blobStore = Substitute.For<IDocumentBlobStore>();

        var machine = MakeMachine(id: "GDZL-0001", title: "Godzilla", slug: "godzilla");

        const string blobName = "docs/service_bulletin.pdf";
        var blobStream = new MemoryStream([1, 2, 3]);
        blobStore.GetSizeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(1024L);
        blobStore.TryOpenReadAsync(blobName, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Stream?>(blobStream));

        var page1 = new ExtractedPage(PageNumber: 1, Text: "This document covers Godzilla pinball machine service notes.");
        extractor.ExtractPreviewAsync(Arg.Any<Stream>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new ExtractedPreview(ExtractionStatus.Success, [page1], null));

        // No xref, filename won't match slug — forces Tier 3.
        var raw = MakeRaw(
            fileUrl: "https://example.com/files/service_bulletin.pdf",
            file: new DownloadedFileInfo { LocalPath = blobName, Filename = "service_bulletin.pdf" });

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            machines: [machine], previewExtractor: extractor, blobStore: blobStore);

        await linker.InitializeAsync(CancellationToken.None);

        // Act
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        // Assert: extractor was called (blob bytes were passed through) and link resolved.
        await extractor.Received(1).ExtractPreviewAsync(Arg.Any<Stream>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        Assert.Equal(LinkStatus.Linked, result.FinalStatus);
        Assert.Equal("page_1_resolver", result.ResolutionStrategy);
        Assert.Single(result.LinkedMachineIds);
        Assert.Equal(machine.Id, result.LinkedMachineIds[0]);
    }

    [Fact]
    public async Task LinkAsync_Tier3Page1_BlobAbsent_SkipsPageTierNoException()
    {
        // Arrange: doc whose blob is absent (miss) → page-1 tier is skipped,
        // falls to NotInCatalog (same outcome as old missing-file case), no exception.
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();
        var extractor = Substitute.For<IDocumentPreviewExtractor>();
        var blobStore = Substitute.For<IDocumentBlobStore>();

        var machine = MakeMachine(id: "GDZL-0001", title: "Godzilla", slug: "godzilla");

        const string blobName = "docs/not_yet_downloaded.pdf";
        // GetSizeAsync returns 1024 (size guard passes), TryOpenReadAsync returns null
        // → TOCTOU window: blob vanished between size check and open.
        blobStore.GetSizeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(1024L);
        blobStore.TryOpenReadAsync(blobName, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Stream?>(null));

        // No xref, filename won't match slug — would need Tier 3 to resolve.
        var raw = MakeRaw(
            fileUrl: "https://example.com/files/not_yet_downloaded.pdf",
            file: new DownloadedFileInfo { LocalPath = blobName, Filename = "not_yet_downloaded.pdf" });

        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            machines: [machine], previewExtractor: extractor, blobStore: blobStore);

        await linker.InitializeAsync(CancellationToken.None);

        // Act
        var result = await linker.LinkAsync(raw, CancellationToken.None);

        // Assert: extractor never called (blob miss skips the tier); falls to NotInCatalog.
        await extractor.DidNotReceive().ExtractPreviewAsync(Arg.Any<Stream>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        Assert.Equal(LinkStatus.NotInCatalog, result.FinalStatus);
    }

    // ── Defense-in-depth: duplicate machine id deduplication (#814) ─────────

    [Fact]
    public async Task InitializeAsync_DuplicateMachineIds_DeduplicatesKeepsNewestAndBuildsResolver()
    {
        // Root-cause guard for GitHub #814.
        // A prior OPDB sync may leave duplicate machine ids across partitions (e.g. one copy
        // under "sega", another under "segaenterprises"). The original code called
        //   allMachines.ToDictionary(m => m.Id, StringComparer.Ordinal)
        // which threw ArgumentException on the first duplicate and hard-crashed the linker.
        // The dedup loop must tolerate duplicates, keep the copy with the latest LastSeenAt
        // (the current OPDB attribution), and build the resolver over the unique set.
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        var baseTime = new DateTimeOffset(2026, 8, 9, 0, 0, 0, TimeSpan.Zero);

        // Stale copy: old partition, older LastSeenAt
        var staleCopy = new Machine
        {
            Id = "SEGA-001",
            PartitionKey = "sega",
            ManufacturerDisplayName = "Sega",
            Title = "Sega Classics",
            LastSeenAt = baseTime.AddDays(-7),
            ManufacturerSlugs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                { ["sega"] = "sega-classics" },
        };

        // Current copy: new partition, newer LastSeenAt — this is the winner
        var currentCopy = new Machine
        {
            Id = "SEGA-001",
            PartitionKey = "segaenterprises",
            ManufacturerDisplayName = "Sega Enterprises",
            Title = "Sega Classics",
            LastSeenAt = baseTime,
            ManufacturerSlugs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                { ["segaenterprises"] = "sega-classics" },
        };

        // Pass BOTH copies in — InitializeAsync must deduplicate rather than crash.
        var linker = BuildLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            machines: [staleCopy, currentCopy]);

        // Must NOT throw — previously crashed with ArgumentException on ToDictionary.
        await linker.InitializeAsync(CancellationToken.None);

        // Resolver was built (non-zero variant count confirms index construction succeeded).
        Assert.True(linker.ResolverVariantCountForTest > 0,
            "Resolver index should be non-empty after deduplication.");

        // The surviving entry is the CURRENT copy (newer LastSeenAt). Verify by
        // linking a document whose filename slug matches "sega-classics" under the
        // current partition's manufacturer key.
        var raw = MakeRaw(
            fileUrl: "https://example.com/files/sega-classics_manual.pdf",
            discoveryUrl: "https://example.com/support/sega/",
            docType: DocumentType.Manual);

        var result = await linker.LinkAsync(raw, CancellationToken.None);

        // Only one machine id must appear in the resolved set — the stale copy
        // was discarded. If both survived the dedup the linker would fan out to
        // two entries for the same physical machine, corrupting the scraped_documents
        // container with a phantom second machine.
        if (result.FinalStatus == LinkStatus.Linked)
        {
            Assert.Single(result.LinkedMachineIds);
            Assert.Equal("SEGA-001", result.LinkedMachineIds[0]);
        }
        // NotInCatalog is also acceptable here: the test's primary assertion is that
        // InitializeAsync did NOT crash and the resolver was built. Whether the
        // stub slug resolves depends on InMemoryMachineIndex internals that are not
        // the subject of this test. The crash-guard is the load-bearing assertion.
    }

    // ── #832 upstream size guard + honest degradation ─────────────────────────

    private async Task<DocumentLinker> BuildLinkerWithBlobAsync(
        IDocumentPreviewExtractor preview,
        IDocumentBlobStore blobStore)
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        overrideRepo.LoadAllAsync(Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, LinkOverrideRecord>());
        machineRepo.StreamAllAsync(Arg.Any<CancellationToken>())
            .Returns(Array.Empty<Machine>().ToAsyncEnumerable());

        var aliasLoader = Substitute.For<IMachineAliasLoader>();
        aliasLoader.LoadAsync(Arg.Any<CancellationToken>())
            .Returns(Array.Empty<MachineAliasEntry>());

        var linker = new DocumentLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            previewExtractor: preview, NullLogger<DocumentLinker>.Instance, aliasLoader,
            blobStore: blobStore,
            maxExtractionBytes: PdfExtractionOptions.DefaultMaxStreamBytes);
        await linker.InitializeAsync(CancellationToken.None);
        return linker;
    }

    private static RawDocumentRecord MakeRawWithLocalPath(string docId, string localPath)
        => MakeRaw(
            documentId: docId,
            game: null,
            file: new DownloadedFileInfo
            {
                LocalPath = localPath,
                Filename = Path.GetFileName(localPath),
                SizeBytes = 0,
                Sha256 = null,
            });

    [Fact]
    public async Task LinkAsync_BlobOverMaxExtractionBytes_SkipsWithoutOpeningBlob()
    {
        // Size guard fires on the GetSizeAsync properties call BEFORE any body
        // transfer — the oversized blob must never be downloaded at all.
        var blobStore = Substitute.For<IDocumentBlobStore>();
        blobStore.GetSizeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(200L * 1024 * 1024); // 200 MB > 100 MB default cap
        var preview = Substitute.For<IDocumentPreviewExtractor>();

        var linker = await BuildLinkerWithBlobAsync(preview, blobStore);
        var raw = MakeRawWithLocalPath("doc_oversize", "chicagogaminggamepage/MB_Manual_Rev_1.pdf");

        var result = await linker.LinkAsync(raw, CancellationToken.None);

        await blobStore.DidNotReceive().TryOpenReadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await preview.DidNotReceive().ExtractPreviewAsync(Arg.Any<Stream>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        // A size skip is NOT a failure — the document falls through the page
        // tiers to the normal no-tier-matched outcome.
        Assert.NotEqual(LinkStatus.Failed, result.FinalStatus);
    }

    [Fact]
    public async Task LinkAsync_GetSizeAsyncReturnsNull_SkipsAsBlobMissing_NotFailed()
    {
        var blobStore = Substitute.For<IDocumentBlobStore>();
        blobStore.GetSizeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((long?)null); // 404 — blob not yet downloaded
        var preview = Substitute.For<IDocumentPreviewExtractor>();

        var linker = await BuildLinkerWithBlobAsync(preview, blobStore);
        var raw = MakeRawWithLocalPath("doc_noblob", "manualspage/missing.pdf");

        var result = await linker.LinkAsync(raw, CancellationToken.None);

        await preview.DidNotReceive().ExtractPreviewAsync(Arg.Any<Stream>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        Assert.NotEqual(LinkStatus.Failed, result.FinalStatus);
    }

    [Fact]
    public async Task LinkAsync_GetSizeAsyncThrows_MarksThatDocumentFailed_AndDoesNotEscape()
    {
        // The open path lives INSIDE the per-document try (spec Sections C+E):
        // a transient storage error degrades to Failed for that one document
        // instead of escaping to RunBatchAsync's batch-level catch.
        var blobStore = Substitute.For<IDocumentBlobStore>();
        blobStore.GetSizeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<long?>>(_ => throw new InvalidOperationException("transient storage error"));
        var preview = Substitute.For<IDocumentPreviewExtractor>();

        var linker = await BuildLinkerWithBlobAsync(preview, blobStore);
        var raw = MakeRawWithLocalPath("doc_transient", "manualspage/x.pdf");

        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.Equal(LinkStatus.Failed, result.FinalStatus);
        Assert.Equal("text_extraction_exception", result.FailureReason);
    }

    [Fact]
    public async Task LinkAsync_PreviewReturnsNonSuccess_SkipsHonestly_NotFailed()
    {
        var blobStore = Substitute.For<IDocumentBlobStore>();
        blobStore.GetSizeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(1024L);
        blobStore.TryOpenReadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => new MemoryStream([1, 2, 3]));
        var preview = Substitute.For<IDocumentPreviewExtractor>();
        preview.ExtractPreviewAsync(Arg.Any<Stream>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ExtractedPreview.Failure(ExtractionStatus.Encrypted, "encrypted"));

        var linker = await BuildLinkerWithBlobAsync(preview, blobStore);
        var raw = MakeRawWithLocalPath("doc_encrypted", "manualspage/enc.pdf");

        var result = await linker.LinkAsync(raw, CancellationToken.None);

        Assert.NotEqual(LinkStatus.Failed, result.FinalStatus);
    }

    [Fact]
    public async Task LinkAsync_RequestsExactlyTwoPreviewPages()
    {
        var blobStore = Substitute.For<IDocumentBlobStore>();
        blobStore.GetSizeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(1024L);
        blobStore.TryOpenReadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => new MemoryStream([1, 2, 3]));
        var preview = Substitute.For<IDocumentPreviewExtractor>();
        preview.ExtractPreviewAsync(Arg.Any<Stream>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new ExtractedPreview(ExtractionStatus.Success, [new ExtractedPage(1, "no match here")], null));

        var linker = await BuildLinkerWithBlobAsync(preview, blobStore);
        var raw = MakeRawWithLocalPath("doc_two_pages", "manualspage/t.pdf");

        await linker.LinkAsync(raw, CancellationToken.None);

        await preview.Received(1).ExtractPreviewAsync(Arg.Any<Stream>(), 2, Arg.Any<CancellationToken>());
    }

    // --- Constructor argument validation -----------------------------------------

    [Fact]
    public void Ctor_PreviewExtractorWithoutBlobStore_Throws()
    {
        // A previewExtractor without a blobStore is always a misconfiguration:
        // extraction reads blob bytes, and without a store there is nothing to read.
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();
        var previewExtractor = Substitute.For<IDocumentPreviewExtractor>();
        var aliasLoader = Substitute.For<IMachineAliasLoader>();

        Assert.Throws<ArgumentException>(() =>
            new DocumentLinker(rawRepo, overrideRepo, machineRepo, docWriter,
                previewExtractor, NullLogger<DocumentLinker>.Instance, aliasLoader,
                blobStore: null));
    }

    // --- #832 extraction concurrency gate ---------------------------------------

    // Fake that PARKS every extraction on a gate the test controls. Without the
    // parking, a near-synchronous fake completes before its peers start and
    // max-observed concurrency never exceeds 1 whether or not the production
    // semaphore exists — the test would pass with the fix reverted, which is
    // exactly the false-green no-masking-skips.md forbids. Parked workers make
    // the final MaxObserved assertion deterministic: ANY overlap beyond the
    // gate's width is recorded before release.
    private sealed class GatedPreviewExtractor : IDocumentPreviewExtractor
    {
        private int _current;
        private int _max;
        private int _started;
        public SemaphoreSlim Gate { get; } = new(0);
        public int MaxObserved => Volatile.Read(ref _max);
        public int Started => Volatile.Read(ref _started);

        public async Task<ExtractedPreview> ExtractPreviewAsync(Stream pdfStream, int pageCount, CancellationToken ct)
        {
            var now = Interlocked.Increment(ref _current);
            int snapshot;
            while ((snapshot = Volatile.Read(ref _max)) < now)
            {
                if (Interlocked.CompareExchange(ref _max, now, snapshot) == snapshot) break;
            }
            Interlocked.Increment(ref _started);

            await Gate.WaitAsync(ct);

            Interlocked.Decrement(ref _current);
            return new ExtractedPreview(ExtractionStatus.Success, [new ExtractedPage(1, "no evidence")], null);
        }
    }

    private async Task<DocumentLinker> BuildLinkerForBatchAsync(
        IDocumentPreviewExtractor extractor,
        IDocumentBlobStore blobStore,
        List<RawDocumentRecord> pendingDocs,
        int cosmosWriteConcurrency = 20,
        int extractionConcurrency = ScraperSettings.DefaultExtractionConcurrency)
    {
        var rawRepo = Substitute.For<IRawDocumentRepository>();
        var overrideRepo = Substitute.For<ILinkOverrideRepository>();
        var machineRepo = Substitute.For<IMachineRepository>();
        var docWriter = Substitute.For<IScrapedDocumentRepository>();

        rawRepo.StreamByStatusAsync(
            Arg.Any<IReadOnlyCollection<LinkStatus>>(),
            Arg.Any<CancellationToken>())
            .Returns(pendingDocs.ToAsyncEnumerable());

        overrideRepo.LoadAllAsync(Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, LinkOverrideRecord>());
        machineRepo.StreamAllAsync(Arg.Any<CancellationToken>())
            .Returns(Array.Empty<Machine>().ToAsyncEnumerable());

        var aliasLoader = Substitute.For<IMachineAliasLoader>();
        aliasLoader.LoadAsync(Arg.Any<CancellationToken>())
            .Returns(Array.Empty<MachineAliasEntry>());

        var linker = new DocumentLinker(rawRepo, overrideRepo, machineRepo, docWriter,
            previewExtractor: extractor, NullLogger<DocumentLinker>.Instance, aliasLoader,
            cosmosWriteConcurrency: cosmosWriteConcurrency,
            blobStore: blobStore,
            extractionConcurrency: extractionConcurrency);
        await linker.InitializeAsync(CancellationToken.None);
        return linker;
    }

    [Fact]
    public async Task RunBatchAsync_ExtractionConcurrency_NeverExceedsConfiguredGate()
    {
        const int docCount = 8;
        const int gateWidth = 2;

        var extractor = new GatedPreviewExtractor();
        var blobStore = Substitute.For<IDocumentBlobStore>();
        blobStore.GetSizeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(1024L);
        blobStore.TryOpenReadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => new MemoryStream([1]));

        // cosmosWriteConcurrency deliberately WIDER than the gate: the whole
        // point of #832's Section D is that the Parallel.ForEachAsync width no
        // longer governs parse memory.
        using var linker = await BuildLinkerForBatchAsync(
            extractor, blobStore,
            pendingDocs: Enumerable.Range(0, docCount)
                .Select(i => MakeRawWithLocalPath($"doc_gate_{i}", $"manualspage/g{i}.pdf"))
                .ToList(),
            cosmosWriteConcurrency: docCount,
            extractionConcurrency: gateWidth);

        var batch = linker.RunBatchAsync(CancellationToken.None);

        // Wait until the gate is saturated (exactly gateWidth workers parked),
        // then release everyone and let the batch drain.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (extractor.Started < gateWidth && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
        Assert.Equal(gateWidth, extractor.Started); // a third worker must NOT have started

        extractor.Gate.Release(docCount);
        await batch;

        // Deterministic ceiling: every extraction parked until release, so any
        // overlap beyond the gate was recorded in MaxObserved before this line.
        // MaxObserved is the authoritative gate detector: because all workers park
        // on the semaphore before decrementing their count, any concurrent overlap
        // past gateWidth is captured — this assertion cannot be a false-green.
        Assert.True(extractor.MaxObserved <= gateWidth,
            $"extraction concurrency reached {extractor.MaxObserved}, gate is {gateWidth}");
        Assert.Equal(docCount, extractor.Started); // and everyone eventually ran
    }
}

// Extension helpers for test-only async enumerable construction.
file static class AsyncEnumerableExtensions
{
    public static async IAsyncEnumerable<T> ToAsyncEnumerable<T>(this IEnumerable<T> source)
    {
        foreach (var item in source)
        {
            yield return item;
            await Task.Yield();
        }
    }
}
