using System.Text.Json;
using Newtonsoft.Json;
using SephPlanner.Core;
using SephPlanner.Core.Model;
using SephPlanner.Core.Planning;
using SephPlanner.Core.Runtime;
using SephPlanner.Core.Solver;
using SephPlanner.DataTool;

namespace SephPlanner.Tests;

public sealed class PlanReplayTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "SephPlanner-replay-" + Guid.NewGuid().ToString("N"));
    private string PathOf(string name) => Path.Combine(_directory, name);

    [Fact]
    public void DiagnosticArchiveAndErrorRedactionPreserveReplayFingerprintsAndResults()
    {
        var (catalog, snapshot, preferences) = Inputs();
        using var runner = new PlanRunner(catalog);
        runner.Submit(snapshot, preferences, "saved-catalog");
        Await(runner);
        var capture = runner.CaptureReplay()!;
        var fingerprint = capture.RequestFingerprint;
        capture.LatestError = @"C:\Users\PrivateUser\error.log";
        capture.LatestError = new DiagnosticText().Redact(capture.LatestError);
        var path = PathOf("outbound.replay");
        PlanReplayFile.Write(path, JsonConvert.SerializeObject(capture, Formatting.Indented));
        var bytes = DiagnosticArchive.Create(new Dictionary<string, string>
        { ["report.json"] = "{}", ["plan.replay"] = File.ReadAllText(path) });
        using var archive = new MemoryStream(bytes);
        File.WriteAllText(path, DiagnosticArchive.Read(archive)["plan.replay"]);
        var restored = System.Text.Json.JsonSerializer.Deserialize<PlanReplay>(PlanReplayFile.Read(path))!;
        Assert.DoesNotContain("PrivateUser", restored.LatestError, StringComparison.Ordinal);
        Assert.Equal(fingerprint, restored.RequestFingerprint);
        Assert.Empty(restored.Expected!.Differences(ReplayResult.From(restored.Rebuild())));
        Assert.Equal(0, PlanReproduce.Run(path));
    }

    [Fact]
    public void PluginJsonReplaysPublishedInputsIncludingPreferencesCatalogAndAnchor()
    {
        var (catalog, snapshot, preferences) = Inputs();
        using var runner = new PlanRunner(catalog);
        runner.Submit(snapshot, preferences, "saved-catalog");
        Await(runner);
        var first = runner.State.Latest!;
        Assert.True(first.Verification.Passed);
        Assert.NotEmpty(first.Targets);
        var secondSnapshot = RoundTrip(snapshot);

        // 후보만 바꾸면 배치는 다시 풀리지 않으므로 앵커도 그대로다(그것이 2단계 게시의 요점이다).
        // 앵커까지 보려면 가방도 함께 달라져야 한다.
        secondSnapshot.Inventory!.Items[0].Enchant = 4;
        secondSnapshot.Offers.Add(new OfferedItem { DefinitionId = 4, Kind = "charm", Price = 2 });
        runner.Submit(secondSnapshot, preferences, "saved-catalog");
        Await(runner);
        var capture = runner.CaptureReplay()!;
        Assert.Equal(first.Targets.Count, capture.PreviousTargets!.Count);
        var path = PathOf("saved.replay");
        PlanReplayFile.Write(path, JsonConvert.SerializeObject(capture, Formatting.Indented));
        var restored = System.Text.Json.JsonSerializer.Deserialize<PlanReplay>(PlanReplayFile.Read(path))!;

        Assert.Equal(2, restored.PublishedGeneration);
        Assert.Equal(new GridPos(2, 0), restored.Snapshot!.Inventory!.Items[1].Position);
        Assert.Equal(4, restored.Catalog!.Charms!.Count);
        var prefs = restored.Preferences!.Restore();
        Assert.Equal(2, prefs.PinnedCharms[2]);
        Assert.Equal(-1, prefs.PinnedCharms[3]);
        Assert.Contains(3, prefs.HeldCharms);
        Assert.Contains(2, prefs.RetainedCharms);
        Assert.Contains(4, prefs.PresetCharms);
        Assert.Contains("GLACIER", prefs.PriorityCategories);
        Assert.True(prefs.Recommendations);
        Assert.Equal(7, prefs.CharmValues.Of(catalog.Charm(2)!)!.Base);
        Assert.Equal(PlanFingerprint.Full(secondSnapshot, preferences, "saved-catalog"), restored.RequestFingerprint);
        Assert.Equal(JsonConvert.SerializeObject(first.Targets), JsonConvert.SerializeObject(restored.PreviousTargets));

        // 원본 카탈로그가 바뀌어도 저장된 카탈로그만 사용한다.
        catalog.Charm(2)!.MaxLevel = 0;
        var replayed = restored.Rebuild();
        Assert.Empty(restored.Expected!.Differences(ReplayResult.From(replayed)));
        Assert.Equal(0, PlanReproduce.Run(path));
    }

    /// <summary>
    /// 자동 배치 직후의 계획은 탐색 없이 지금 배치를 채점한 것이다. 재현 자료가 그것을 싣지 않으면
    /// 재생이 탐색해 다른 답을 내고, 그 차이가 모델 탓처럼 보인다(제보 4ed5b25c).
    /// </summary>
    [Fact]
    public void ASettledPlanReplaysWithoutSearching()
    {
        var (catalog, snapshot, preferences) = Inputs();
        using var runner = new PlanRunner(catalog);
        runner.Submit(snapshot, preferences, "saved-catalog");
        Await(runner);
        var first = runner.State.Latest!;
        Assert.NotEmpty(first.Targets);
        runner.MarkApplied(first);

        var applied = RoundTrip(snapshot);
        foreach (var target in first.Targets)
        {
            if (target.IsTablet)
            {
                var tablet = applied.Inventory!.Tablets.Single(t => t.InstanceId == target.InstanceId);
                tablet.Position = target.To;
                tablet.Rotation = target.Rotation;
            }
            else
            {
                applied.Inventory!.Items.Single(i => i.InstanceId == target.InstanceId).Position = target.To;
            }
        }
        runner.Submit(applied, preferences, "saved-catalog");
        Assert.True(SpinWait.SpinUntil(
            () => runner.State.RequestedGeneration == 2 && runner.State.IsCurrent && runner.State.AdviceIsCurrent,
            TimeSpan.FromSeconds(10)));

        var capture = runner.CaptureReplay()!;
        Assert.True(capture.Settled);
        var path = PathOf("settled.replay");
        PlanReplayFile.Write(path, JsonConvert.SerializeObject(capture, Formatting.Indented));
        var restored = System.Text.Json.JsonSerializer.Deserialize<PlanReplay>(PlanReplayFile.Read(path))!;
        Assert.True(restored.Settled);
        var replayed = restored.Rebuild();
        Assert.False(replayed.HasPlacementChanges);
        Assert.Empty(restored.Expected!.Differences(ReplayResult.From(replayed)));
        Assert.Equal(0, PlanReproduce.Run(path));

        // 이 항목이 없는 옛 자료는 전처럼 탐색한다.
        var legacy = System.Text.Json.Nodes.JsonNode.Parse(JsonConvert.SerializeObject(capture))!.AsObject();
        Assert.True(legacy.Remove("Settled"));
        Assert.False(System.Text.Json.JsonSerializer.Deserialize<PlanReplay>(legacy.ToJsonString())!.Settled);
    }

    [Fact]
    public void CaptureWhileAnotherRequestRunsKeepsThePublishedSnapshotAndPreferences()
    {
        var (catalog, snapshot, preferences) = Inputs();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var calls = 0;
        PlanBuildOperation build = (GameSnapshot input, ICatalog source, PlanPreferences prefs,
            out PlanBlocker blocker, Plan? previous, LayoutCache layouts, bool settled, CancellationToken cancellation) =>
        {
            if (Interlocked.Increment(ref calls) > 1)
            {
                entered.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(10), CancellationToken.None));
            }
            return PlanBuilder.Build(input, source, prefs, out blocker, previous, layouts, cancellation);
        };
        using var runner = new PlanRunner(catalog, build);
        runner.Submit(snapshot, preferences, "saved");
        Await(runner);
        try
        {
            var changed = RoundTrip(snapshot);
            changed.Inventory!.Items[0].Enchant = 4;
            runner.Submit(changed, new PlanPreferences { Recommendations = false }, "saved");
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            var capture = RoundTrip(runner.CaptureReplay()!);
            Assert.Equal(2, capture.RequestedGeneration);
            Assert.Equal(1, capture.PublishedGeneration);
            Assert.Equal(0, capture.Snapshot!.Inventory!.Items[0].Enchant);
            Assert.Equal(2, capture.Preferences!.PinnedCharms![2]);
            Assert.Empty(capture.Expected!.Differences(ReplayResult.From(capture.Rebuild())));
        }
        finally
        {
            release.Set();
        }
        Await(runner);
        runner.Dispose();
        Assert.Null(runner.CaptureReplay());
    }

    [Fact]
    public void FailedNewRequestKeepsTheIdentityOfTheLastSuccessfulPlan()
    {
        var (catalog, snapshot, preferences) = Inputs();
        PlanBuildOperation build = (GameSnapshot input, ICatalog source, PlanPreferences prefs,
            out PlanBlocker blocker, Plan? previous, LayoutCache layouts, bool settled, CancellationToken cancellation) =>
        {
            blocker = PlanBlocker.None;
            if (input.Run!.Gold == 0) throw new InvalidOperationException("합성 실패");
            return PlanBuilder.Build(input, source, prefs, out blocker, previous, layouts, cancellation);
        };
        using var runner = new PlanRunner(catalog, build);
        runner.Submit(snapshot, preferences, "saved");
        Await(runner);
        var changed = RoundTrip(snapshot);
        changed.Run!.Gold = 0;

        // 배치가 다시 풀려야 이 조립기가 불린다. 소지금과 후보는 조언 쪽 지문에만 있다.
        changed.Inventory!.Items[0].Enchant = 4;
        changed.Offers.Add(new OfferedItem { Kind = "charm", DefinitionId = 4, Price = 1 });
        runner.Submit(changed, preferences, "saved");
        Assert.True(SpinWait.SpinUntil(() => runner.State.Error is not null, TimeSpan.FromSeconds(10)));
        var capture = RoundTrip(runner.CaptureReplay()!);
        Assert.Equal(1, capture.PublishedGeneration);
        Assert.Equal(2, capture.RequestedGeneration);
        Assert.Equal("합성 실패", capture.LatestError);
        Assert.Empty(capture.Expected!.Differences(ReplayResult.From(capture.Rebuild())));
    }

    [Fact]
    public void ComboChangeWithRecommendationsOffRecalculatesAndBlocksOldPlacement()
    {
        var (catalog, snapshot, preferences) = Inputs();
        preferences.Recommendations = false;
        preferences.PriorityCategories.Clear();
        using var runner = new PlanRunner(catalog);
        runner.Submit(snapshot, preferences, "saved");
        Await(runner);
        var before = runner.State;
        var changed = ReplayPreferences.From(preferences).Restore();
        changed.PriorityCategories.Add("GLACIER");
        var context = new AutoPlaceContext
        {
            Runner = before,
            CatalogVerified = true,
            CatalogGeneration = "saved",
            RuntimeVerification = PlanVerificationStatus.Passed,
            SessionActive = true,
            CurrentPlacementFingerprint = PlanFingerprint.Placement(snapshot, changed, "saved"),
        };
        Assert.Contains("최신 계획", AutoPlacePolicy.Evaluate(context).Reason);
        Assert.Equal(2, runner.Submit(snapshot, changed, "saved"));
        Await(runner);
        Assert.Equal(2, runner.State.Latest!.RequestGeneration);
        Assert.Equal(1, runner.State.Latest.Best.CharmPositions[11].Y);
    }

    [Fact]
    public void CuratedValueLookupAndFingerprintsSurviveConflictingIdentifiers()
    {
        var prefs = new PlanPreferences
        {
            CharmValues = new CharmValueBook(new CharmValueFile
            {
                Charms = new()
                {
                    new() { EntityId = 1, Id = "first", Base = 3 },
                    new() { EntityId = 1, Id = "second", Base = 7 },
                    new() { EntityId = 2, Id = "first", Base = 9 },
                },
            }),
        };
        var restored = RoundTrip(ReplayPreferences.From(prefs)).Restore();
        Assert.Equal(PlanFingerprint.PlanningContext(prefs, "saved"), PlanFingerprint.PlanningContext(restored, "saved"));
        foreach (var definition in new[]
                 {
                     new CharmDefinition { EntityId = 1, Id = "first" },
                     new CharmDefinition { EntityId = 1, Id = "second" },
                     new CharmDefinition { EntityId = 2, Id = "first" },
                 })
            Assert.Equal(prefs.CharmValues.Of(definition)!.Base, restored.CharmValues.Of(definition)!.Base);
    }

    [Fact]
    public void InvalidOrIncompleteInputsNeverFallBackToLocalDefaults()
    {
        var original = Capture();
        var missingSettings = RoundTrip(original);
        missingSettings.Preferences!.PinnedCharms = null;
        Assert.Throws<InvalidDataException>(() => missingSettings.Rebuild());
        var missingCatalog = RoundTrip(original);
        missingCatalog.Catalog!.Charms = null;
        Assert.Throws<InvalidDataException>(() => missingCatalog.Rebuild());
        var duplicateCatalog = RoundTrip(original);
        duplicateCatalog.Catalog!.Charms!.Add(duplicateCatalog.Catalog.Charms[0]);
        Assert.Throws<InvalidDataException>(() => duplicateCatalog.Rebuild());
        var changedInput = RoundTrip(original);
        changedInput.Preferences!.PriorityCategories!.Clear();
        Assert.Throws<InvalidDataException>(() => changedInput.Rebuild());
        var missingResults = RoundTrip(original);
        missingResults.Expected = null;
        Assert.Throws<InvalidDataException>(() => missingResults.Rebuild());
        var oldSchema = RoundTrip(original);
        oldSchema.Version = 0;
        Assert.Throws<InvalidDataException>(() => oldSchema.Rebuild(true));
        var oldCatalog = RoundTrip(original);
        oldCatalog.CatalogVersion = 19;
        Assert.Throws<InvalidDataException>(() => oldCatalog.Rebuild(true));
    }

    [Fact]
    public void CatalogVersion20StillReplaysAfterTheGrowthFieldsWereAdded()
    {
        // 카탈로그 형식 검사는 --allow-model-change 로도 못 넘는다. 20 을 빼면 0.3.3·0.3.4 로
        // 모은 제보가 영영 재생되지 않으므로, 더하기만 한 변경에서는 계속 받아야 한다.
        var replay = RoundTrip(Capture());
        replay.CatalogVersion = 20;
        var plan = replay.Rebuild(true);
        Assert.Empty(replay.Expected!.Differences(ReplayResult.From(plan)));
    }

    [Fact]
    public void CatalogVersion22StillReplaysAfterThePlanetDamageTableWasAdded()
    {
        // 소환 행성의 피해량 표를 더하기만 한 변경이다. 빠진 것은 수집하지 않은 것으로 읽혀
        // 거대화 크기가 예전 어림값으로 물러서므로, 그때 모은 자료의 결과가 그대로 나온다.
        var replay = RoundTrip(Capture());
        replay.CatalogVersion = 22;

        // 번호만 내리면 형식 검사만 지날 뿐이다. 그때 모은 자료에는 이 항목이 아예 없으므로
        // 비워 두고 재생해야 "빠지면 옛 어림값으로 물러선다" 를 실제로 지난다.
        foreach (var charm in replay.Catalog!.Charms!)
        {
            charm.SummonDamageByLevel.Clear();
            charm.IsSummonPlanet = false;
        }
        var plan = replay.Rebuild(true);
        Assert.Empty(replay.Expected!.Differences(ReplayResult.From(plan)));
    }

    [Fact]
    public void CatalogVersion23StillReplaysWithoutTabletDiscardRestrictions()
    {
        var json = Newtonsoft.Json.Linq.JObject.Parse(JsonConvert.SerializeObject(Capture()));
        json["CatalogVersion"] = 23;
        foreach (var tablet in json["Catalog"]!["Tablets"]!.Cast<Newtonsoft.Json.Linq.JObject>())
            tablet.Remove("CannotDiscard");
        var replay = System.Text.Json.JsonSerializer.Deserialize<PlanReplay>(json.ToString())!;

        Assert.Empty(replay.Expected!.Differences(ReplayResult.From(replay.Rebuild(true))));
    }

    [Fact]
    public void CatalogVersion24StillReplaysAfterDisplayNamesChanged()
    {
        var replay = RoundTrip(Capture());
        replay.CatalogVersion = 24;

        Assert.Empty(replay.Expected!.Differences(ReplayResult.From(replay.Rebuild(true))));
    }

    /// <summary>형식 26 은 콤보 단계에서 효과 없는 구형 단계를 뺐을 뿐이다. 25 로 모은 제보는 제 카탈로그로 그대로 풀린다.</summary>
    [Fact]
    public void CatalogVersion25StillReplaysAfterLegacyComboStagesWereDropped()
    {
        var replay = RoundTrip(Capture());
        replay.CatalogVersion = 25;

        Assert.Empty(replay.Expected!.Differences(ReplayResult.From(replay.Rebuild(true))));
    }

    /// <summary>
    /// 형식을 올리면서 바로 아래 번호를 목록에 더하지 않으면 그 형식으로 나간 판의 제보가 통째로 거절된다 -
    /// 27 이 빠져 0.5.0~0.6.2 의 제보가 그랬다. 형식을 일부러 잘라낼 때는 여기 시작 번호를 함께 올린다.
    /// </summary>
    [Fact]
    public void EveryCatalogVersionSince20StillReplays()
    {
        for (var version = 20; version <= PlannerData.CatalogVersion; version++)
        {
            var replay = RoundTrip(Capture());
            replay.CatalogVersion = version;

            Assert.Empty(replay.Expected!.Differences(ReplayResult.From(replay.Rebuild(true))));
        }
    }

    [Fact]
    public void DifferentModelRequiresExplicitComparisonAndStillChecksResults()
    {
        var capture = Capture();
        capture.CoreBuild = "another-build";
        Assert.Throws<InvalidDataException>(() => capture.Rebuild());
        Assert.Empty(capture.Expected!.Differences(ReplayResult.From(capture.Rebuild(true))));
        var path = PathOf("changed.replay");
        PlanReplayFile.Write(path, JsonConvert.SerializeObject(capture));
        Assert.Equal(1, PlanReproduce.Run(path));
        // 이 기계의 데이터 폴더에 덤프가 있으면 값어치를 다시 재어 결과가 달라진다. 빈 폴더를 넘겨 저장된 표로 풀게 한다.
        var noDump = PathOf("no-dump");
        Assert.Equal(0, PlanReproduce.Run(path, true, noDump));
        capture.Expected.Scores["최선"] += 10;
        PlanReplayFile.Write(path, JsonConvert.SerializeObject(capture));
        Assert.Equal(2, PlanReproduce.Run(path, true, noDump));
    }

    [Fact]
    public void CorruptAndMalformedFilesReturnFailure()
    {
        var path = PathOf("corrupt.replay");
        PlanReplayFile.Write(path, JsonConvert.SerializeObject(Capture()));
        File.AppendAllText(path, " ");
        Assert.Throws<InvalidDataException>(() => PlanReplayFile.Read(path));
        Assert.Equal(1, PlanReproduce.Run(path));
        PlanReplayFile.Write(path, "{");
        Assert.Equal(1, PlanReproduce.Run(path));
        Assert.Equal(1, PlanReproduce.Run(PathOf("missing.replay")));
    }

    [Fact]
    public void ResultComparisonDetectsEqualScoreLayoutAndRecommendationChanges()
    {
        var replay = Capture();
        var plan = replay.Rebuild();
        var expected = ReplayResult.From(plan);
        var charm = plan.Best.CharmPositions.First();
        plan.Best.CharmPositions[charm.Key] = new GridPos(5, 1);
        Assert.Contains(expected.Differences(ReplayResult.From(plan)), text => text.Contains("아이템/"));
        plan.Best.CharmPositions[charm.Key] = charm.Value;
        plan.Offers.Add(new OfferAdvice { Candidate = new OfferCandidate { DefinitionId = 999, Kind = "charm" } });
        Assert.Contains(expected.Differences(ReplayResult.From(plan)), text => text.StartsWith("후보/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("--solve")]
    [InlineData("--prediction-probe")]
    [InlineData("--measure")]
    [InlineData("--values")]
    [InlineData("--charm-stats")]
    [InlineData("--charm-stats", "C:/Games/Sephiria")]
    [InlineData("--check", "snapshot.json")]
    [InlineData("--replay", "recordings")]
    [InlineData("C:/Games/Sephiria")]
    [InlineData("--reproduce", "input.replay")]
    [InlineData("--reproduce", "input.replay", "--allow-model-change")]
    [InlineData("--churn", "snapshot.json", "3")]
    [InlineData("--bench", "input.replay")]
    [InlineData("--bench", "input.replay", "--offers", "charm:1083,tablet:2047")]
    public void DocumentedCommandsAreAccepted(params string[] args) => Assert.Null(CommandLine.Error(args));

    [Theory]
    [InlineData("--unknown")]
    [InlineData("--help", "--solve")]
    [InlineData("--reproduce")]
    [InlineData("--reproduce", "--check")]
    [InlineData("--reproduce", "input.replay", "--values")]
    [InlineData("--allow-model-change")]
    [InlineData("--churn", "snapshot.json", "0")]
    [InlineData("--churn", "snapshot.json", "bad")]
    [InlineData("--bench")]
    [InlineData("--bench", "input.replay", "--offers")]
    public void InvalidCommandsAreRejected(params string[] args) => Assert.NotNull(CommandLine.Error(args));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacyNumericFingerprintsReplayWithoutSkippingTamperChecks(bool mono)
    {
        var replay = Capture();
        replay.Version = 1;
        replay.CatalogVersion = 15;
        replay.Preferences!.CharmValues!.Charms[0].Base = 0.85000002384185791;
        var prefs = replay.Preferences.Restore();
        var context = PlanFingerprint.PlanningContext(prefs, replay.CatalogGeneration,
            mono ? FingerprintFormat.LegacyMono : FingerprintFormat.LegacyDotNet);
        replay.RequestFingerprint = PlanFingerprint.Full(replay.Snapshot!, prefs, replay.CatalogGeneration,
            PlanFingerprint.Placement(replay.Snapshot!, context));
        Assert.NotNull(replay.Rebuild());
        replay.Preferences.CharmValues.Charms[0].Base = 9;
        Assert.Throws<InvalidDataException>(() => replay.Rebuild(true));
    }

    [Fact]
    public void NewReplayPreservesBackportedCatalogFlags()
    {
        var replay = Capture();
        replay.Catalog!.Charms![0].CannotDiscard = true;
        replay.Catalog.Charms[0].HasNoActivationEffect = true;
        var restored = RoundTrip(replay);
        Assert.Equal(9, restored.Version);
        Assert.Equal(PlannerData.CatalogVersion, restored.CatalogVersion);
        Assert.True(restored.Catalog!.Restore().Charm(1)!.CannotDiscard);
        Assert.True(restored.Catalog.Restore().Charm(1)!.HasNoActivationEffect);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(9)]
    public void ActualGameMonoCaptureReplaysAndRejectsAlteredInput(int version)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", $"replay-v{version}-mono.json");
        var replay = System.Text.Json.JsonSerializer.Deserialize<PlanReplay>(File.ReadAllText(path))!;
        Assert.Equal(version, replay.Version);
        Assert.Empty(replay.Expected!.Differences(ReplayResult.From(replay.Rebuild(true))));
        replay.Snapshot!.Inventory!.Items[0].Enchant++;
        Assert.Throws<InvalidDataException>(() => replay.Rebuild(true));
    }

    private static PlanReplay Capture()
    {
        var (catalog, snapshot, preferences) = Inputs();
        using var runner = new PlanRunner(catalog);
        runner.Submit(snapshot, preferences, "saved");
        Await(runner);
        return RoundTrip(runner.CaptureReplay()!);
    }

    internal static T RoundTrip<T>(T input) =>
        System.Text.Json.JsonSerializer.Deserialize<T>(JsonConvert.SerializeObject(input))!;

    /// <summary>배치와 조언 둘 다 끝날 때까지. 재현 자료는 조언까지 붙은 계획을 잡아야 한다.</summary>
    internal static void Await(PlanRunner runner) =>
        Assert.True(
            SpinWait.SpinUntil(
                () => runner.State.IsCurrent && runner.State.AdviceIsCurrent, TimeSpan.FromSeconds(10)),
            runner.State.Error ?? runner.State.AdviceError);

    internal static (Catalog Catalog, GameSnapshot Snapshot, PlanPreferences Preferences) Inputs()
    {
        var catalog = new Catalog(
            new[] { new TabletDefinition { EntityId = 2001, Id = "tablet", Query = "RIGHT 2", IsRotatable = true } },
            new[]
            {
                new CharmDefinition { EntityId = 1, Id = "key", Behavior = "Charm_3Elemental_ByRow", MaxLevel = 3, LineCategories = new() { "EMBER", "GLACIER" } },
                new CharmDefinition { EntityId = 2, Id = "wand", MaxLevel = 3, Categories = new() { "GLACIER" } },
                new CharmDefinition { EntityId = 3, Id = "item", MaxLevel = 3, Categories = new() { "EMBER" } },
                new CharmDefinition { EntityId = 4, Id = "offered", MaxLevel = 3, Categories = new() { "GLACIER" } },
            },
            new[]
            {
                new ComboDefinition { Id = "EMBER", Thresholds = new() { 2, 4 } },
                new ComboDefinition { Id = "GLACIER", Thresholds = new() { 2, 4 } },
            });
        var snapshot = new GameSnapshot
        {
            GameVersion = "합성 입력",
            Run = new RunState { Gold = 100 },
            Inventory = new InventoryState
            {
                Width = 6,
                Height = 2,
                Storage = 12,
                Items = new()
                {
                    new() { DefinitionId = 1, InstanceId = 11, Position = new(0, 0), IsActive = true },
                    new() { DefinitionId = 2, InstanceId = 12, Position = new(2, 0), EffectiveLevel = 2, IsActive = true },
                    new() { DefinitionId = 3, InstanceId = 13, Position = new(3, 0), IsActive = true },
                },
                Tablets = new() { new() { DefinitionId = 2001, InstanceId = 21, Position = new(1, 0), IsApplied = true, IsRotatable = true } },
                LevelMatrix = new() { ["2,0"] = 2 },
                ComboCounts = new() { ["EMBER"] = 2, ["GLACIER"] = 1 },
            },
        };
        var preferences = new PlanPreferences
        {
            PriorityCategories = new() { "GLACIER" },
            PinnedCharms = new() { [2] = 2, [3] = -1 },
            HeldCharms = new() { 3 },
            RetainedCharms = new() { 2 },
            PresetCharms = new() { 4 },
            CharmValues = new CharmValueBook(new CharmValueFile
            {
                Charms = new() { new() { Id = "wand", EntityId = 2, Base = 7, PerLevel = 2 } },
            }),
        };
        return (catalog, snapshot, preferences);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
