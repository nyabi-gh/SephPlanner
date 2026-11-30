using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using SephPlanner.Core.Extensions;
using SephPlanner.Core.Model;
using SephPlanner.Core.Planning;
using SephPlanner.Core.Runtime;
using SephPlanner.Core.Solver;
using SephPlanner.Core.Text;
using SephPlanner.Diagnostics;
using SephPlanner.Plugin;
using SephPlanner.Plugin.Net;

namespace SephPlanner.Tests;

public sealed class SecurityAndQualityRegressionTests
{
    // 게임 1.1.4 의 실제 카탈로그 세대(카탈로그 29, 2026-11-20 macOS)의 charms·tablets·combos.json 크기 합. 정의 수는 314·70·20 이다.
    private const int RealCatalogBytes = 548_438 + 18_332 + 12_277;

    [Fact]
    public async Task AutomaticDiagnosticWithARealSizedCatalogReachesTheServer()
    {
        var catalog = new Catalog(
            Enumerable.Range(0, 70).Select(i => new TabletDefinition { Id = "Tablet" + i, EntityId = 5000 + i }),
            Enumerable.Range(0, 314).Select(i => new CharmDefinition
            {
                Id = "Charm" + i,
                EntityId = 1000 + i,
                EffectLines = Enumerable.Range(0, 3).Select(line => $"효과 {line}: " + new string('가', 300)).ToList(),
            }),
            Enumerable.Range(0, 20).Select(i => new ComboDefinition { Id = "Combo" + i }));
        var failure = new PlanFailure
        {
            Stage = "placement",
            Snapshot = new GameSnapshot(),
            Preferences = ReplayPreferences.From(PlanPreferences.None),
            CatalogGeneration = "test",
            Catalog = catalog,
        };
        // Plugin.Diagnostics 의 TryQueueAutomaticDiagnostic 이 짓는 것과 같은 모양이다. 0.6.7 도 같은 모양을 보낸다.
        var incident = new
        {
            Trigger = "automatic",
            failure.Stage,
            failure.OccurredUtc,
            Detail = "계산 실패",
            FailedInput = new
            {
                failure.Snapshot,
                failure.Preferences,
                failure.CatalogGeneration,
                Catalog = catalog.Export(),
                failure.PreviousTargets,
            },
        };

        using var directory = new DiagnosticTestDirectory();
        var capture = new DiagnosticCapture(new DiagnosticText(), _ => { }, directory.Path);
        capture.Finish("test", failure.Preferences, incident: incident);
        Assert.True(Encoding.UTF8.GetByteCount(capture.Files["report.json"]) >= RealCatalogBytes);

        var archive = DiagnosticArchive.Create(capture.Files);
        using var storage = new DiagnosticTestDirectory();
        using var store = new DiagnosticStore(new DiagnosticServerOptions { StorageDirectory = storage.Path });
        using (var input = new MemoryStream(archive))
            Assert.Equal(DiagnosticSaveResult.Created,
                await store.SaveAsync(capture.Id, DiagnosticArchive.Hash(archive), input, "127.0.0.1", CancellationToken.None));
        Assert.Equal(capture.Id.ToString("N"), Assert.Single(await store.ListAsync(0, CancellationToken.None)).ReportId);
    }

    [Fact]
    public void DiagnosticTextRedactsQueryTokensAndMacUsersWithSpaces()
    {
        var text = new DiagnosticText();
        var redacted = text.Redact("GET https://example.test/api?token=secret123&x=1 /Users/Jane Doe/Library/Logs/Player.log");
        Assert.DoesNotContain("secret123", redacted);
        Assert.DoesNotContain("Jane Doe", redacted);
        Assert.Contains("?token=<가림>", redacted);
        Assert.Contains("<사용자 폴더>", redacted);
    }

    [Fact]
    public void DiagnosticTextDoesNotOverRedactPlainProseOrLowercaseRoutes()
    {
        var text = new DiagnosticText();
        Assert.Equal("<사용자 폴더> failed to load", text.Redact("/Users/alice failed to load"));
        Assert.Equal("GET /users/profile failed", text.Redact("GET /users/profile failed"));
    }

    [Fact]
    public void DiagnosticCaptureRedactsReplayFreeTextBeforeHashingAndExtensions()
    {
        using var directory = new DiagnosticTestDirectory();
        var log = new DiagnosticText();
        var capture = new DiagnosticCapture(log, _ => { }, directory.Path);
        List<ExtensionStamp> Stamps() => new()
        {
            new()
            {
                Id = "ext",
                Version = "1.0",
                Notes = new ExtensionNotes
                {
                    Lines = { @"C:\Users\SecretUser\note", "api_key=abc123" },
                    Candidates = { [1] = new CandidateNote { Tag = "tag", Description = "https://x.test?token=tok888" } },
                },
            },
        };
        // 게임 자료의 글은 가림 규칙에 걸리더라도 그대로 가야 한다 - 재현 입력이 바뀌면 지문 검증이 깨진다.
        var replay = new PlanReplay
        {
            LatestError = "failed at /home/hong/x",
            Extensions = Stamps(),
            Catalog = new ReplayCatalog { Charms = new List<CharmDefinition> { new() { EffectLines = { "see /home/user" } } } },
            Preferences = new ReplayPreferences
            {
                CharmValues = new CharmValueFile
                {
                    Charms =
                    {
                        new() { Id = "Charm", Tier = 3, Note = "password: hunter2", Sources = { "https://x.test?token=tok777" }, Tags = { "/Users/SecretUser/t" } },
                    },
                },
            },
        };
        var original = Path.Combine(directory.Path, "original.replay");
        PlanReplayFile.Write(original, Newtonsoft.Json.JsonConvert.SerializeObject(replay, Newtonsoft.Json.Formatting.Indented));
        capture.Collect("plan.replay", () => capture.WriteReplayCopy(replay, original));
        capture.Finish("test", ReplayPreferences.From(PlanPreferences.None), extensions: Stamps());

        var sent = Path.Combine(directory.Path, "sent.replay");
        File.WriteAllText(sent, capture.Files["plan.replay"]);
        var body = PlanReplayFile.Read(sent);
        Assert.DoesNotContain("hong", body);
        Assert.DoesNotContain("SecretUser", body);
        Assert.DoesNotContain("abc123", body);
        Assert.DoesNotContain("tok888", body);
        Assert.DoesNotContain("hunter2", body);
        Assert.DoesNotContain("tok777", body);
        Assert.Contains("see /home/user", body);
        Assert.DoesNotContain("SecretUser", capture.Files["report.json"]);
        Assert.DoesNotContain("tok888", capture.Files["report.json"]);
    }

    [Fact]
    public void DiagnosticCaptureCopiesAReplayWithNothingToRedact()
    {
        using var directory = new DiagnosticTestDirectory();
        var capture = new DiagnosticCapture(new DiagnosticText(), _ => { }, directory.Path);
        var original = Path.Combine(directory.Path, "original.replay");
        var replay = new PlanReplay { LatestError = "계산 실패" };
        PlanReplayFile.Write(original, Newtonsoft.Json.JsonConvert.SerializeObject(replay, Newtonsoft.Json.Formatting.Indented));
        capture.Collect("plan.replay", () => capture.WriteReplayCopy(replay, original));
        Assert.Equal(File.ReadAllText(original), capture.Files["plan.replay"]);
    }

    [Fact]
    public async Task AutomaticUploadClientValidatesAutomaticConsentKeyDirectly()
    {
        using var client = new DiagnosticUploadClient(new StubHandler());
        var id = Guid.NewGuid();
        var archive = DiagnosticArchive.Create(new Dictionary<string, string> { ["report.json"] = "{}" });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.SendAutomaticAsync(DiagnosticUploadClient.DefaultEndpointUri, DiagnosticUploadClient.DefaultConsentKey, id, archive, CancellationToken.None));

        var receipt = await client.SendAutomaticAsync(
            DiagnosticUploadClient.DefaultEndpointUri, AutomaticDiagnosticPolicy.DefaultConsentKey, id, archive, CancellationToken.None);
        Assert.Equal(id.ToString("N"), receipt);
    }

    [Fact]
    public void AutomaticPolicyCanAcceptDoesNotConsumeThrottleOrSessionBudget()
    {
        var now = TimeSpan.Zero;
        var throttle = new DiagnosticUploadThrottle(TimeSpan.FromMinutes(1), () => now);
        var policy = new AutomaticDiagnosticPolicy();

        Assert.True(policy.CanAccept("stage|error", throttle, out var later));
        Assert.False(later);
        Assert.True(throttle.Ready);
        Assert.True(policy.TryAccept("stage|error", throttle, out _));
        Assert.False(throttle.Ready);
    }

    [Fact]
    public void HungarianAssignmentRejectsNaNAndInfinityInsteadOfLoopingForever()
    {
        var nan = new double[,] { { double.NaN, 1.0 }, { 2.0, 3.0 } };
        Assert.Throws<InvalidOperationException>(() => HungarianAssignment.Solve(nan, out _));

        var posInf = new double[,] { { double.PositiveInfinity, 1.0 }, { 2.0, 3.0 } };
        Assert.Throws<InvalidOperationException>(() => HungarianAssignment.Solve(posInf, out _));

        var negInf = new double[,] { { double.NegativeInfinity, 1.0 }, { 2.0, 3.0 } };
        Assert.Throws<InvalidOperationException>(() => HungarianAssignment.Solve(negInf, out _));
    }

    /// <summary>입력은 유한해도 전위가 넘칠 만큼 크면, 멈추지 않고 온전한 배정을 내거나 거절해야 한다.</summary>
    [Theory]
    [InlineData(1e308)]
    [InlineData(1.7e308)]
    public void HungarianAssignmentWithHugeFiniteCostsEndsWithAWholeAssignmentOrRejects(double big)
    {
        var random = new Random(1);
        for (var trial = 0; trial < 200; trial++)
        {
            var cost = new double[4, 5];
            for (var row = 0; row < 4; row++)
                for (var column = 0; column < 5; column++)
                    cost[row, column] = random.Next(3) == 0 ? (random.Next(2) == 0 ? big : -big) : random.NextDouble();
            int[] assignment;
            try { assignment = HungarianAssignment.Solve(cost, out _); }
            catch (InvalidOperationException) { continue; }
            Assert.All(assignment, column => Assert.InRange(column, 0, 4));
            Assert.Equal(assignment.Length, assignment.Distinct().Count());
        }
    }

    [Fact]
    public void PlacementQualityHandlesExtremeDoublesWithoutOverflow()
    {
        var low = new PlacementQuality(0, 0, 0, 0, double.MinValue, 0, 0, 0, 0, 0, 0);
        var mid = new PlacementQuality(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        var high = new PlacementQuality(0, 0, 0, 0, double.MaxValue, 0, 0, 0, 0, 0, 0);

        Assert.True(low.CompareTo(mid) < 0);
        Assert.True(mid.CompareTo(high) < 0);
        Assert.True(low.CompareTo(high) < 0);
        Assert.True(high.CompareTo(low) > 0);
        Assert.Equal(0, high.CompareTo(high));
    }

    [Fact]
    public void PlacementQualityCompareToIsStrictlyTransitiveNearTolerance()
    {
        var step = PlacementQuality.Tolerance * 0.6;
        var items = Enumerable.Range(0, 20)
            .Select(i => new PlacementQuality(0, 0, 0, 0, i * step, 0, 10.0, 0, 0, i * step, 0.05))
            .ToList();

        for (var i = 0; i < items.Count; i++)
        {
            for (var j = 0; j < items.Count; j++)
            {
                Assert.Equal(items[i].CompareTo(items[j]), -items[j].CompareTo(items[i]));
                for (var k = 0; k < items.Count; k++)
                {
                    var ab = items[i].CompareTo(items[j]);
                    var bc = items[j].CompareTo(items[k]);
                    var ac = items[i].CompareTo(items[k]);
                    if (ab == 0 && bc == 0) Assert.Equal(0, ac);
                    if (ab > 0 && bc >= 0) Assert.True(ac > 0);
                    if (ab < 0 && bc <= 0) Assert.True(ac < 0);
                }
            }
        }
    }

    [Fact]
    public async Task LocalizationScopeIsolatesConcurrentTasks()
    {
        using var outer = Localization.Scope(Language.Korean);
        var tasks = new[]
        {
            Task.Run(async () =>
            {
                using var _ = Localization.Scope(Language.English);
                await Task.Delay(10);
                Assert.Equal(Language.English, Localization.Current);
                Assert.Equal("Auto-place", Localization.Tr("자동 배치"));
            }),
            Task.Run(async () =>
            {
                using var _ = Localization.Scope(Language.Japanese);
                await Task.Delay(10);
                Assert.Equal(Language.Japanese, Localization.Current);
                Assert.Equal("自動配置", Localization.Tr("자동 배치"));
            }),
        };
        await Task.WhenAll(tasks);
        Assert.Equal(Language.Korean, Localization.Current);
    }

    [Fact]
    public void LocalizationUseRespectsActiveScope()
    {
        using var outer = Localization.Scope(Language.English);
        Assert.Equal(Language.English, Localization.Current);
        using (Localization.Use(Language.Japanese))
        {
            Assert.Equal(Language.Japanese, Localization.Current);
        }
        Assert.Equal(Language.English, Localization.Current);
    }

    [Fact]
    public void PlanExtensionsIsolateSnapshotMutationsAndClampNoteLengths()
    {
        var registry = new ExtensionRegistry();
        var mutator = new MutatingExtension();
        registry.Register(mutator);

        var snapshot = new GameSnapshot { Inventory = new InventoryState { Width = 4, Height = 4, Storage = 16 } };
        snapshot.Inventory.Items.Add(new PlacedItem { DefinitionId = 1, InstanceId = 1 });
        snapshot.Offers.Add(new OfferedItem { DefinitionId = 1 });

        registry.Overlay(snapshot, CharmValueBook.Empty, _ => { });
        Assert.Single(snapshot.Inventory.Items);

        var notes = registry.Notes(snapshot, new ExtensionNoteContext(false, Array.Empty<string>()), _ => { });
        Assert.Single(notes.Lines);
        Assert.True(notes.Lines[0].Length <= ExtensionRegistry.MaxLineLength);
        var candidate = notes.Candidate(1);
        Assert.NotNull(candidate);
        Assert.True(candidate!.Description.Length <= ExtensionRegistry.MaxDescriptionLength);
    }

    [Fact]
    public void ApplyPlanValidatorRejectsMovingImmovableItems()
    {
        var command = new ApplyPlanCommand
        {
            ExpectedWidth = 3,
            ExpectedHeight = 3,
            ExpectedStorage = 9,
            Targets =
            {
                new PlanTarget
                {
                    InstanceId = -1,
                    From = new GridPos(0, 0),
                    To = new GridPos(1, 0),
                    Immovable = true,
                },
            },
        };
        var live = new[]
        {
            new LivePlanItem { InstanceId = -1, Position = new GridPos(0, 0) },
        };
        var error = ApplyPlanValidator.Validate(command, live, 3, 3, 9);
        Assert.NotNull(error);
    }

    [Fact]
    public void CatalogBundleStoreWriteAtomicHandlesRelativeFilePath()
    {
        var relative = "sephplanner-atomic-" + Guid.NewGuid().ToString("N") + ".tmp";
        var fullPath = Path.GetFullPath(relative);
        try
        {
            CatalogBundleStore.WriteAtomic(relative, "ok");
            Assert.Equal("ok", File.ReadAllText(fullPath));
        }
        finally
        {
            if (File.Exists(fullPath)) File.Delete(fullPath);
        }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var id = request.Headers.GetValues("X-SephPlanner-Report-Id").Single();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent(id, Encoding.ASCII, "text/plain"),
            });
        }
    }

    private sealed class MutatingExtension : IPlanExtension, IPlanExtensionNotes
    {
        public string Id => "mutator";

        public CharmValueFile? Values(GameSnapshot snapshot)
        {
            snapshot.Inventory?.Items.Clear();
            return null;
        }

        public ExtensionNotes? Notes(GameSnapshot snapshot, ExtensionNoteContext context)
        {
            snapshot.Inventory?.Items.Clear();
            return new ExtensionNotes
            {
                Lines = { new string('a', ExtensionRegistry.MaxLineLength + 50) },
                Candidates =
                {
                    [1] = new CandidateNote
                    {
                        Tag = "tag",
                        Description = new string('b', ExtensionRegistry.MaxDescriptionLength + 50),
                    },
                },
            };
        }
    }
}
