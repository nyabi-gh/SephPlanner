using SephPlanner.Core.Solver;

namespace SephPlanner.Tests;

/// <summary>
/// 배정기가 정말 최적해를 내는지.
///
/// <b>왜 따로 세우는가.</b> 이 프로젝트에서 "최적"이라고 말할 수 있는 자리는 여기 하나다 -
/// 석판이 정해지면 아티팩트 배치는 배정 문제라 정확히 풀린다는 것이 <see cref="PlacementSolver"/>
/// 의 근거이고, 화면에 뜨는 모든 점수와 추천이 그 위에 얹혀 있다. 그런데 배정이 미묘하게
/// 어긋나면 <b>아무 테스트도 실패하지 않은 채</b> 추천만 조용히 나빠진다. 솔버를 통한 간접
/// 확인으로는 잡히지 않는 종류의 회귀다.
///
/// 그래서 무차별 대입으로 구한 최적해와 직접 견준다. 비용에 <b>음수와 소수</b>를 섞는 것은
/// 실제로 그런 값이 들어오기 때문이다 - 솔버는 점수를 뒤집어 넣으므로 비용이 대부분 음수다.
/// </summary>
public class HungarianAssignmentTests
{
    [Fact]
    public void TheAssignmentMatchesBruteForceOnRandomMatrices()
    {
        var random = new Random(20260903);

        for (var trial = 0; trial < 2000; trial++)
        {
            var columns = random.Next(1, 7);
            var rows = random.Next(1, columns + 1);
            var cost = new double[rows, columns];
            for (var row = 0; row < rows; row++)
            {
                for (var column = 0; column < columns; column++)
                    cost[row, column] = random.Next(-50, 51) + (random.Next(0, 2) == 0 ? 0.0 : 0.5);
            }

            var assignment = HungarianAssignment.Solve(cost, out var total);

            Assert.Equal(rows, assignment.Length);

            // 행은 모두 배정돼야 하고 열은 겹치면 안 된다. 그리고 돌려준 합이 실제 배정의 합이어야 한다.
            var taken = new HashSet<int>();
            var recomputed = 0.0;
            for (var row = 0; row < rows; row++)
            {
                Assert.InRange(assignment[row], 0, columns - 1);
                Assert.True(taken.Add(assignment[row]), $"열 {assignment[row]} 이 두 번 배정됐다.");
                recomputed += cost[row, assignment[row]];
            }

            Assert.Equal(recomputed, total, 9);
            Assert.Equal(BestPossible(cost, rows, columns), total, 9);
        }
    }

    /// <summary>한 칸짜리부터 정사각까지, 손으로 답을 아는 모양들.</summary>
    [Fact]
    public void SmallShapesAreSolvedExactly()
    {
        Assert.Equal(-3, Total(new[,] { { -3.0 } }));

        // 정사각. 대각선(1+1)보다 반대 대각선(0+0)이 싸다.
        Assert.Equal(0, Total(new[,] { { 1.0, 0.0 }, { 0.0, 1.0 } }));

        // 행보다 열이 많다. 남는 열은 버리고 싼 둘을 고른다.
        Assert.Equal(-9, Total(new[,] { { -4.0, -1.0, 0.0 }, { -1.0, -5.0, 0.0 } }));

        // 값이 전부 같으면 어느 배정이든 합이 같아야 한다.
        Assert.Equal(6, Total(new[,] { { 2.0, 2.0, 2.0 }, { 2.0, 2.0, 2.0 }, { 2.0, 2.0, 2.0 } }));
    }

    /// <summary>행이 열보다 많으면 배정 자체가 성립하지 않는다. 조용히 잘라내면 안 된다.</summary>
    [Fact]
    public void MoreRowsThanColumnsIsRejected()
    {
        Assert.Throws<ArgumentException>(
            () => HungarianAssignment.Solve(new[,] { { 1.0 }, { 2.0 } }, out _));
    }

    private static double Total(double[,] cost)
    {
        HungarianAssignment.Solve(cost, out var total);
        return total;
    }

    private static double BestPossible(double[,] cost, int rows, int columns) =>
        Search(cost, rows, columns, 0, new bool[columns]);

    private static double Search(double[,] cost, int rows, int columns, int row, bool[] taken)
    {
        if (row == rows) return 0;

        var best = double.MaxValue;
        for (var column = 0; column < columns; column++)
        {
            if (taken[column]) continue;

            taken[column] = true;
            var rest = Search(cost, rows, columns, row + 1, taken);
            taken[column] = false;

            if (cost[row, column] + rest < best) best = cost[row, column] + rest;
        }
        return best;
    }

    [Fact]
    public void HungarianAssignmentRejectsNaNAndInfinityInsteadOfAnsweringWithThem()
    {
        var nan = new double[,] { { double.NaN, 1.0 }, { 2.0, 3.0 } };
        Assert.Throws<InvalidOperationException>(() => HungarianAssignment.Solve(nan, out _));

        var posInf = new double[,] { { double.PositiveInfinity, 1.0 }, { 2.0, 3.0 } };
        Assert.Throws<InvalidOperationException>(() => HungarianAssignment.Solve(posInf, out _));

        var negInf = new double[,] { { double.NegativeInfinity, 1.0 }, { 2.0, 3.0 } };
        Assert.Throws<InvalidOperationException>(() => HungarianAssignment.Solve(negInf, out _));
    }

    /// <summary>입력은 유한해도 전위가 넘칠 만큼 크면, 멈추지 않고 최적 배정을 내거나 거절해야 한다.</summary>
    [Theory]
    [InlineData(1e308)]
    [InlineData(1.7e308)]
    public void HungarianAssignmentWithHugeFiniteCostsEndsWithTheBestAssignmentOrRejects(double big)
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
            AssertBest(cost, assignment);
        }
    }

    /// <summary>
    /// 전위가 넘친 채 delta 는 유한하게 골라져 예외 없이 최적이 아닌 배정(0, 2, 1 - 합 약 0)을 내던 행렬이다.
    /// 최적은 (2, 0, 1) 로 합이 -7e307 이다.
    /// </summary>
    [Fact]
    public void AnOverflowThatNoChosenDeltaShowsIsStillRejected()
    {
        var cost = new[,] { { 1, -1e308, 1e308 }, { 0, 0, 1.7e308 }, { 1e308, -1.7e308, 1e308 } };

        int[] assignment;
        try { assignment = HungarianAssignment.Solve(cost, out _); }
        catch (InvalidOperationException) { return; }
        AssertBest(cost, assignment);
    }

    /// <summary>합이 넘치지 않게 줄여서 완전 탐색과 견준다.</summary>
    private static void AssertBest(double[,] cost, int[] assignment)
    {
        var rows = cost.GetLength(0);
        var columns = cost.GetLength(1);
        var scaled = new double[rows, columns];
        for (var row = 0; row < rows; row++)
            for (var column = 0; column < columns; column++)
                scaled[row, column] = cost[row, column] / 1e300;
        var total = 0.0;
        for (var row = 0; row < rows; row++) total += scaled[row, assignment[row]];
        Assert.Equal(BestPossible(scaled, rows, columns), total, 6);
    }

    /// <summary>
    /// 배정기는 스레드마다 버퍼를 하나 두고 돌려 쓴다. 크기가 오르내리며 잇달아 풀어도, 작업자 스레드가 나눠 풀어도,
    /// 예외로 끊긴 뒤에도 새 스레드에서 처음 푼 답과 같아야 한다.
    /// </summary>
    [Fact]
    public void ReusingTheThreadBufferGivesTheSameAnswersAsAFreshThread()
    {
        var random = new Random(11);
        var cases = new List<(AssignmentCost[,] Cost, int Rows, int Columns)>();
        for (var i = 0; i < 600; i++)
        {
            var rows = 1 + random.Next(i % 7 == 0 ? 40 : 9);
            var columns = rows + random.Next(i % 5 == 0 ? 30 : 6);
            var pad = random.Next(3);
            var cost = new AssignmentCost[rows + pad, columns + pad];
            for (var row = 0; row < rows + pad; row++)
                for (var column = 0; column < columns + pad; column++)
                    cost[row, column] = new AssignmentCost(random.Next(3) == 0 ? -random.Next(3) * 100 : 0, -random.Next(0, 40) * 0.25,
                        random.Next(-1, 1), random.Next(3), -random.Next(2));
            cases.Add((cost, rows, columns));
        }

        var fresh = new int[cases.Count][];
        for (var i = 0; i < cases.Count; i++)
        {
            var index = i;
            var thread = new Thread(() => fresh[index] = HungarianAssignment.Solve(cases[index].Cost, cases[index].Rows, cases[index].Columns));
            thread.Start();
            thread.Join();
        }

        for (var i = 0; i < cases.Count; i++)
            Assert.Equal(fresh[i], HungarianAssignment.Solve(cases[i].Cost, cases[i].Rows, cases[i].Columns));
        var bad = new AssignmentCost[3, 3];
        bad[1, 1] = new AssignmentCost(0, double.NaN);
        Assert.Throws<InvalidOperationException>(() => HungarianAssignment.Solve(bad, 3, 3));
        for (var i = 0; i < 100; i++)
            Assert.Equal(fresh[i], HungarianAssignment.Solve(cases[i].Cost, cases[i].Rows, cases[i].Columns));

        var parallel = new int[cases.Count][];
        Parallel.For(0, cases.Count, new ParallelOptions { MaxDegreeOfParallelism = 8 },
            i => parallel[i] = HungarianAssignment.Solve(cases[i].Cost, cases[i].Rows, cases[i].Columns));
        for (var i = 0; i < cases.Count; i++) Assert.Equal(fresh[i], parallel[i]);
    }
}
