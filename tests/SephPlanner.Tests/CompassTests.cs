using SephPlanner.Core.Model;
using SephPlanner.Core.Solver;
using SephPlanner.Core.Tablets;

namespace SephPlanner.Tests;

/// <summary>
/// 게임 1.1.0 의 나침반. 1.0.33 침과 달리 부모 칸이 여럿이고, 꺼진 나침반은 사슬을 끊으며, 카테고리는
/// 이어진 뿌리 전부의 합집합이다(docs/RESEARCH.md 의 "침은 1.1.0 에서 나침반이 됐다").
/// </summary>
public class CompassTests
{
    private static readonly GridPos Up = new(0, -1);

    private static CharmSlot Root(int id, string category, Rarity rarity = Rarity.Common) => new()
    {
        InstanceId = id,
        Definition = new CharmDefinition
        {
            EntityId = id,
            IsAttackable = true,
            MaxLevel = 4,
            Rarity = rarity,
            Categories = { category },
        },
    };

    private static CharmSlot DamageUp(int id, bool rarityCondition = false) => new()
    {
        InstanceId = id,
        Definition = new CharmDefinition
        {
            EntityId = id,
            MaxLevel = 4,
            Behavior = "Charm_CompassDamageUp",
            DependencyParents = { Up },
            HasDependencyCondition = rarityCondition,
            DependencyMaxRarity = Rarity.Uncommon,
            DependencyBonusByLevel = { 10, 10, 10, 10, 10 },
            DependencyExtraByLevel = { 25, 25, 25, 25, 25 },
        },
    };

    private static CharmSlot Distribute(int id) => new()
    {
        InstanceId = id,
        Definition = new CharmDefinition
        {
            EntityId = id,
            MaxLevel = 4,
            Behavior = "Charm_Compass",
            DependencyParents = { new(-1, 0), new(1, 0) },
        },
    };

    private static CharmSlot Breakthrough(int id) => new()
    {
        InstanceId = id,
        Definition = new CharmDefinition
        {
            EntityId = id,
            MaxLevel = 4,
            Rarity = Rarity.Legend,
            Behavior = "Charm_CompassBreakthrough",
            DependencyParents = { Up },
        },
    };

    private static PlacementProblem Problem(GridSpec grid, params (CharmSlot Charm, GridPos Cell)[] placed)
    {
        var problem = new PlacementProblem { Grid = grid };
        foreach (var (charm, cell) in placed)
        {
            problem.Charms.Add(charm);
            problem.CurrentCharms[charm.InstanceId] = cell;
        }
        return problem;
    }

    private static Arrangement Score(PlacementProblem problem) =>
        PlacementSolver.Score(problem, new List<TabletPlacement>(), problem.CurrentCharms);

    private static Dictionary<GridPos, CharmSlot> ByCell(PlacementProblem problem) =>
        problem.Charms.ToDictionary(charm => problem.CurrentCharms[charm.InstanceId]);

    private static List<string> Categories(PlacementProblem problem, int id, bool withActivity)
    {
        var neighbors = ByCell(problem);
        var categories = new List<string>();
        var charm = problem.Charms.Single(slot => slot.InstanceId == id);
        if (!withActivity)
        {
            ComboCounting.PositionalCategories(charm, problem.CurrentCharms[id], neighbors, categories);
            return categories;
        }

        var occupancy = new GridOccupancy();
        foreach (var cell in problem.CurrentCharms.Values) occupancy.AddItem(cell, true);
        var result = TabletSimulator.Run(new List<TabletPlacement>(), occupancy, problem.Grid, problem.FixedEffects);
        ComboCounting.PositionalCategories(charm, problem.CurrentCharms[id], neighbors, categories,
            new CharmActivity(result, problem.Grid, occupancy));
        return categories;
    }

    private static PlacementProblem Fork() => Problem(new GridSpec(3, 2, 6),
        (Root(1, "EMBER"), new GridPos(0, 0)),
        (Distribute(2), new GridPos(1, 0)),
        (Root(3, "FROST"), new GridPos(2, 0)),
        (DamageUp(4), new GridPos(1, 1)));

    [Fact]
    public void ANeedleUnderTheDistributionCompassBoostsAndInheritsBothRoots()
    {
        var problem = Fork();
        var unit = problem.Charms[0].Worth.At(0);

        var scored = Score(problem);

        Assert.Empty(scored.UnlinkedCharms);
        // 뿌리 둘, 분배의 어림 몫 하나, 두 뿌리에 같은 몫을 주는 침이 둘.
        Assert.Equal(5 * unit, scored.Score, 6);
        Assert.Equal(new[] { "EMBER", "FROST" }, Categories(problem, 4, withActivity: false).OrderBy(c => c));
    }

    [Fact]
    public void AMissingRootLeavesTheOtherBranch()
    {
        var problem = Fork();
        problem.Charms[2].IsAttackable = false;
        var unit = problem.Charms[0].Worth.At(0);

        var scored = Score(problem);

        Assert.Empty(scored.UnlinkedCharms);
        Assert.Equal(4 * unit, scored.Score, 6);
        Assert.Equal(new[] { "EMBER" }, Categories(problem, 4, withActivity: false));
    }

    private static PlacementProblem Chain() => Problem(new GridSpec(1, 3, 3),
        (Root(1, "EMBER"), new GridPos(0, 0)),
        (DamageUp(2), new GridPos(0, 1)),
        (DamageUp(3), new GridPos(0, 2)));

    /// <summary>1.0.33 침은 꺼진 중간 침에서 끊기지 않았다(<see cref="NeedleConnectionTests"/>). 나침반은 끊긴다.</summary>
    [Fact]
    public void ADisabledMiddleCompassCutsTheChainAndItsOwnShare()
    {
        var problem = Chain();
        problem.FixedEffects.Add(new FixedEffectCell { Position = new GridPos(0, 1), Disable = 1 });

        var scored = Score(problem);

        Assert.Contains(2, scored.InactiveCharms);
        Assert.Contains(3, scored.UnlinkedCharms);
        Assert.Equal(problem.Charms[0].Worth.At(0), scored.Score, 6);
        Assert.Empty(Categories(problem, 3, withActivity: true));
        Assert.Empty(Categories(problem, 2, withActivity: true));
    }

    [Fact]
    public void AnActiveChainPassesTheRootUp()
    {
        var problem = Chain();
        var scored = Score(problem);

        Assert.Empty(scored.UnlinkedCharms);
        Assert.Equal(3 * problem.Charms[0].Worth.At(0), scored.Score, 6);
        Assert.Equal(new[] { "EMBER" }, Categories(problem, 3, withActivity: true));
    }

    [Fact]
    public void BreakthroughLiftsTheRarityConditionBelowIt()
    {
        var plain = Problem(new GridSpec(1, 3, 3),
            (Root(1, "EMBER", Rarity.Rare), new GridPos(0, 0)),
            (DamageUp(2), new GridPos(0, 1)),
            (DamageUp(3, rarityCondition: true), new GridPos(0, 2)));
        var lifted = Problem(new GridSpec(1, 3, 3),
            (Root(1, "EMBER", Rarity.Rare), new GridPos(0, 0)),
            (Breakthrough(2), new GridPos(0, 1)),
            (DamageUp(3, rarityCondition: true), new GridPos(0, 2)));

        var root = lifted.Charms[0].Worth.At(0);
        var needle = lifted.Charms[2].Worth.At(0);

        Assert.Equal(1, Compass.Factor(plain, plain.Charms[2], new GridPos(0, 2), 0, ByCell(plain), default), 6);
        // 침은 돌파 없이 받을 몫만 갖고, 돌파가 풀어 준 덤(25/10)은 돌파의 몫이다. 합은 게임과 같다.
        Assert.Equal(1, Compass.Factor(lifted, lifted.Charms[2], new GridPos(0, 2), 0, ByCell(lifted), default), 6);
        Assert.Equal(0, Compass.Factor(lifted, lifted.Charms[1], new GridPos(0, 1), 0, ByCell(lifted), default), 6);
        Assert.Equal(root + needle * (1 + 25.0 / 10), Score(lifted).Score, 6);
    }

    /// <summary>
    /// 아래에 침이 없는 돌파는 게임에서 아무것도 주지 않는다. 값진 뿌리 밑이라고 몫을 주면 쓸모없는 자리를
    /// 차지하러 간다(제보 <c>eebed530</c>).
    /// </summary>
    [Fact]
    public void ABreakthroughWithoutANeedleBelowIsWorthNothing()
    {
        var problem = Problem(new GridSpec(1, 2, 2),
            (Root(1, "EMBER"), new GridPos(0, 0)),
            (Breakthrough(2), new GridPos(0, 1)));

        var scored = Score(problem);

        Assert.Empty(scored.UnlinkedCharms);
        Assert.Equal(problem.Charms[0].Worth.At(0), scored.Score, 6);
    }

    private static PlacementProblem BreakthroughAside()
    {
        var target = Root(1, "EMBER", Rarity.Legend);
        target.Worth = new CharmWorth { Base = 5, PerLevel = 5 };
        target.IsSupportTarget = true;
        var kunai = Root(2, "PRECISION", Rarity.Uncommon);
        kunai.Worth = new CharmWorth { Base = 10, PerLevel = 10 };
        var needle = DamageUp(3, rarityCondition: true);
        needle.Worth = new CharmWorth { Base = 2, PerLevel = 2 };
        return Problem(new GridSpec(2, 3, 6),
            (target, new GridPos(0, 0)),
            (kunai, new GridPos(1, 0)),
            (needle, new GridPos(0, 1)),
            (Breakthrough(4), new GridPos(1, 1)));
    }

    /// <summary>
    /// 지정한 전설 대상 밑에 침이 있고, 돌파는 더 값진 쿠나이 밑에 있다(제보 <c>eebed530</c>). 돌파는 침과
    /// 대상 사이에 들어가야 덤을 푼다. 돌파 하나만 옮기거나 지원과 대상을 짝지어 옮겨서는 닿지 못한다 -
    /// 침을 한 칸 내리며 끼워 넣어야 한다.
    /// </summary>
    [Fact]
    public void ABreakthroughSlidesBetweenTheDesignatedTargetAndItsNeedle()
    {
        var solved = PlacementSolver.Solve(BreakthroughAside());

        var target = solved.CharmPositions[1];
        Assert.Equal(target.Offset(0, 1), solved.CharmPositions[4]);
        Assert.Equal(target.Offset(0, 2), solved.CharmPositions[3]);
        // 침과, 전설 대상의 희귀도 조건을 풀어 주는 돌파.
        Assert.Equal(2, solved.SupportTargetMatches);
    }

    [Fact]
    public void ADisabledCompassKeepsNoWorth()
    {
        var problem = Problem(new GridSpec(1, 2, 2),
            (Root(1, "EMBER"), new GridPos(0, 0)),
            (DamageUp(2), new GridPos(0, 1)));
        problem.FixedEffects.Add(new FixedEffectCell { Position = new GridPos(0, 1), Disable = 1 });

        Assert.Equal(problem.Charms[0].Worth.At(0), Score(problem).Score, 6);
    }

    /// <summary>
    /// 강화 대상 지정은 대상에게 몫을 주는 나침반만 센다. 분배·돌파는 몫이 없어(게임 <c>OnRequestCharmDamageBonus</c>
    /// 가 0) 지정 대상 옆에 붙여도 얻는 것이 없다 - 세면 점수를 깎아서라도 거기 붙인다. 아래 침의 희귀도 조건을
    /// 풀어 주는 돌파만 예외다(<c>BreakthroughAdversarialTests</c>).
    /// </summary>
    [Fact]
    public void OnlyCompassesWithTheirOwnBonusMeetADesignatedTarget()
    {
        var target = Root(1, "EMBER");
        target.IsSupportTarget = true;
        var alone = Score(Problem(new GridSpec(1, 2, 2),
            (target, new GridPos(0, 0)),
            (Breakthrough(2), new GridPos(0, 1))));
        var damage = Score(Problem(new GridSpec(1, 2, 2),
            (target, new GridPos(0, 0)),
            (DamageUp(3), new GridPos(0, 1))));

        Assert.Equal(0, alone.SupportTargetMatches);
        Assert.Empty(alone.UnmatchedSupportCharms);
        Assert.Equal(1, damage.SupportTargetMatches);
    }

    /// <summary>
    /// 지금 자리 몫은 게임이 매긴 카테고리로 뺀다. 나침반이 꺼져 있어 게임이 아무것도 세지 않았는데
    /// 우리 셈으로 빼면 바탕 개수가 하나 모자라진다.
    /// </summary>
    [Fact]
    public void BaseCountsSubtractTheCategoriesTheGameReported()
    {
        var problem = Chain();
        problem.Charms[2].ObservedCategories = new List<string>();
        problem.Charms[1].ObservedCategories = new List<string> { "EMBER" };
        problem.ComboCounts = new Dictionary<string, int> { ["EMBER"] = 2 };

        Assert.Equal(1, ComboCounting.CountFor(problem, problem.Charms[2], "EMBER", null));
    }

    /// <summary>
    /// 무기가 안 맞아 꺼진 뿌리도 카테고리는 넘긴다. 게임 <c>WalkToRoots</c> 는 뿌리의 활성을 보지 않는다 - 검을 든 채
    /// 단검 전용 아티팩트 아래 침을 두면 게임은 그 카테고리를 센다. 피해 보너스는 꺼진 뿌리에 주지 않는다.
    /// </summary>
    [Fact]
    public void AWeaponDormantRootStillLendsItsCategoryButNoDamage()
    {
        var problem = Fork();
        problem.Charms[0].IsDormant = true;
        problem.Charms[2].IsAttackable = false;

        Assert.Equal(new[] { "EMBER" }, Categories(problem, 4, withActivity: true));
        Assert.Contains(4, Score(problem).UnlinkedCharms);
    }

    /// <summary>
    /// 하얀 종이는 옆의 꺼진 나침반에서 카테고리를 받지 못한다. 게임 나침반은 꺼지면 <c>assignedCategory</c> 를 비운다.
    /// </summary>
    [Fact]
    public void APaperGetsNothingFromASwitchedOffCompass()
    {
        var paper = new CharmSlot
        {
            InstanceId = 5,
            Definition = new CharmDefinition { EntityId = 5, MaxLevel = 4, Behavior = "Charm_WhitePaper", PaperMatch = 2 },
        };
        var problem = Problem(new GridSpec(3, 2, 6),
            (Root(1, "EMBER"), new GridPos(0, 0)),
            (DamageUp(4), new GridPos(0, 1)),
            (paper, new GridPos(1, 1)),
            (Root(6, "EMBER"), new GridPos(2, 1)));

        Assert.Equal(new[] { "EMBER" }, Categories(problem, 5, withActivity: true));

        problem.FixedEffects.Add(new FixedEffectCell { Position = new GridPos(0, 1), Disable = 1 });
        Assert.Empty(Categories(problem, 5, withActivity: true));
    }

    /// <summary>
    /// 꺼진 나침반은 지정 콤보도 채우지 못한다. 채점·배정·설명이 활성을 보지 않으면 꺼지는 자리를 콤보 자리로 고른다.
    /// </summary>
    [Fact]
    public void ASwitchedOffCompassDoesNotFillAPriorityCombo()
    {
        var problem = Problem(new GridSpec(1, 2, 2),
            (Root(1, "EMBER"), new GridPos(0, 0)),
            (DamageUp(4), new GridPos(0, 1)));
        problem.PriorityCategories.Add("EMBER");
        Assert.Equal(1, Score(problem).PriorityComboMatches);

        problem.FixedEffects.Add(new FixedEffectCell { Position = new GridPos(0, 1), Disable = 1 });
        var switchedOff = Score(problem);
        Assert.Equal(0, switchedOff.PriorityComboMatches);
        Assert.Contains(4, switchedOff.UnmatchedComboCharms);
    }

    /// <summary>
    /// 지정 콤보 진행도도 켜진 나침반 옆의 꺼진 나침반을 콤보 수에 넣지 않는다. 넣으면 다음 단계까지 남은 수를
    /// 하나 적게 보고 단계를 채우는 자리를 덜 쳐준다.
    /// </summary>
    [Fact]
    public void ASwitchedOffNeighborDoesNotRaiseThePriorityComboProgress()
    {
        var combo = new ComboDefinition { Id = "EMBER", Thresholds = { 3, 5 } };
        var problem = Problem(new GridSpec(2, 2, 4),
            (Root(1, "EMBER"), new GridPos(0, 0)),
            (Root(2, "EMBER"), new GridPos(1, 0)),
            (DamageUp(4), new GridPos(0, 1)),
            (DamageUp(5), new GridPos(1, 1)));
        problem.PriorityCategories.Add("EMBER");
        problem.Combos = id => id == "EMBER" ? combo : null;
        problem.FixedEffects.Add(new FixedEffectCell { Position = new GridPos(1, 1), Disable = 1 });
        // 게임은 꺼진 나침반을 세지 않고 그 카테고리를 비워 보낸다.
        problem.ComboCounts = new Dictionary<string, int> { ["EMBER"] = 3 };
        problem.Charms[2].ObservedCategories = new List<string> { "EMBER" };
        problem.Charms[3].ObservedCategories = new List<string>();

        var withoutNeighbors = ComboCounting.CountFor(problem, problem.Charms[2], "EMBER", null);
        Assert.Equal(problem.ComboStep(combo, withoutNeighbors, out _, out _), Score(problem).PriorityComboProgress, 9);
    }
}
