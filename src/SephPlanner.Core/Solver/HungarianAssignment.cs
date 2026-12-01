using System;

namespace SephPlanner.Core.Solver
{
    /// <summary>
    /// 행 수가 열 수 이하인 비용 행렬의 최적 배정. 헝가리안 알고리즘의 전위 기반 구현이다.
    ///
    /// 석판 배치가 정해지면 칸마다 레벨이 확정되므로, 어떤 아티팩트를 어느 칸에 둘지는
    /// 조합 탐색이 아니라 배정 문제가 된다. 그래서 이 부분만은 최적해를 항상 얻을 수 있다.
    /// </summary>
    public static class HungarianAssignment
    {
        /// <summary>정수 우선 비용을 먼저 최소화하고, 동률에서만 원래 비용을 비교한다.</summary>
        public static int[] SolvePrioritized(double[,] cost, int[,] priority)
        {
            var rows = cost.GetLength(0);
            var columns = cost.GetLength(1);
            if (priority.GetLength(0) != rows || priority.GetLength(1) != columns)
                throw new ArgumentException("우선 비용 행렬의 크기가 다릅니다.", nameof(priority));
            var combined = new AssignmentCost[rows, columns];
            for (var row = 0; row < rows; row++)
                for (var column = 0; column < columns; column++)
                    combined[row, column] = new AssignmentCost(priority[row, column], cost[row, column]);
            return Solve(combined, rows, columns);
        }

        private static readonly AssignmentCost Infinity = new AssignmentCost(double.PositiveInfinity, 0);

        /// <summary>
        /// <paramref name="cost"/>는 [행, 열] 비용이며 행 수가 열 수보다 많으면 안 된다.
        /// 반환값은 행마다 배정된 열 번호, 배정이 없으면 -1.
        /// </summary>
        public static int[] Solve(double[,] cost, out double totalCost)
        {
            var combined = new AssignmentCost[cost.GetLength(0), cost.GetLength(1)];
            for (var row = 0; row < cost.GetLength(0); row++)
                for (var column = 0; column < cost.GetLength(1); column++)
                    combined[row, column] = new AssignmentCost(0, cost[row, column]);
            var assignment = Solve(combined, cost.GetLength(0), cost.GetLength(1));
            totalCost = 0;
            for (var row = 0; row < assignment.Length; row++)
                if (assignment[row] >= 0) totalCost += cost[row, assignment[row]];
            return assignment;
        }

        [ThreadStatic] private static Scratch? _scratch;

        private sealed class Scratch
        {
            public AssignmentCost[] RowPotential = Array.Empty<AssignmentCost>();
            public AssignmentCost[] ColumnPotential = Array.Empty<AssignmentCost>();
            public int[] ColumnMatch = Array.Empty<int>();
            public int[] Path = Array.Empty<int>();
            public AssignmentCost[] Minimum = Array.Empty<AssignmentCost>();
            public bool[] Used = Array.Empty<bool>();

            public void Ensure(int rows, int columns)
            {
                if (RowPotential.Length <= rows) RowPotential = new AssignmentCost[rows + 1];
                if (ColumnPotential.Length <= columns)
                {
                    ColumnPotential = new AssignmentCost[columns + 1];
                    ColumnMatch = new int[columns + 1];
                    Path = new int[columns + 1];
                    Minimum = new AssignmentCost[columns + 1];
                    Used = new bool[columns + 1];
                }
                Array.Clear(RowPotential, 0, rows + 1);
                Array.Clear(ColumnPotential, 0, columns + 1);
                Array.Clear(ColumnMatch, 0, columns + 1);
                Array.Clear(Path, 0, columns + 1);
            }
        }

        /// <summary>
        /// <paramref name="cost"/> 의 왼쪽 위 <paramref name="rows"/> × <paramref name="columns"/> 만 읽는다.
        /// 배정마다 행렬을 새로 짓지 않고 큰 것 하나를 돌려 쓰기 위해서다.
        /// </summary>
        internal static int[] Solve(AssignmentCost[,] cost, int rows, int columns)
        {
            if (rows > columns) throw new ArgumentException("행 수가 열 수보다 많습니다.", nameof(cost));

            // 유한성 검사는 최내곽이 아니라 입력에서 한 번, 열을 고를 때마다 한 번, 끝에서 전위에 한 번 한다. 게임의 Mono 에서는
            // 최내곽의 검사만으로 배정이 1.35배 느렸다. 유한한 입력에서도 아주 큰 값이면 전위가 넘칠 수 있고, 넘친 값이 고른
            // delta 에 드러나지 않은 채 틀린 배정을 낼 수 있다(앞 단계의 비교가 뒤 단계의 NaN 을 가린다). 전위는 유한한 delta
            // 로만 바뀌므로 한 번 넘치면 끝까지 유한하지 않게 남아, 끝에서 보면 놓치지 않는다.
            for (var row = 0; row < rows; row++)
                for (var column = 0; column < columns; column++)
                    if (cost[row, column].HasNonFinite)
                        throw new InvalidOperationException("배정 비용에 유한하지 않은 값이 포함되어 계산을 계속할 수 없습니다.");

            var scratch = _scratch ??= new Scratch();
            scratch.Ensure(rows, columns);
            var rowPotential = scratch.RowPotential;
            var columnPotential = scratch.ColumnPotential;
            var columnMatch = scratch.ColumnMatch;
            var path = scratch.Path;
            var minimum = scratch.Minimum;
            var used = scratch.Used;

            for (var row = 1; row <= rows; row++)
            {
                columnMatch[0] = row;
                var current = 0;
                Array.Clear(used, 0, columns + 1);
                for (var i = 0; i <= columns; i++) minimum[i] = Infinity;

                do
                {
                    used[current] = true;
                    var matchedRow = columnMatch[current];
                    var delta = Infinity;
                    var next = 0;

                    for (var column = 1; column <= columns; column++)
                    {
                        if (used[column]) continue;

                        var reduced = cost[matchedRow - 1, column - 1]
                                      - rowPotential[matchedRow] - columnPotential[column];
                        if (reduced.CompareTo(minimum[column]) < 0)
                        {
                            minimum[column] = reduced;
                            path[column] = current;
                        }
                        if (minimum[column].CompareTo(delta) < 0)
                        {
                            delta = minimum[column];
                            next = column;
                        }
                    }

                    if (next == 0 || delta.HasNonFinite)
                        throw new InvalidOperationException("배정 경로를 찾을 수 없습니다. 비용 행렬에 유한하지 않은 값이 있는지 확인하세요.");

                    for (var column = 0; column <= columns; column++)
                    {
                        if (used[column])
                        {
                            rowPotential[columnMatch[column]] += delta;
                            columnPotential[column] -= delta;
                        }
                        else
                        {
                            minimum[column] -= delta;
                        }
                    }
                    current = next;
                }
                while (columnMatch[current] != 0);

                do
                {
                    var previous = path[current];
                    columnMatch[current] = columnMatch[previous];
                    current = previous;
                }
                while (current != 0);
            }

            for (var row = 1; row <= rows; row++)
                if (rowPotential[row].HasNonFinite) throw Overflowed();
            for (var column = 1; column <= columns; column++)
                if (columnPotential[column].HasNonFinite) throw Overflowed();

            var assignment = new int[rows];
            for (var i = 0; i < rows; i++) assignment[i] = -1;

            for (var column = 1; column <= columns; column++)
            {
                var row = columnMatch[column];
                if (row == 0) continue;
                assignment[row - 1] = column - 1;
            }
            return assignment;
        }

        private static InvalidOperationException Overflowed() =>
            new InvalidOperationException("배정 비용이 너무 커서 계산 중에 값이 넘쳤습니다. 계산을 계속할 수 없습니다.");
    }
}
