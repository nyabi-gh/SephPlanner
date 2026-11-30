using SephPlanner.Core.Solver;

namespace SephPlanner.Tests;

/// <summary>
/// 배치를 견주는 순서. 문서(docs/PLACEMENT-OBJECTIVE.md)와 코드가 같다는 것이 사람 눈에만 걸려 있었다.
/// 단계마다 위 단계는 같고 그 단계만 낫고 아래 단계는 전부 못한 둘을 견준다 - 그 단계가 아래를 모두
/// 이겨야 순서가 맞다.
/// </summary>
public class PlacementQualityTests
{
    private const double Step = 0.05;

    /// <summary>단계 이름, 나은 값, 못한 값. <see cref="PlacementQuality.CompareTo"/> 의 순서 그대로다.</summary>
    private static readonly (string Name, double Better, double Worse)[] Tiers =
    {
        ("사용 유지 실패", 0, 1),
        ("고정 실패", 0, 1),
        ("강화 대상 연결", 1, 0),
        ("콤보 우선 만족", 1, 0),
        ("콤보 우선 진행", 1, 0),
        ("활성 보호 실패", 0, 1),
        ("점수", 10, 0),
        ("감점 빈칸", 0, 1),
        ("초과 강화", 0, 1),
        ("자리 유지", 1, 0),
    };

    public static TheoryData<int> TierIndexes()
    {
        var data = new TheoryData<int>();
        for (var tier = 0; tier < Tiers.Length; tier++) data.Add(tier);
        return data;
    }

    [Theory]
    [MemberData(nameof(TierIndexes))]
    public void EachTierOutranksEverythingBelowIt(int tier)
    {
        var winner = new double[Tiers.Length];
        var loser = new double[Tiers.Length];
        for (var index = 0; index < Tiers.Length; index++)
        {
            winner[index] = index < tier ? Tiers[index].Better : index == tier ? Tiers[index].Better : Tiers[index].Worse;
            loser[index] = index < tier ? Tiers[index].Better : index == tier ? Tiers[index].Worse : Tiers[index].Better;
        }

        Assert.True(Quality(winner).CompareTo(Quality(loser)) > 0, Tiers[tier].Name);
        Assert.True(Quality(loser).CompareTo(Quality(winner)) < 0, Tiers[tier].Name);
    }

    [Fact]
    public void ScoresWithinOneStepTieAndFallThroughToTheNextTier()
    {
        var values = new double[Tiers.Length];
        for (var index = 0; index < Tiers.Length; index++) values[index] = Tiers[index].Better;
        var safer = (double[])values.Clone();
        var richer = (double[])values.Clone();
        richer[6] = 10 + Step * 0.9;
        richer[7] = 1;

        Assert.True(Quality(safer).CompareTo(Quality(richer)) > 0);
    }

    [Fact]
    public void PlanBonusSurvivesTheToleranceAndStaysBelowOneCurrentPosition()
    {
        Assert.True(PlacementSolver.PlanBonus > 10 * PlacementQuality.Tolerance);
        Assert.True(PlacementSolver.PlanBonus * 1000 < 1);

        var values = new double[Tiers.Length];
        var planned = (double[])values.Clone();
        planned[9] = PlacementSolver.PlanBonus;
        Assert.True(Quality(planned).CompareTo(Quality(values)) > 0);
    }

    private static PlacementQuality Quality(double[] tier) => new PlacementQuality(
        retentionFailures: (int)tier[0], activationFailures: (int)tier[5], holdFailures: (int)tier[1],
        comboMatches: (int)tier[3], comboProgress: tier[4], supportMatches: (int)tier[2], value: tier[6],
        unsafeEmpty: (int)tier[7], waste: (int)tier[8], familiarity: tier[9], scoreStep: Step);

    /// <summary>양자화는 눈금 수가 정밀도를 넘는 큰 값을 건너뛴다. 넘겨 반올림하면 극값이 무한이 된다.</summary>
    [Fact]
    public void PlacementQualityKeepsExtremeValuesFiniteAndOrdered()
    {
        var low = new PlacementQuality(0, 0, 0, 0, double.MinValue, 0, 0, 0, 0, 0, 0);
        var mid = new PlacementQuality(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        var high = new PlacementQuality(0, 0, 0, 0, double.MaxValue, 0, 0, 0, 0, 0, 0);

        Assert.True(low.CompareTo(mid) < 0);
        Assert.True(mid.CompareTo(high) < 0);
        Assert.True(low.CompareTo(high) < 0);
        Assert.True(high.CompareTo(low) > 0);
        Assert.Equal(0, high.CompareTo(high));
        Assert.Equal(double.MaxValue, high.ComboProgress);
        Assert.Equal(double.MinValue, low.ComboProgress);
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

    /// <summary>
    /// 정렬이 흔들리지 않으려면 비교가 엄격한 약순서여야 한다. 허용 오차 언저리의 값, 눈금 배수, 계획 덤을 섞어 칸마다
    /// 견주고 반대칭과 추이성을 모두 본다. 정수 단계는 거의 고정해, 실수 단계끼리 견주는 일이 잦게 한다.
    /// </summary>
    [Fact]
    public void CompareToIsAStrictWeakOrderOnMixedValues()
    {
        var random = new Random(3);
        var tolerance = PlacementQuality.Tolerance;
        double Near() => random.Next(6) switch
        {
            > 3 => random.Next(3) * tolerance,
            0 => random.Next(3) + (random.Next(7) - 3) * tolerance * 0.5 + (random.NextDouble() - 0.5) * 1e-13,
            1 => random.Next(3) * 0.05 + random.Next(-2, 3) * tolerance * 0.3,
            2 => random.Next(3) + random.Next(3) * PlacementSolver.PlanBonus,
            _ => random.Next(-2, 3),
        };
        foreach (var step in new[] { 0.0, 0.05, 0.0319 })
        {
            var items = Enumerable.Range(0, 60).Select(_ => new PlacementQuality(
                0, 0, 0, 0, Near(), 0, Near(), random.Next(2), 0, Near(), step)).ToList();
            foreach (var a in items)
                foreach (var b in items)
                {
                    var ab = a.CompareTo(b);
                    Assert.Equal(Math.Sign(ab), -Math.Sign(b.CompareTo(a)));
                    foreach (var c in items)
                    {
                        var bc = b.CompareTo(c);
                        var ac = a.CompareTo(c);
                        if (ab == 0 && bc == 0) Assert.Equal(0, ac);
                        if (ab > 0 && bc >= 0) Assert.True(ac > 0);
                        if (ab < 0 && bc <= 0) Assert.True(ac < 0);
                    }
                }
        }
    }
}
