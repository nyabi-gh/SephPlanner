using SephPlanner.Core.Model;
using SephPlanner.Core.Planning;
using SephPlanner.Core.Runtime;
using SephPlanner.Core.Solver;
using SephPlanner.Core.Tablets;

namespace SephPlanner.Tests;

public class DiscardAdvisorTests
{
    private static PlacementProblem Problem(bool combo = true)
    {
        var problem = new PlacementProblem
        {
            Grid = new GridSpec(5, 1, 5),
            ComboCounts = new Dictionary<string, int> { ["TEST"] = 2 },
            Combos = _ => new ComboDefinition { Id = "TEST", Thresholds = { combo ? 2 : 3 } },
        };
        problem.Charms.Add(new CharmSlot
        {
            InstanceId = 1,
            Definition = new CharmDefinition
            {
                EntityId = 1,
                Id = "자물쇠",
                CriteriaType = "CharmActivateCriteria_BothSidesAreEmpty",
                MaxLevel = 0,
            },
            Worth = new CharmWorth { Base = 20, PerLevel = 0 },
        });
        for (var id = 2; id <= 3; id++)
            problem.Charms.Add(new CharmSlot
            {
                InstanceId = id,
                Definition = new CharmDefinition { EntityId = id, Id = "일반", MaxLevel = 0, Categories = { "TEST" } },
            });
        foreach (var charm in problem.Charms) problem.CurrentCharms[charm.InstanceId] = new GridPos(charm.InstanceId - 1, 0);
        problem.Tablets.Add(new TabletSlot { InstanceId = 4, Definition = new TabletDefinition { EntityId = 4, Id = "석판" } });
        problem.CurrentTablets[4] = new TabletSpot(new GridPos(4, 0), 0);
        return problem;
    }

    [Fact]
    public void RemovingATabletCanEnableALockWithoutChangingTheInventoryOrLosingACombo()
    {
        var problem = Problem();
        var baseline = PlacementSolver.Solve(problem);
        Assert.Contains(1, baseline.InactiveCharms);

        var advice = DiscardAdvisor.Rank(problem, baseline);

        var tablet = Assert.Single(advice);
        Assert.Equal(4, tablet.InstanceId);
        Assert.True(tablet.IsTablet);
        Assert.Equal(new GridPos(4, 0), tablet.Position);
        Assert.Equal(20, tablet.Gain, 6);
        Assert.Contains("자물쇠", tablet.Activated);
        Assert.False(tablet.ReducesComboCount);
        Assert.Equal(3, problem.Charms.Count);
        Assert.Single(problem.Tablets);
        Assert.Equal(3, baseline.CharmPositions.Count);
        Assert.Single(baseline.TabletPositions);
        Assert.Equal(2, problem.ComboCounts!["TEST"]);
    }

    [Fact]
    public void ATabletThatCannotBeDiscardedIsNeverSuggested()
    {
        var problem = Problem();
        problem.Tablets[0].Definition.CannotDiscard = true;
        var baseline = PlacementSolver.Solve(problem);

        Assert.DoesNotContain(DiscardAdvisor.Rank(problem, baseline), a => a.IsTablet);
    }

    [Fact]
    public void AnArtifactCanBeSuggestedWhenNoActiveComboStepIsLost()
    {
        var problem = Problem(combo: false);
        var advice = DiscardAdvisor.Rank(problem, PlacementSolver.Solve(problem));
        Assert.Contains(advice, a => !a.IsTablet && a.ReducesComboCount && a.Activated.Contains("자물쇠"));
    }

    [Fact]
    public void AnImmovableArtifactIsNeverSuggested()
    {
        var problem = Problem(combo: false);
        foreach (var charm in problem.Charms.Where(c => c.InstanceId != 1)) charm.Immovable = true;
        var advice = DiscardAdvisor.Rank(problem, PlacementSolver.Solve(problem));
        Assert.DoesNotContain(advice, a => !a.IsTablet);
    }

    /// <summary>
    /// 신비 각인 판의 신비는 단계 값을 칸 점수로 세므로 단계가 내려가도 막지 않는다. 그래도 콤보 능력치
    /// (<c>COMBOBONUSDAMAGE</c>) 몫은 점수에 없으니, 그 몫을 잃는 제거는 다른 콤보처럼 이득으로 단정하지 않는다.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RemovingAMysticArtifactIsHeldBackOnlyWhenItLosesTheComboStatShare(bool comboBonus)
    {
        var problem = Problem();
        problem.ComboEngraving = new ComboEngravingRule { Category = "TEST", Query = "O MUL/2" };
        if (comboBonus) problem.ComboBonus = new ComboStatBonus { ComboBonusDamage = 7 };

        var advice = DiscardAdvisor.Rank(problem, PlacementSolver.Solve(problem));

        Assert.Equal(!comboBonus, advice.Any(a => !a.IsTablet));
    }

    /// <summary>
    /// 취소되면 절반짜리 목록이 아니라 아무것도 돌아오지 않는다. 돌려주면 그것을 캐시하거나
    /// 화면에 올릴 자리가 생기는데, 중간까지 본 후보 목록은 "이만큼이 전부"라는 뜻이 아니다.
    /// </summary>
    [Fact]
    public void ACancelledSearchDoesNotPublishPartialAdvice()
    {
        var problem = Problem();
        var baseline = PlacementSolver.Solve(problem);
        Assert.Throws<OperationCanceledException>(
            () => DiscardAdvisor.Rank(problem, baseline, cancellation: new CancellationToken(true)));
    }

    [Fact]
    public void RecommendationOffAndUnverifiedSnapshotsDoNotProduceRemovalAdvice()
    {
        var problem = Problem();
        var inventory = new SephPlanner.Core.Runtime.InventoryState { Width = 5, Height = 1, Storage = 5 };
        foreach (var charm in problem.Charms)
            inventory.Items.Add(new SephPlanner.Core.Runtime.PlacedItem
            {
                DefinitionId = charm.Definition.EntityId,
                InstanceId = charm.InstanceId,
                Position = problem.CurrentCharms[charm.InstanceId],
                IsActive = true,
            });
        inventory.Tablets.Add(new SephPlanner.Core.Runtime.PlacedTablet
        {
            DefinitionId = 4,
            InstanceId = 4,
            Position = new GridPos(4, 0),
            IsApplied = true,
        });
        var snapshot = new SephPlanner.Core.Runtime.GameSnapshot { Inventory = inventory };
        var catalog = new Catalog(problem.Tablets.Select(t => t.Definition), problem.Charms.Select(c => c.Definition));
        var plan = PlanBuilder.Build(snapshot, catalog, new PlanPreferences { Recommendations = false })!;
        Assert.Equal(AdviceStatus.NotRequested, plan.AdviceStatus);
        Assert.Empty(plan.Discards);
        Assert.Equal(4, plan.CreateApplyCommand().Targets.Count);
        var preferences = new PlanPreferences
        {
            CharmValues = new CharmValueBook(new CharmValueFile
            {
                Charms = { new CharmValueEntry { EntityId = 1, Id = "자물쇠", Base = 20, PerLevel = 0 } },
            }),
        };
        plan = PlanBuilder.Build(snapshot, catalog, preferences)!;

        // 조언이 실제로 돈 것은 상태로 확인한다. 목록 자체는 비어 있는 것이 맞다 - 이 판에서
        // 석판 빼기는 가방이 빠듯해서만 이득이라, 계획이 보는 "칸 하나 더 열린 판"에서는
        // 자물쇠가 석판을 버리지 않고도 켜진다(LookaheadTests).
        Assert.Equal(AdviceStatus.Ready, plan.AdviceStatus);
        Assert.Empty(plan.Discards);
        Assert.Equal(4, plan.CreateApplyCommand().Targets.Count);
        Assert.Contains(plan.CreateApplyCommand().Targets, t => t.InstanceId == 4);
        inventory.LevelMatrix["0,0"] = 9;
        plan = PlanBuilder.Build(snapshot, catalog)!;
        Assert.False(plan.Verification.Passed);
        Assert.Empty(plan.Discards);
        Assert.Empty(plan.CreateApplyCommand().Targets);
    }

    [Fact]
    public void UnknownComboThresholdsDoNotMakeRemovalLookSafe()
    {
        var problem = Problem();
        problem.Combos = null;
        var baseline = PlacementSolver.Solve(problem);
        Assert.All(DiscardAdvisor.Rank(problem, baseline), a => Assert.True(a.IsTablet));
    }
}
