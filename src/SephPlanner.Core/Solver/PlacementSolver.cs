using System;
using System.Collections.Generic;
using System.Linq;
using SephPlanner.Core.Charms;
using SephPlanner.Core.Model;
using SephPlanner.Core.Tablets;

namespace SephPlanner.Core.Solver
{
    /// <summary>석판 후보 탐색과 조건부 아티팩트 배정을 공통 우선순위로 비교한다.</summary>
    public static class PlacementSolver
    {
        /// <summary>
        /// 직전 계획과 같은 자리에 주는 몫. 지금 자리 한 수(1)보다 한참 작아 동률일 때만 가르고,
        /// <see cref="PlacementQuality.Tolerance"/>보다는 커야 비교가 이 몫을 지우지 않는다.
        /// </summary>
        internal const double PlanBonus = 2e-8;

        /// <param name="layouts">
        /// 빔 탐색을 받아 올 자리. <see cref="ImproveTablets"/>가 private 이라 밖에서는 이 순서를
        /// 다시 엮을 수 없어 여기서 받는다.
        /// </param>
        public static Arrangement Solve(
            PlacementProblem problem, SolverOptions? options = null, LayoutCache? layouts = null)
        {
            options ??= new SolverOptions();
            var candidates = layouts is null ? SearchLayouts(problem, options) : layouts.Of(problem, options);
            var evaluated = new List<(List<TabletPlacement> Layout, Arrangement Result)>();
            var best = ImproveTablets(problem, Choose(problem, candidates, options, null, evaluated), evaluated, options);
            var cells = Cells(problem);
            var sided = ImproveEmptySides(problem, cells, evaluated, best, options);
            // 빈칸 시도는 다듬지 않은 배정이라 같은 점수에서도 지금 자리를 덜 지킨다(제보 008cffa4).
            if (!ReferenceEquals(sided, best)) sided = PolishFrom(problem, cells, sided, options);
            // 지정 대상 맞추기도 자리를 맞바꾸기만 하고 다듬지 않는다.
            var improved = PriorityPlacement.Improve(problem, sided, options);
            return ReferenceEquals(improved, sided) ? sided : PolishFrom(problem, cells, improved, options);
        }

        private static Arrangement PolishFrom(
            PlacementProblem problem, List<GridPos> cells, Arrangement arrangement, SolverOptions options)
        {
            if (options.PolishPasses <= 0) return arrangement;
            options.Cancellation.ThrowIfCancellationRequested();
            var polished = Evaluate(problem, cells, arrangement.Tablets, options, polish: true, seed: arrangement.CharmPositions);
            return PriorityPlacement.Compare(polished, arrangement) > 0 ? polished : arrangement;
        }

        internal static void CaptureProtectedActivation(PlacementProblem problem)
        {
            if (problem.InheritsActivationBaseline) return;
            problem.ProtectedActive.Clear();
            if (problem.CurrentCharms.Count != problem.Charms.Count ||
                !problem.Charms.All(charm => problem.CurrentCharms.ContainsKey(charm.InstanceId))) return;
            var layout = problem.Tablets.Count == 0 ? new List<TabletPlacement>() : Layout(problem, problem.CurrentTablets);
            if (layout is null) return;
            var current = Score(problem, layout, problem.CurrentCharms);
            foreach (var charm in problem.Charms)
                if (!charm.Retained && Preserve(charm) && !current.InactiveCharms.Contains(charm.InstanceId) &&
                    !current.UnlinkedCharms.Contains(charm.InstanceId)) problem.ProtectedActive.Add(charm.InstanceId);
        }

        private static Arrangement ImproveTablets(
            PlacementProblem problem, Arrangement best,
            List<(List<TabletPlacement> Layout, Arrangement Result)> evaluated, SolverOptions options)
        {
            if (best.UnplacedTablets > 0 || problem.Tablets.Count == 0 || options.TabletRefinementTrials <= 0) return best;
            var cells = Cells(problem);
            var model = BuildEstimateModel(problem);
            var remaining = options.TabletRefinementTrials;
            for (var pass = 0; pass < options.PolishPasses && remaining > 0; pass++)
            {
                options.Cancellation.ThrowIfCancellationRequested();
                var candidates = new List<(List<TabletPlacement> Layout, PlacementQuality Quality)>();
                for (var index = 0; index < problem.Tablets.Count; index++)
                {
                    var slot = problem.Tablets[index];
                    var origin = best.Tablets[index];
                    var rotations = DistinctRotations(slot, CurrentRotation(problem, slot));
                    foreach (var cell in cells)
                    {
                        options.Cancellation.ThrowIfCancellationRequested();
                        foreach (var rotation in rotations)
                        {
                            if (cell == origin.Position && rotation == origin.Rotation) continue;
                            var trial = new List<TabletPlacement>(best.Tablets);
                            var other = trial.FindIndex(tablet => tablet.Position == cell);
                            if (other >= 0 && other != index)
                                trial[other] = problem.Tablets[other].At(origin.Position, trial[other].Rotation);
                            trial[index] = slot.At(cell, rotation);
                            candidates.Add((trial, Estimate(problem, cells, trial, model)));
                        }
                    }
                }
                var allowance = Math.Max(1, remaining / (options.PolishPasses - pass));
                var layouts = candidates.OrderByDescending(candidate => candidate.Quality)
                    .Take(allowance).Select(candidate => candidate.Layout).ToList();
                if (layouts.Count == 0) break;
                remaining -= layouts.Count;
                var improved = RefineLayouts(problem, layouts, best.CharmPositions, options, evaluated);
                if (PriorityPlacement.Compare(improved, best) <= 0) break;
                best = improved;
            }
            return best;
        }

        /// <summary>
        /// 채점할 석판 후보를 만든다. 같은 석판 구성의 조언들은 <see cref="LayoutCache"/>로 공유한다.
        /// </summary>
        public static List<List<TabletPlacement>> SearchLayouts(
            PlacementProblem problem, SolverOptions? options = null)
        {
            options ??= new SolverOptions();
            return WithCurrentAndPlanned(problem, SearchBeam(problem, options));
        }

        /// <summary>
        /// 빔이 찾아낸 것만. <b>캐시에 들어가는 것은 여기까지다.</b>
        ///
        /// 돌려주는 배치들은 석판 수가 서로 같다 - 한 석판을 놓는 단계마다 빔을 통째로 갈아
        /// 끼우므로, 놓을 자리가 모자라 도중에 멈추면 남은 것은 전부 같은 수까지만 놓은 배치다.
        /// <see cref="WithCurrentAndPlanned"/>가 완전한 배치만 고르는 근거다.
        /// </summary>
        /// <param name="progress">
        /// 앞서 취소된 같은 열쇠의 탐색이 마친 단계. 거기서 잇고, 이번에도 취소되면 마친 단계까지 남긴다.
        /// </param>
        /// <param name="tablets">이만큼 놓고 멈춘다. 중간 단계를 만들어 보는 시험만 넘긴다.</param>
        internal static List<List<TabletPlacement>> SearchBeam(
            PlacementProblem problem, SolverOptions options, BeamProgress? progress = null, int tablets = int.MaxValue)
        {
            CaptureProtectedActivation(problem);

            var cells = Cells(problem);
            var model = BuildEstimateModel(problem);
            return SearchTabletLayouts(problem, cells, options, model, progress ?? new BeamProgress(), tablets)
                .Take(options.ExactCandidates)
                .ToList();
        }

        /// <summary>
        /// 빔의 후보에 지금 배치와 직전 계획의 배치를 얹는다. 그 둘은 폴링마다 달라지므로
        /// 캐시에 담지 않고 부를 때마다 이 판에서 다시 짓는다.
        /// </summary>
        internal static List<List<TabletPlacement>> WithCurrentAndPlanned(
            PlacementProblem problem, List<List<TabletPlacement>> beam)
        {
            // 놓을 자리가 모자라면 탐색이 석판 일부를 뺀 배치를 내놓는다. 그런 배치를 그대로
            // 채점하면 존재하는 석판을 무시한 점수를 최적이라고 말하게 되므로, 완전한 배치가
            // 하나라도 있으면 불완전한 것은 버린다.
            var candidates = new List<List<TabletPlacement>>(beam.Count + 2);
            foreach (var layout in beam)
                if (layout.Count == problem.Tablets.Count) candidates.Add(layout);

            // 탐색이 현재 배치를 후보에서 떨어뜨리면, 이미 최적인 배치를 두고도 옮기라고 하게 된다.
            var asIs = Layout(problem, problem.CurrentTablets);
            if (asIs != null) candidates.Insert(0, asIs);

            // 직전 제안의 배치도 마찬가지다. 빔이 떨어뜨리면 같은 점수의 다른 배치로 갈아타
            // 따라가던 계획이 통째로 다시 쓰인다.
            var asPlanned = PlannedLayout(problem);
            if (asPlanned != null) candidates.Insert(0, asPlanned);

            // 완전한 배치가 아예 없으면(석판이 열린 칸보다 많은 극단) 놓을 수 있는 만큼이라도
            // 평가하되, Describe 가 빠진 수를 UnplacedTablets 로 남겨 호출자가 알 수 있게 한다.
            if (candidates.Count == 0) candidates.AddRange(beam);

            return candidates;
        }

        /// <summary>
        /// 주어진 배치 후보들을 정확히 채점해 가장 좋은 것을 고른다. 석판이 고정되면 아티팩트
        /// 배치는 배정 문제라 여기서 헝가리안으로 정확히 풀린다.
        ///
        /// 다만 배정 비용이 이웃에 기대는 아티팩트(하얀 종이, 조화의 수정, 북향의 침, 거대한
        /// 망원경, 헌신의 휘장)에서는 그 "정확히"가 깨진다 - 비용이 직전 반복의 배정을 보고
        /// 매겨지기 때문이다. 그래서 이긴 배치 하나만 마지막에 <see cref="Polish"/>로 다듬는다.
        /// </summary>
        public static Arrangement EvaluateLayouts(
            PlacementProblem problem, IReadOnlyList<List<TabletPlacement>> layouts,
            SolverOptions? options = null)
        {
            options ??= new SolverOptions();
            var evaluated = new List<(List<TabletPlacement> Layout, Arrangement Result)>(layouts.Count);
            var best = Choose(problem, layouts, options, null, evaluated);
            best = ImproveEmptySides(problem, Cells(problem), evaluated, best, options);
            return PriorityPlacement.Improve(problem, best, options);
        }

        /// <summary>
        /// 석판을 옮겨 본 후보들. 양옆 빈칸과 콤보 지정은 채점하지 않는다 - 그 둘은 <see cref="Solve"/>가
        /// 석판 다듬기를 마친 뒤 한 번만 돌린다.
        /// </summary>
        /// <param name="evaluated">채점한 후보를 여기 더한다.</param>
        internal static Arrangement RefineLayouts(
            PlacementProblem problem, IReadOnlyList<List<TabletPlacement>> layouts,
            IReadOnlyDictionary<int, GridPos> seed, SolverOptions options,
            List<(List<TabletPlacement> Layout, Arrangement Result)> evaluated)
        {
            var fresh = Choose(problem, layouts, options, null, evaluated);
            var cells = Cells(problem);
            var continuations = layouts.Where(layout =>
            {
                var occupied = new HashSet<GridPos>(layout.Select(tablet => tablet.Position));
                return SeedFits(problem, seed, cells.Where(cell => !occupied.Contains(cell)).ToList(), null, default);
            }).ToList();
            if (continuations.Count == 0) return fresh;
            var continued = Choose(problem, continuations, options, seed, evaluated);
            return PriorityPlacement.Compare(continued, fresh) > 0 ? continued : fresh;
        }

        private static Arrangement Choose(
            PlacementProblem problem, IReadOnlyList<List<TabletPlacement>> layouts,
            SolverOptions options, IReadOnlyDictionary<int, GridPos>? seed,
            List<(List<TabletPlacement> Layout, Arrangement Result)> evaluated)
        {
            CaptureProtectedActivation(problem);

            var cells = Cells(problem);
            Arrangement? best = null;
            List<TabletPlacement>? bestLayout = null;
            var results = EvaluateAll(layouts.Count, options, index => Evaluate(problem, cells, layouts[index], options, seed: seed));
            for (var index = 0; index < layouts.Count; index++)
            {
                var arrangement = results[index];
                evaluated.Add((layouts[index], arrangement));
                if (best != null && PriorityPlacement.Compare(arrangement, best) <= 0) continue;

                best = arrangement;
                bestLayout = layouts[index];
            }
            if (best is null) best = Evaluate(problem, cells, new List<TabletPlacement>(), options, polish: true);

            // 다듬기는 이긴 배치에만 건다. 후보마다 걸면 O(아티팩트^3)가 후보 수만큼 곱해져
            // 실시간 폴링이 못 따라온다 - 재어 보면 풀이 시간이 두 자릿수 배로 뛴다.
            // 이긴 배치에서 출발한다. 처음부터 다시 풀면 다듬기가 다른 지역 최적에 닿고, 그 값이 같으면
            // 한 칸 옮기기도 거치지 않은 이긴 배치가 남는다.
            if (bestLayout != null && options.PolishPasses > 0)
            {
                options.Cancellation.ThrowIfCancellationRequested();
                var polished = Evaluate(problem, cells, bestLayout, options, polish: true, seed: best.CharmPositions);
                if (PriorityPlacement.Compare(polished, best) > 0) best = polished;
            }
            return best;
        }

        /// <summary>
        /// 서로 기대지 않는 채점 여럿. 고사양 모드면 스레드로 나누되 결과는 순서대로 담는다 - 고르는 쪽이
        /// 한 스레드에서 같은 순서로 견주므로 동점에서도 답이 같다.
        /// </summary>
        private static Arrangement[] EvaluateAll(int count, SolverOptions options, Func<int, Arrangement> evaluate)
        {
            var results = new Arrangement[count];
            var threads = Math.Min(options.Parallelism, count);
            if (threads <= 1)
            {
                for (var index = 0; index < count; index++)
                {
                    options.Cancellation.ThrowIfCancellationRequested();
                    results[index] = evaluate(index);
                }
                return results;
            }

            try
            {
                System.Threading.Tasks.Parallel.For(0, count, new System.Threading.Tasks.ParallelOptions
                { MaxDegreeOfParallelism = threads, CancellationToken = options.Cancellation }, index =>
                {
                    options.Cancellation.ThrowIfCancellationRequested();
                    results[index] = evaluate(index);
                });
            }
            catch (AggregateException failure)
            {
                RethrowParallelFailure(failure);
            }
            return results;
        }

        private static void RethrowParallelFailure(AggregateException failure)
        {
            var flat = failure.Flatten();
            if (flat.InnerExceptions.Count == 1)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(flat.InnerExceptions[0]).Throw();
            var allCanceled = flat.InnerExceptions.Count > 0;
            foreach (var inner in flat.InnerExceptions)
            {
                if (inner is not OperationCanceledException)
                {
                    allCanceled = false;
                    break;
                }
            }
            if (allCanceled)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(flat.InnerExceptions[0]).Throw();
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }

        private static Arrangement ImproveEmptySides(
            PlacementProblem problem, List<GridPos> cells,
            List<(List<TabletPlacement> Layout, Arrangement Result)> evaluated, Arrangement best, SolverOptions options)
        {
            if (problem.Grid.Storage - problem.Tablets.Count - problem.Charms.Count < 2) return best;
            var trials = EmptySideTrials(problem, cells, evaluated, options.EmptySideTrials);
            var results = EvaluateAll(trials.Count, options, index => Evaluate(problem, cells, trials[index].Layout, options,
                reservedEmpty: trials[index].Empty, forcedCharm: trials[index].Charm, forcedCell: trials[index].Cell));
            foreach (var trial in results)
                if (PriorityPlacement.Compare(trial, best) > 0) best = trial;
            return best;
        }

        /// <summary>차가운 자물쇠의 양옆을 비워 둘 자리. 앞선 배치 후보의 높은 칸부터 예산만큼이다.</summary>
        private static List<(List<TabletPlacement> Layout, HashSet<GridPos> Empty, int Charm, GridPos Cell)> EmptySideTrials(
            PlacementProblem problem, List<GridPos> cells,
            List<(List<TabletPlacement> Layout, Arrangement Result)> evaluated, int budget)
        {
            var trials = new List<(List<TabletPlacement> Layout, HashSet<GridPos> Empty, int Charm, GridPos Cell)>();
            foreach (var candidate in evaluated.OrderByDescending(pair => PlacementQuality.From(pair.Result)))
            {
                var occupied = new HashSet<GridPos>(candidate.Layout.Select(tablet => tablet.Position));
                foreach (var charm in problem.Charms.Where(c => !c.IsDormant && !c.IsFiller &&
                             c.Criteria == CharmCriteriaKind.BothSidesAreEmpty).OrderBy(c => c.InstanceId))
                {
                    foreach (var cell in cells.OrderByDescending(c => candidate.Result.CellLevels.TryGetValue(c, out var level) ? level : 0))
                    {
                        var empty = new HashSet<GridPos> { cell.Offset(-1, 0), cell.Offset(1, 0) };
                        if (cell.X <= 0 || cell.X >= problem.Grid.Width - 1 || occupied.Contains(cell) ||
                            empty.Any(c => !problem.Grid.Contains(c) || occupied.Contains(c))) continue;
                        if (budget-- <= 0) return trials;
                        trials.Add((candidate.Layout, empty, charm.InstanceId, cell));
                    }
                }
            }
            return trials;
        }

        /// <summary>
        /// 배치에 쓸 수 있는 칸. <b>못 옮기는 아이템이 앉은 칸은 빠진다</b> - 석판도 다른
        /// 아티팩트도 그 칸을 쓸 수 없고, 그 아이템은 <see cref="Assign"/>이 제자리에 못 박는다.
        /// 칸이 차 있다는 사실 자체는 점유와 시뮬레이션이 그대로 보므로 석판 조건은 영향받지 않는다.
        /// </summary>
        private static List<GridPos> Cells(PlacementProblem problem)
        {
            var cells = Enumerable.Range(0, problem.Grid.Storage)
                                  .Select(problem.Grid.ToPosition)
                                  .ToList();
            if (!problem.Charms.Any(charm => charm.Immovable)) return cells;

            var pinned = Pinned(problem);
            return cells.Where(cell => !pinned.Contains(cell)).ToList();
        }

        /// <summary>못 옮기는 아이템이 앉아 있는 칸.</summary>
        internal static HashSet<GridPos> Pinned(PlacementProblem problem)
        {
            var pinned = new HashSet<GridPos>();
            foreach (var charm in problem.Charms)
            {
                if (!charm.Immovable) continue;
                if (problem.CurrentCharms.TryGetValue(charm.InstanceId, out var cell)) pinned.Add(cell);
            }
            return pinned;
        }

        /// <summary>이미 정해진 배치를 같은 기준으로 채점한다. 현재 배치와 제안을 비교할 때 쓴다.</summary>
        public static Arrangement Score(
            PlacementProblem problem,
            IReadOnlyList<TabletPlacement> layout,
            IReadOnlyDictionary<int, GridPos> charmPositions)
        {
            var positions = new Dictionary<int, GridPos>(charmPositions.Count);
            foreach (var pair in charmPositions) positions[pair.Key] = pair.Value;

            var placements = new List<TabletPlacement>(layout);
            var occupancy = OccupancyFrom(placements, positions, problem);
            var result = TabletSimulator.Run(
                WithFixed(problem, placements), occupancy, problem.Grid, Effects(problem, positions));

            return Describe(problem, placements, positions, occupancy, result);
        }

        /// <summary>
        /// 효과를 계산할 때는 옮길 수 있는 석판과 고정된 각인을 함께 넣는다. 각인은 칸을 차지하지
        /// 않으므로 배치 후보에서 자리를 빼앗지는 않는다.
        /// </summary>
        private static IReadOnlyList<TabletPlacement> WithFixed(
            PlacementProblem problem, List<TabletPlacement> layout)
        {
            if (problem.FixedTablets.Count == 0) return layout;

            var all = new List<TabletPlacement>(layout.Count + problem.FixedTablets.Count);
            all.AddRange(layout);
            all.AddRange(problem.FixedTablets);
            return all;
        }

        /// <summary>이 배정에서 칸에 걸릴 고정 효과. 콤보 각인이 없으면 언제나 같은 한 벌이다.</summary>
        private static IReadOnlyList<FixedEffectCell> Effects(
            PlacementProblem problem, Dictionary<int, GridPos> positions) =>
            problem.ComboEngraving is null ? problem.FixedEffects : problem.EffectsFor(CharmsByCell(problem, positions));

        private static List<TabletPlacement>? Layout(
            PlacementProblem problem, Dictionary<int, TabletSpot> spots)
        {
            if (problem.Tablets.Count == 0 || spots.Count < problem.Tablets.Count) return null;

            var layout = new List<TabletPlacement>(problem.Tablets.Count);
            var taken = new HashSet<GridPos>();

            foreach (var slot in problem.Tablets)
            {
                if (!spots.TryGetValue(slot.InstanceId, out var spot)) return null;
                if (!taken.Add(spot.Position)) return null;
                layout.Add(slot.At(spot.Position, spot.Rotation));
            }
            return layout;
        }

        /// <summary>
        /// Estimate 의 낙관적 점유. "빈 칸에는 다 아이템이 있다"는 가정을 집합에 칸마다 넣는 대신
        /// 좌표 계산으로 답한다 - 최심부 루프에서 호출마다 해시셋 백여 건을 채우고 있었다.
        /// </summary>
        private sealed class EstimateOccupancy : GridOccupancy
        {
            private readonly GridSpec _grid;
            private readonly bool _anyMagic;
            private readonly bool[] _taken;

            public EstimateOccupancy(GridSpec grid, bool anyMagic)
            {
                _grid = grid;
                _anyMagic = anyMagic;
                _taken = new bool[grid.Width * grid.Height];
            }

            public void Take(GridPos position)
            {
                if (Open(position)) _taken[_grid.ToIndex(position.X, position.Y)] = true;
            }

            public void Clear() => Array.Clear(_taken, 0, _taken.Length);

            private bool Open(GridPos position) =>
                position.X >= 0 && position.X < _grid.Width &&
                position.Y >= 0 && position.Y < _grid.Height &&
                _grid.ToIndex(position.X, position.Y) < _grid.Storage;

            // OptimisticOccupancy 와 같은 답이다: 열린 칸에는 전부 아이템이 있고,
            // 석판이 차지한 칸만 아티팩트가 아니다.
            public override bool HasItem(GridPos position) => Open(position);
            public override bool HasCharm(GridPos position) =>
                Open(position) && !_taken[_grid.ToIndex(position.X, position.Y)];
            public override bool HasMagicCharm(GridPos position) => _anyMagic && HasCharm(position);
        }

        /// <summary>
        /// <see cref="Polish"/>의 점유. 교환 하나가 바꾸는 칸은 둘뿐이라 해시셋 셋을 새로 채우는
        /// 대신 격자 크기의 배열 하나를 들고 그 둘만 고친다.
        /// </summary>
        private sealed class PolishOccupancy : GridOccupancy
        {
            internal const byte Empty = 0;
            private const byte IsItem = 1, IsCharm = 2, IsMagic = 4;

            private readonly GridSpec _grid;
            private readonly byte[] _cells;

            public PolishOccupancy(GridSpec grid)
            {
                _grid = grid;
                _cells = new byte[grid.Width * grid.Height];
            }

            /// <summary><see cref="OccupancyFrom"/>이 아티팩트 하나를 넣는 것과 같은 값.</summary>
            public static byte StateOf(CharmSlot? charm) =>
                charm is null ? Empty
                : (byte)(IsItem | (charm.IsFiller ? 0 : IsCharm) |
                         (!charm.IsFiller && charm.Definition.IsMagic ? IsMagic : 0));

            /// <summary>석판이 차지한 칸. 아이템이되 아티팩트는 아니다.</summary>
            public const byte Tablet = IsItem;

            public void Clear() => Array.Clear(_cells, 0, _cells.Length);

            public void Put(GridPos position, byte state)
            {
                if (Inside(position)) _cells[_grid.ToIndex(position.X, position.Y)] = state;
            }

            public byte At(GridPos position) =>
                Inside(position) ? _cells[_grid.ToIndex(position.X, position.Y)] : Empty;

            private bool Inside(GridPos position) =>
                position.X >= 0 && position.X < _grid.Width &&
                position.Y >= 0 && position.Y < _grid.Height;

            public override bool HasItem(GridPos position) => (At(position) & IsItem) != 0;
            public override bool HasCharm(GridPos position) => (At(position) & IsCharm) != 0;
            public override bool HasMagicCharm(GridPos position) => (At(position) & IsMagic) != 0;
        }

        /// <summary>
        /// 교환 하나가 아티팩트 전부를 다시 채점하던 것을 멈춘다.
        ///
        /// <b>거의 모든 아티팩트는 제 칸만 읽는다.</b> 이웃을 읽는 것은 정의가 그렇게 말하는
        /// 것들뿐이다 - 조화의 수정(이웃 여덟), 이웃 강화, 동료 혼돈(같은 줄), 침·마법서(방향),
        /// 하얀 종이, 행 카테고리, 맥락 능력치, 이웃을 보는 배치 조건, 그리고 다른 아티팩트의
        /// 자리를 보는 마법 치명타·MP 재생 가중치다. 받아 둔 제보 다섯에서 그런 것은 아티팩트
        /// <b>0~8%</b> 였고 나머지 92~100% 는 제 칸만 봤다.
        ///
        /// 그래서 둘로만 가른다 - <b>제 칸만 읽는 것</b>과 <b>언제나 다시 재는 것</b>이다. 애매한
        /// 것은 전부 뒤쪽에 넣는다. 읽는 범위를 정교하게 좁히는 것이 아니라 <b>확실한 것만
        /// 건너뛰는</b> 쪽이라, 잘못 짚어 조용히 틀릴 자리가 좁다.
        /// </summary>
        private sealed class PolishScoring
        {
            private readonly PlacementProblem _problem;
            private readonly CharmScore[] _cached;
            private readonly GridPos[] _at;
            private readonly bool[] _everywhere;
            private bool _primed;
            private bool _all;
            private bool _keep;
            private readonly List<GridPos> _touched = new List<GridPos>(2);

            public PolishScoring(PlacementProblem problem)
            {
                _problem = problem;
                _cached = new CharmScore[problem.Charms.Count];
                _at = new GridPos[problem.Charms.Count];
                _everywhere = new bool[problem.Charms.Count];
                for (var index = 0; index < problem.Charms.Count; index++)
                    _everywhere[index] = !ReadsOnlyItsOwnCell(problem.Charms[index]);
            }

            /// <summary>
            /// 이번 시도가 고친 칸. 효과 행렬까지 달라졌으면 전부 다시 재고 <b>기억하지도
            /// 않는다</b> - 기억해 둔 것은 정착한 행렬로 잰 것이어야 하기 때문이다.
            /// </summary>
            public void Begin(GridPos left, GridPos right, bool matrixChanged)
            {
                _touched.Clear();
                _touched.Add(left);
                _touched.Add(right);
                _all = matrixChanged;
                _keep = !matrixChanged;
            }

            public void Begin(List<GridPos> touched, bool matrixChanged)
            {
                _touched.Clear();
                _touched.AddRange(touched);
                _all = matrixChanged;
                _keep = !matrixChanged;
            }

            /// <summary>처음 한 번은 전부 재서 기억한다.</summary>
            public void Prime()
            {
                _all = true;
                _keep = true;
            }

            /// <summary>바깥이 배치를 통째로 고쳤다. 들고 있던 것을 전부 버린다.</summary>
            public void Forget() => _primed = false;

            /// <summary>기억해 둔 몫을 그대로 써도 되는지.</summary>
            public bool Reuse(int index, Dictionary<int, GridPos> positions, out CharmScore score)
            {
                score = _cached[index];
                if (!_primed || _all || _everywhere[index]) return false;
                if (!positions.TryGetValue(_problem.Charms[index].InstanceId, out var position))
                    return !score.Placed;
                return score.Placed && position == _at[index] && !_touched.Contains(position);
            }

            public void Store(int index, Dictionary<int, GridPos> positions, CharmScore score)
            {
                if (!_keep) return;
                _cached[index] = score;
                _at[index] = positions.TryGetValue(_problem.Charms[index].InstanceId, out var position)
                    ? position : default;
                if (index == _problem.Charms.Count - 1) _primed = true;
            }

            /// <summary>
            /// 이 아티팩트의 몫이 <b>제 칸만으로</b> 정해지는지. 하나라도 걸리면 언제나 다시 잰다.
            /// <see cref="Value"/>·<see cref="ScoreCharm"/>이 부르는 것 가운데 다른 칸을 보는 길을
            /// 전부 여기서 막는다 - 새 길이 생기면 여기도 늘어야 한다.
            /// </summary>
            private static bool ReadsOnlyItsOwnCell(CharmSlot charm)
            {
                var definition = charm.Definition;
                return !CharmCriteria.ReadsNeighbors(charm.Criteria) &&
                    definition.NeighborEnhanceCategory.Length == 0 &&
                    definition.Behavior != "Charm_NearLevelDamage" &&
                    definition.Behavior != "Charm_CompanionChaos" &&
                    definition.Behavior != "Charm_WhitePaper" &&
                    definition.MagicSupport is null &&
                    !PositionalWorth.IsNeedle(definition) &&
                    !Compass.Is(definition) &&
                    definition.LineCategories.Count == 0 &&
                    definition.ContextStats.Count == 0 &&
                    !ReadsOtherCharms(charm);
            }

            /// <summary>
            /// 마법 치명타·MP 재생을 올려 주는 아티팩트는 <c>BuildStatWorth.Weight</c>에서 <b>판에
            /// 놓인 다른 아티팩트를 전부 훑는다</b> - 더 무겁게 지정된 대상이 실제로 켜져 있는지
            /// 보기 때문이다. 그래서 이쪽은 제 칸만으로 정해지지 않는다.
            /// </summary>
            private static bool ReadsOtherCharms(CharmSlot charm)
            {
                if (charm.Weight < 1 || charm.Worth.Source == CharmWorthSource.Curated) return false;
                foreach (var effect in charm.Definition.StatEffects)
                    if (effect.WorthPerUnit.HasValue && effect.AmountByLevel.Count > 0 &&
                        (effect.StatusId == "MAGIC_CRITICAL" || effect.StatusId == "MP_REGEN")) return true;
                return false;
            }
        }

        /// <summary>
        /// 교환 하나가 실제로 바꾸는 것만 다시 보는 자리.
        ///
        /// <b>왜.</b> <see cref="Polish"/>는 시도마다 <see cref="OccupancyFrom"/>으로 해시셋 셋을
        /// 새로 채우고 <see cref="TabletSimulator.Run"/>으로 격자를 통째로 다시 시뮬레이션했다.
        /// 그런데 교환이 바꾸는 칸은 둘뿐이고 석판의 조건은 제 조건 칸의 점유만 읽으므로,
        /// <b>조건 칸이 그 둘에 걸린 석판이 없으면 효과 행렬은 글자 그대로 같은 것이다.</b>
        /// 실측에서 교환 하나의 2.2µs 중 점유가 0.57, 시뮬레이션이 0.12µs 였다.
        ///
        /// <b>호출자에게 넘기는 것은 언제나 새로 지은 것이다.</b> 받아들인 시도에서만 점유와
        /// 행렬을 새로 짓는다 - 받아들이는 일은 드물어 비용이 없고, 넘긴 결과가 다음 시도에
        /// 덮어써지는 별칭 사고가 구조적으로 불가능해진다.
        /// </summary>
        private sealed class PolishScratch
        {
            private readonly PlacementProblem _problem;
            private readonly IReadOnlyList<TabletPlacement> _all;
            private readonly List<int>?[] _watchers;
            private readonly PolishOccupancy _occupancy;
            private readonly SimulationResult _settled;
            private readonly SimulationResult _trial;
            private IReadOnlyList<FixedEffectCell> _settledEffects;
            private IReadOnlyList<FixedEffectCell> _trialEffects;

            private readonly bool _verify;

            public PolishScratch(PlacementProblem problem, List<TabletPlacement> layout, bool verify)
            {
                _problem = problem;
                _verify = verify;
                _all = WithFixed(problem, layout);
                _occupancy = new PolishOccupancy(problem.Grid);
                _settled = new SimulationResult(problem.Grid, _all.Count);
                _trial = new SimulationResult(problem.Grid, _all.Count);
                _settledEffects = _trialEffects = problem.FixedEffects;
                _watchers = new List<int>?[problem.Grid.Width * problem.Grid.Height];

                var cells = new List<GridPos>();
                for (var index = 0; index < _all.Count; index++)
                {
                    cells.Clear();
                    TabletSimulator.CriteriaCells(_all[index], problem.Grid, cells);
                    foreach (var cell in cells)
                    {
                        if (cell.X < 0 || cell.X >= problem.Grid.Width ||
                            cell.Y < 0 || cell.Y >= problem.Grid.Height) continue;
                        var at = problem.Grid.ToIndex(cell.X, cell.Y);
                        (_watchers[at] ??= new List<int>()).Add(index);
                    }
                }
            }

            public GridOccupancy Occupancy => _occupancy;

            /// <summary>마지막 <see cref="Swap"/>이 효과 행렬을 다시 만들었는지.</summary>
            public bool MatrixChanged { get; private set; }

            /// <summary>지금 배치를 그대로 옮겨 담는다. 바깥이 배치를 고친 뒤에는 이것부터 부른다.</summary>
            public void Reset(List<TabletPlacement> layout, Dictionary<int, GridPos> positions)
            {
                _occupancy.Clear();
                foreach (var placement in layout) _occupancy.Put(placement.Position, PolishOccupancy.Tablet);
                foreach (var charm in _problem.Charms)
                    if (positions.TryGetValue(charm.InstanceId, out var position))
                        _occupancy.Put(position, PolishOccupancy.StateOf(charm));
                _settledEffects = _trialEffects = Effects(_problem, positions);
                TabletSimulator.RunInto(_all, _occupancy, _settled, _settledEffects);
            }

            /// <summary>
            /// <see cref="Move"/>와 같은 교환을 점유에 반영하고, 그 배치의 효과 행렬을 돌려준다.
            /// 돌려주는 것은 읽기 전용이며 다음 호출에 덮어써질 수 있다.
            ///
            /// 교환이 콤보 수를 바꿔 각인 단계가 달라지면 조건 칸과 무관하게 행렬이 달라진다.
            /// 단계마다 같은 목록을 돌려받으므로 참조로 견준다.
            /// </summary>
            public SimulationResult Swap(
                GridPos from, CharmSlot? occupant, GridPos to, CharmSlot charm,
                List<TabletPlacement> layout, Dictionary<int, GridPos> positions,
                Dictionary<GridPos, CharmSlot> byCell)
            {
                var leaving = PolishOccupancy.StateOf(occupant);
                var arriving = PolishOccupancy.StateOf(charm);
                return Simulate(Put(from, leaving) | Put(to, arriving), layout, positions, byCell);
            }

            /// <summary>
            /// 여러 칸을 한꺼번에 고친 배치. <paramref name="byCell"/>은 이미 옮긴 뒤의 것이고,
            /// <paramref name="touched"/>는 그 사이 주인이 바뀌었을 수 있는 칸 전부다.
            /// </summary>
            public SimulationResult Apply(
                List<GridPos> touched, List<TabletPlacement> layout, Dictionary<int, GridPos> positions,
                Dictionary<GridPos, CharmSlot> byCell)
            {
                var changed = false;
                foreach (var cell in touched)
                {
                    byCell.TryGetValue(cell, out var charm);
                    changed |= Put(cell, PolishOccupancy.StateOf(charm));
                }
                return Simulate(changed, layout, positions, byCell);
            }

            private SimulationResult Simulate(
                bool changed, List<TabletPlacement> layout, Dictionary<int, GridPos> positions,
                Dictionary<GridPos, CharmSlot> byCell)
            {
                if (_problem.ComboEngraving is not null)
                {
                    _trialEffects = _problem.EffectsFor(byCell);
                    changed |= !ReferenceEquals(_trialEffects, _settledEffects);
                }
                MatrixChanged = changed;
                if (changed) TabletSimulator.RunInto(_all, _occupancy, _trial, _trialEffects);

                var used = changed ? _trial : _settled;
                if (_verify) Verify(layout, positions, used);
                return used;
            }

            /// <summary>
            /// 고쳐 쓴 점유·행렬이 통째로 다시 만든 것과 같은지 본다. <see cref="SolverOptions"/>의
            /// 테스트 전용 스위치가 켰을 때만 돈다 - 이 최적화의 위험은 느려지는 것이 아니라
            /// 조용히 다른 답을 내는 것이라, 그 대조가 무작위 판으로 돌아가야 한다.
            /// </summary>
            private void Verify(
                List<TabletPlacement> layout, Dictionary<int, GridPos> positions, SimulationResult used)
            {
                var full = OccupancyFrom(layout, positions, _problem);
                var matrix = TabletSimulator.Run(_all, full, _problem.Grid, Effects(_problem, positions));
                for (var y = 0; y < _problem.Grid.Height; y++)
                    for (var x = 0; x < _problem.Grid.Width; x++)
                    {
                        var cell = new GridPos(x, y);
                        if (_occupancy.HasItem(cell) != full.HasItem(cell) ||
                            _occupancy.HasCharm(cell) != full.HasCharm(cell) ||
                            _occupancy.HasMagicCharm(cell) != full.HasMagicCharm(cell))
                            throw new InvalidOperationException($"고쳐 쓴 점유가 다시 만든 것과 다릅니다: ({x},{y})");
                        if (used.LevelAt(cell) != matrix.LevelAt(cell) ||
                            used.IsDisabled(cell) != matrix.IsDisabled(cell) ||
                            used.IgnoreCriteriaAt(cell) != matrix.IgnoreCriteriaAt(cell) ||
                            used.MultiplierAt(cell) != matrix.MultiplierAt(cell))
                            throw new InvalidOperationException($"고쳐 쓴 효과 행렬이 다시 만든 것과 다릅니다: ({x},{y})");
                    }
                for (var index = 0; index < used.Applied.Length; index++)
                    if (used.Applied[index] != matrix.Applied[index])
                        throw new InvalidOperationException($"고쳐 쓴 석판 판정이 다시 만든 것과 다릅니다: {index}번");
            }

            /// <summary>받아들이지 않은 교환을 되돌린다. 행렬은 손대지 않는다 - 아직 정착본이다.</summary>
            public void Undo(GridPos from, CharmSlot? occupant, GridPos to, CharmSlot charm)
            {
                _occupancy.Put(from, PolishOccupancy.StateOf(charm));
                _occupancy.Put(to, PolishOccupancy.StateOf(occupant));
                _trialEffects = _settledEffects;
            }

            /// <summary><see cref="Apply"/>를 되돌린다. <paramref name="byCell"/>은 이미 되돌린 것이다.</summary>
            public void Undo(List<GridPos> touched, Dictionary<GridPos, CharmSlot> byCell)
            {
                foreach (var cell in touched)
                {
                    byCell.TryGetValue(cell, out var charm);
                    _occupancy.Put(cell, PolishOccupancy.StateOf(charm));
                }
                _trialEffects = _settledEffects;
            }

            /// <summary>받아들인 교환을 정착시킨다.</summary>
            public void Accept()
            {
                _settledEffects = _trialEffects;
                TabletSimulator.RunInto(_all, _occupancy, _settled, _settledEffects);
            }

            /// <summary>
            /// 칸 하나를 고치고, 그 때문에 <b>판정이 뒤집히는 석판이 있는지</b> 답한다. 점유가
            /// 그대로면 볼 것이 없고, 달라졌어도 그 칸을 조건으로 읽는 석판이 없으면 마찬가지다.
            ///
            /// <b>두 칸을 차례로 고치는 중간 상태에서 물어도 답이 맞다.</b> 첫 칸만 읽는 석판은
            /// 둘째 칸의 값과 무관하고, 둘째 칸을 읽는 석판은 둘 다 고쳐진 뒤 다시 물어지기
            /// 때문이다. 중간 상태 때문에 없는 뒤집힘을 봐도 손해는 다시 돌린 시뮬레이션 한 번뿐이다.
            /// </summary>
            private bool Put(GridPos cell, byte state)
            {
                if (cell.X < 0 || cell.X >= _problem.Grid.Width ||
                    cell.Y < 0 || cell.Y >= _problem.Grid.Height) return false;
                if (_occupancy.At(cell) == state) return false;
                _occupancy.Put(cell, state);

                var watchers = _watchers[_problem.Grid.ToIndex(cell.X, cell.Y)];
                if (watchers is null) return false;
                foreach (var index in watchers)
                    if (TabletSimulator.MeetsCriteria(_all[index], _occupancy, _problem.Grid) != _settled.Applied[index])
                        return true;
                return false;
            }
        }

        /// <summary>
        /// 필수 조건과 레벨별 최대 가치 순으로 탐욕 배정할 입력. 음수·비단조 표도 보존한다.
        /// </summary>
        private sealed class EstimateModel
        {
            public int LevelCap;
            // 추정 후보 밖으로 반환하지 않는 작업 공간이며, 동시 실행하는 풀이는 각자 소유한다.
            public readonly EstimateOccupancy Occupancy;
            public readonly SimulationResult Simulation;
            public readonly bool[] Taken;

            private readonly GridSpec _grid;
            private readonly bool _anyMagic;

            public EstimateModel(GridSpec grid, bool anyMagic)
            {
                _grid = grid;
                _anyMagic = anyMagic;
                Occupancy = new EstimateOccupancy(grid, anyMagic);
                Simulation = new SimulationResult(grid, 0);
                Taken = new bool[grid.Width * grid.Height];
            }

            /// <summary>표는 함께 쓰고 작업 공간만 따로 가진 사본. 빔 확장을 나눠 맡는 스레드마다 하나다.</summary>
            public EstimateModel Worker() => new EstimateModel(_grid, _anyMagic)
            {
                LevelCap = LevelCap,
                HasScales = HasScales,
                Items = Items,
                ValueByRank = ValueByRank,
                ScaledValueByRank = ScaledValueByRank,
                Side = Side,
                Required = Required,
                Preserved = Preserved,
                Current = Current,
                Planned = Planned,
                Groups = new EstimateGroup[Groups.Length],
                Members = new int[Members.Length],
                Stride = Stride,
                GroupByCell = new int[GroupByCell.Length],
                Used = new bool[Used.Length],
            };

            /// <summary>값어치 순위별, 레벨별 값어치. <c>[순위][레벨]</c>. 풀이마다 한 번만 짓는다.</summary>
            public double[][] ValueByRank = Array.Empty<double[]>();
            /// <summary><see cref="ValueByRank"/>에 점수 눈금을 씌운 것. 추정이 칸마다 나누지 않게 한다.</summary>
            public double[][] ScaledValueByRank = Array.Empty<double[]>();
            public ScalesSide[] Side = Array.Empty<ScalesSide>();
            public CharmSlot[] Items = Array.Empty<CharmSlot>();
            public bool[] Required = Array.Empty<bool>(), Preserved = Array.Empty<bool>();
            public bool HasScales;
            public int[] Current = Array.Empty<int>(), Planned = Array.Empty<int>();
            public EstimateGroup[] Groups = Array.Empty<EstimateGroup>();
            /// <summary>묶음별 칸 번호. 묶음 <c>g</c> 의 <c>k</c> 번째는 <c>[g * Stride + k]</c> 다.</summary>
            public int[] Members = Array.Empty<int>();
            public int Stride;
            public int[] GroupByCell = Array.Empty<int>();
            public bool[] Used = Array.Empty<bool>();
        }

        private struct EstimateGroup
        {
            public GridPos Cell;
            public int Level, Multiplier, Count, Head;
            public bool Disabled, Ignore, Left, Unsafe;
        }

        private enum ScalesSide : byte { Any, Left, Right }

        /// <summary>
        /// 한 아티팩트가 그 레벨의 칸에서 갖는 값어치. <see cref="Value"/>가 매기는 것과 같은
        /// 잣대이되, 자리에 달린 몫(조건·이웃·안정)은 뺀 것이다 - 아직 어느 칸인지 모르기 때문이다.
        /// </summary>
        private static double RankValue(PlacementProblem problem, CharmSlot charm, int level) =>
            charm.ComboOnly ? 0 :
            charm.Definition.ContextStats.Count > 0
                ? ContextStatWorth.Value(problem, charm, default, Math.Min(charm.WorthLevelCap, level), null, true) :
            charm.Definition.MagicSupport is not null
                ? DirectedCharmSupport.Estimate(problem, charm, level)
                : BuildStatWorth.Value(problem, charm, Math.Min(charm.WorthLevelCap, level));

        private static EstimateModel BuildEstimateModel(PlacementProblem problem)
        {
            var scoring = new List<CharmSlot>(problem.Charms.Count);
            var levelCap = 0;
            var anyMagic = false;

            foreach (var charm in problem.Charms)
            {
                if (charm.Definition.IsMagic) anyMagic = true;
                scoring.Add(charm);
                levelCap = Math.Max(levelCap, charm.Definition.MaxLevel);
            }
            if (scoring.Count == 0) levelCap = 5;

            var rows = new List<(CharmSlot Charm, double[] Values)>();
            foreach (var charm in scoring)
            {
                var row = new double[levelCap + 1];
                if (!charm.IsFiller && !charm.IsDormant)
                    for (var level = 0; level <= levelCap; level++) row[level] = RankValue(problem, charm, level);
                rows.Add((charm, row));
            }
            var ordered = rows.OrderByDescending(row => RequiresUse(problem, row.Charm))
                .ThenByDescending(row => row.Charm.Held).ThenByDescending(row => Preserve(row.Charm))
                .ThenByDescending(row => row.Values.Max()).ThenBy(row => row.Charm.InstanceId).ToList();
            var cellIndex = Cells(problem).Select((cell, index) => (cell, index)).ToDictionary(pair => pair.cell, pair => pair.index);
            return new EstimateModel(problem.Grid, anyMagic)
            {
                LevelCap = levelCap,
                HasScales = problem.Charms.Any(charm => ScalesPosition.Required(problem, charm)),
                Items = ordered.Select(row => row.Charm).ToArray(),
                ValueByRank = ordered.Select(row => row.Values).ToArray(),
                ScaledValueByRank = ordered
                    .Select(row => row.Values.Select(value => PlacementQuality.OnScale(value, problem.Scale.ScoreStep)).ToArray())
                    .ToArray(),
                Side = ordered.Select(row => !ScalesPosition.Required(problem, row.Charm) ? ScalesSide.Any :
                    ScalesPosition.Left(problem, row.Charm) ? ScalesSide.Left : ScalesSide.Right).ToArray(),
                Required = ordered.Select(row => RequiresUse(problem, row.Charm)).ToArray(),
                Preserved = ordered.Select(row => Preserve(row.Charm)).ToArray(),
                Current = ordered.Select(row => AnchorIndex(cellIndex, row.Charm, problem.CurrentCharms)).ToArray(),
                Planned = ordered.Select(row => AnchorIndex(cellIndex, row.Charm, problem.PlannedCharms)).ToArray(),
                Groups = new EstimateGroup[problem.Grid.Storage],
                Members = new int[problem.Grid.Storage * problem.Grid.Storage],
                Stride = problem.Grid.Storage,
                GroupByCell = new int[problem.Grid.Storage],
                Used = new bool[problem.Grid.Storage],
            };
        }

        /// <summary>
        /// 빔 탐색이 아티팩트에서 읽는 것 전부. <see cref="Estimate"/>가 쓰는 어림 모델의 입력을 적는다. 지금·직전
        /// 자리(<c>Current</c>·<c>Planned</c>)는 뺀다 - 동률을 가를 때만 읽히고, 넣으면 아티팩트 하나를 옮길 때마다
        /// 빔을 다시 찾는다.
        ///
        /// 지금 켜져 있어 보호하는 것(<c>Required</c>)은 따로 적는다. 손으로 옮기다 활성이 바뀌어 빔을 다시 찾는
        /// 일이 얼마나 되는지 가르는 계측이다. 순위는 적은 값에서 정해지므로 아이템 번호 순으로 적어도 열쇠가
        /// 담는 것은 같다.
        /// </summary>
        internal static (string Composition, string Protection) EstimateSignature(PlacementProblem problem)
        {
            CaptureProtectedActivation(problem);
            var model = BuildEstimateModel(problem);
            var composition = new System.Text.StringBuilder();
            var protection = new System.Text.StringBuilder();
            composition.Append(model.LevelCap).Append('/').Append(model.HasScales ? '1' : '0').Append(';');
            foreach (var rank in Enumerable.Range(0, model.Items.Length).OrderBy(rank => model.Items[rank].InstanceId))
            {
                var charm = model.Items[rank];
                composition.Append(charm.InstanceId).Append(':')
                           .Append(model.Preserved[rank] ? '1' : '0')
                           .Append(charm.Held ? '1' : '0')
                           .Append(charm.IsDormant ? '1' : '0')
                           .Append(charm.IsFiller ? '1' : '0').Append(':')
                           .Append(charm.Enchant).Append(':')
                           .Append(charm.WorthLevelCap).Append(':');
                foreach (var value in model.ValueByRank[rank])
                    composition.Append(FingerprintNumber.Of(value, FingerprintFormat.Canonical)).Append(',');
                composition.Append(';');
                if (model.Required[rank]) protection.Append(charm.InstanceId).Append(',');
            }
            return (composition.ToString(), protection.ToString());
        }

        /// <summary>
        /// 앵커는 <see cref="Estimate"/>가 도는 <see cref="Cells"/> 목록의 순번이다. 격자 번호로 두면 못 박힌 칸이 빠진
        /// 목록과 어긋나 남의 칸을 지금 자리로 읽고, 목록 밖 번호는 작업 공간에 표시를 남겨 호출 순서에 따라 답이 갈린다.
        /// </summary>
        private static int AnchorIndex(Dictionary<GridPos, int> cellIndex, CharmSlot charm, Dictionary<int, GridPos> anchors) =>
            anchors.TryGetValue(charm.InstanceId, out var cell) && cellIndex.TryGetValue(cell, out var index) ? index : -1;

        /// <summary>
        /// 직전 제안의 배치를 후보로 되살린다. 계획에 없는 새 석판이 끼면 계획된 자리는 그대로
        /// 두고 새 것만 남는 칸에서 탐욕으로 앉힌다 - 새 석판이 올 때마다 앵커가 통째로 사라지면,
        /// 정확히 개편이 가장 큰 그 순간에 계획이 다시 쓰인다(실측 녹화에서 그랬다).
        /// </summary>
        private static List<TabletPlacement>? PlannedLayout(PlacementProblem problem)
        {
            if (problem.Tablets.Count == 0 || problem.PlannedTablets.Count == 0) return null;

            var cells = Cells(problem);

            // 직전 계획은 그때의 상황에서 나온 것이라 지금은 실행할 수 없을 수 있다. 그 사이에
            // 회전이 잠겼거나(저주) 가방이 줄어 칸이 닫혔으면, 그 석판만 계획에서 떼어 아래 탐욕
            // 배치로 넘긴다. 그대로 두면 계획이 스스로를 되먹여 불가능한 지시가 영영 남는다 -
            // HUD 는 따라 할 수 없는 걸음을 보여주고 자동 배치는 매번 회전 잠금에서 물러선다.
            var open = new HashSet<GridPos>(cells);
            var planned = new Dictionary<int, TabletSpot>();
            foreach (var slot in problem.Tablets)
            {
                if (!problem.PlannedTablets.TryGetValue(slot.InstanceId, out var spot)) continue;
                if (!open.Contains(spot.Position)) continue;
                if (!slot.Rotatable && spot.Rotation != CurrentRotation(problem, slot)) continue;
                planned[slot.InstanceId] = spot;
            }
            if (planned.Count == 0) return null;

            var reserved = new HashSet<GridPos>();
            foreach (var spot in planned.Values)
            {
                if (!reserved.Add(spot.Position)) return null;
            }

            // 후보 배치는 problem.Tablets 순서를 지켜야 한다. Describe 와 Targets 가 같은
            // 순번끼리 짝짓는다.
            //
            // 어림 모델은 계획에서 빠진 석판이 있을 때만 짓는다. 빔을 돌려 쓰면 탐색을 건너뛰고도
            // 이 자리는 호출마다 지나가기 때문이다.
            EstimateModel? model = null;
            var layout = new List<TabletPlacement>(problem.Tablets.Count);
            foreach (var slot in problem.Tablets)
            {
                if (planned.TryGetValue(slot.InstanceId, out var spot))
                {
                    layout.Add(slot.At(spot.Position, spot.Rotation));
                    continue;
                }

                model ??= BuildEstimateModel(problem);
                var rotations = DistinctRotations(slot, CurrentRotation(problem, slot));

                List<TabletPlacement>? grown = null;
                PlacementQuality? bestScore = null;
                var bestCell = default(GridPos);
                foreach (var cell in cells)
                {
                    if (reserved.Contains(cell)) continue;
                    foreach (var rotation in rotations)
                    {
                        var trial = new List<TabletPlacement>(layout) { slot.At(cell, rotation) };
                        var estimate = Estimate(problem, cells, trial, model);
                        if (!bestScore.HasValue || estimate.CompareTo(bestScore.Value) > 0)
                        {
                            bestScore = estimate;
                            grown = trial;
                            bestCell = cell;
                        }
                    }
                }
                if (grown == null) return null;

                layout = grown;
                reserved.Add(bestCell);
            }
            return layout;
        }

        private static List<List<TabletPlacement>> SearchTabletLayouts(
            PlacementProblem problem, List<GridPos> cells, SolverOptions options, EstimateModel model,
            BeamProgress progress, int tablets)
        {
            var beam = progress.Beam ?? new List<List<TabletPlacement>> { new List<TabletPlacement>() };
            var twin = Twins(problem);

            // 확장은 수만 개인데 다음 단계로 가는 것은 빔 폭만큼이다. 확장마다 배치를 새로 지으면
            // 그 쓰레기가 풀이 한 번에 수십 MB 라, 채점은 작업 배치 하나로 하고 고른 것만 짓는다.
            var expanded = new List<(TabletPlacement Placement, PlacementQuality Score, int Parent)>();
            var trial = new List<TabletPlacement>(problem.Tablets.Count);
            var workers = new EstimateModel[Math.Max(1, options.Parallelism)];
            var parts = new List<(TabletPlacement Placement, PlacementQuality Score, int Parent)>[workers.Length];
            var scratches = new List<TabletPlacement>[workers.Length];
            for (var worker = 0; worker < workers.Length; worker++)
            {
                workers[worker] = worker == 0 ? model : model.Worker();
                parts[worker] = new List<(TabletPlacement Placement, PlacementQuality Score, int Parent)>();
                scratches[worker] = new List<TabletPlacement>(problem.Tablets.Count);
            }

            for (var index = progress.Placed; index < problem.Tablets.Count && index < tablets; index++)
            {
                var slot = problem.Tablets[index];

                // 이 풀이를 버릴 것이 이미 정해졌으면 여기서 그만둔다. 석판 한 장을 놓는 단계마다
                // 보는 것으로 충분하다 - 비용이 거기에 몰려 있다.
                options.Cancellation.ThrowIfCancellationRequested();

                // 돌릴 수 없는 석판은 지금 돌아가 있는 각도 그대로만 쓴다. 0으로 고정하면
                // 이미 돌아간 채로 잠긴 석판(저주 등)에 불가능한 회전을 제안하게 된다.
                var rotations = DistinctRotations(slot, CurrentRotation(problem, slot));
                // 같은 자리·회전의 석판은 탐색 중 읽기만 하므로 부모 후보들이 공유한다.
                var placements = cells.Select(cell => rotations.Select(rotation => slot.At(cell, rotation)).ToArray()).ToArray();

                expanded.Clear();

                var threads = Math.Min(workers.Length, beam.Count);
                if (threads <= 1)
                {
                    for (var parent = 0; parent < beam.Count; parent++)
                        Expand(problem, cells, beam, parent, index, twin, placements, trial, model, expanded, options.Cancellation);
                }
                else
                {
                    // 부모를 연속 구간으로 나눠 맡기고 구간 순서대로 이어 붙인다. 한 스레드가 부모 순서대로
                    // 펼친 것과 같은 순서라야 한다 - 고르기의 정렬이 안정 정렬이 아니다.
                    var currentBeam = beam;
                    var tablet = index;
                    try
                    {
                        System.Threading.Tasks.Parallel.For(0, threads, new System.Threading.Tasks.ParallelOptions
                        { MaxDegreeOfParallelism = threads, CancellationToken = options.Cancellation }, part =>
                        {
                            var own = parts[part];
                            own.Clear();
                            var from = currentBeam.Count * part / threads;
                            var to = currentBeam.Count * (part + 1) / threads;
                            for (var parent = from; parent < to; parent++)
                                Expand(problem, cells, currentBeam, parent, tablet, twin, placements, scratches[part], workers[part], own, options.Cancellation);
                        });
                    }
                    catch (AggregateException failure)
                    {
                        RethrowParallelFailure(failure);
                    }
                    for (var part = 0; part < threads; part++) expanded.AddRange(parts[part]);
                }

                if (expanded.Count == 0) break;

                beam = Select(expanded, beam, options);
                progress.Placed = index + 1;
                progress.Beam = beam;
            }
            return beam;
        }

        private static void Expand(
            PlacementProblem problem, List<GridPos> cells, List<List<TabletPlacement>> beam, int parent, int index,
            int[] twin, TabletPlacement[][] placements, List<TabletPlacement> trial, EstimateModel model,
            List<(TabletPlacement Placement, PlacementQuality Score, int Parent)> expanded,
            System.Threading.CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            var layout = beam[parent];
            var taken = model.Taken;
            Array.Clear(taken, 0, taken.Length);
            foreach (var placed in layout)
                taken[problem.Grid.ToIndex(placed.Position.X, placed.Position.Y)] = true;
            trial.Clear();
            trial.AddRange(layout);
            trial.Add(null!);

            // 똑같은 석판끼리는 자리를 맞바꿔도 같은 배치다. 앞선 쌍둥이보다 뒤쪽 칸만
            // 보게 해 그 순열들을 한 번씩만 만든다.
            var floor = twin[index] >= 0 && twin[index] < layout.Count
                ? problem.Grid.ToIndex(layout[twin[index]].Position.X, layout[twin[index]].Position.Y)
                : -1;

            for (var cellIndex = 0; cellIndex < cells.Count; cellIndex++)
            {
                var cell = cells[cellIndex];
                var gridIndex = problem.Grid.ToIndex(cell.X, cell.Y);
                if (taken[gridIndex]) continue;
                if (floor >= 0 && gridIndex <= floor) continue;

                foreach (var placement in placements[cellIndex])
                {
                    trial[layout.Count] = placement;
                    expanded.Add((placement, Estimate(problem, cells, trial, model), parent));
                }
            }
        }

        /// <summary>
        /// 다음 빔에 남길 것을 고른다. 점수 순으로 자르되 <b>한 부모가 빔을 통째로 차지하지
        /// 못하게</b> 한다.
        ///
        /// 그냥 상위 N 을 자르면 좋은 부분 배치 하나에서 나온 사촌들 - 석판 한 장만 옆 칸으로
        /// 옮긴 것들 - 이 빔을 메운다. 서로 거의 같은 것을 400개 들고 다음 단계로 가는 셈이라,
        /// 폭을 넓혀도 보는 넓이가 안 늘었다(빔 800 위로는 점수가 오르지 않고 1200 에서는
        /// 오히려 떨어지는 것이 그 자국이다). 부모마다 몫을 정해 두면 같은 폭으로 훨씬 많은
        /// 갈래를 들고 간다.
        ///
        /// 몫을 다 쓰고도 자리가 남으면 남은 것 중 점수 순으로 채운다 - 부모가 적을 때(첫 단계는
        /// 하나뿐이다) 빔을 비워 두지 않기 위해서다.
        /// </summary>
        private static List<List<TabletPlacement>> Select(
            List<(TabletPlacement Placement, PlacementQuality Score, int Parent)> expanded,
            List<List<TabletPlacement>> beam, SolverOptions options)
        {
            // List.Sort 는 불안정 IntroSort 라 동점 순서가 런타임 구현에 따라 달라진다.
            // 0.6.8 부터는 부모·좌표·회전 순으로 동점을 고정해 .NET/Mono 간 재현 결과를 일치시킨다.
            expanded.Sort((a, b) =>
            {
                var order = b.Score.CompareTo(a.Score);
                if (order != 0) return order;
                order = a.Parent.CompareTo(b.Parent);
                if (order != 0) return order;
                order = a.Placement.Position.Y.CompareTo(b.Placement.Position.Y);
                if (order != 0) return order;
                order = a.Placement.Position.X.CompareTo(b.Placement.Position.X);
                return order != 0 ? order : a.Placement.Rotation.CompareTo(b.Placement.Rotation);
            });
            var parents = beam.Count;

            var quota = options.BeamWidth;
            if (parents > 1 && options.ParentQuota > 0)
                quota = Math.Max(options.ParentQuota, options.BeamWidth / parents);

            var chosen = new List<List<TabletPlacement>>(Math.Min(options.BeamWidth, expanded.Count));
            var used = new Dictionary<int, int>(parents);
            var skipped = new List<(TabletPlacement Placement, PlacementQuality Score, int Parent)>();

            foreach (var entry in expanded)
            {
                if (chosen.Count >= options.BeamWidth) break;

                used.TryGetValue(entry.Parent, out var count);
                if (count >= quota)
                {
                    if (skipped.Count < options.BeamWidth) skipped.Add(entry);
                    continue;
                }

                used[entry.Parent] = count + 1;
                chosen.Add(Grow(beam[entry.Parent], entry.Placement));
            }

            for (var i = 0; i < skipped.Count && chosen.Count < options.BeamWidth; i++)
                chosen.Add(Grow(beam[skipped[i].Parent], skipped[i].Placement));

            return chosen;
        }

        private static List<TabletPlacement> Grow(List<TabletPlacement> parent, TabletPlacement placement)
        {
            var layout = new List<TabletPlacement>(parent.Count + 1);
            layout.AddRange(parent);
            layout.Add(placement);
            return layout;
        }

        /// <summary>
        /// 슬롯마다, 저와 완전히 같은 앞선 슬롯의 번호(없으면 -1).
        ///
        /// 같은 석판을 여럿 들고 있으면 빔이 순열 중복으로 낭비된다 - 자리만 맞바꾼 배치는 효과가
        /// 같아 추정치도 같으므로, 세 장이면 여섯 벌이 빔 400 자리를 나눠 먹는다. 실효 폭이 1/6 로
        /// 줄어드는 셈이다. 앞선 쌍둥이보다 뒤쪽 칸만 쓰게 하면 그중 한 벌만 남는다.
        ///
        /// 현재 배치와 직전 제안은 이 규칙을 어겨도 <see cref="SearchLayouts"/>가 후보에 직접
        /// 넣으므로 잃지 않는다.
        /// </summary>
        private static int[] Twins(PlacementProblem problem)
        {
            var twin = new int[problem.Tablets.Count];
            var seen = new Dictionary<string, int>(StringComparer.Ordinal);

            for (var index = 0; index < problem.Tablets.Count; index++)
            {
                var slot = problem.Tablets[index];

                // 회전이 잠긴 석판은 지금 각도가 곧 제 모양이라 쌍둥이 판정에 들어간다.
                var signature = string.Join("\u0001", new[]
                {
                    slot.Definition.EntityId.ToString(),
                    slot.InstanceQuery ?? slot.Definition.Query,
                    slot.InstanceConditionQuery ?? slot.Definition.ConditionQuery,
                    slot.Rotatable ? "r" : "f" + CurrentRotation(problem, slot).ToString(),
                });

                twin[index] = seen.TryGetValue(signature, out var previous) ? previous : -1;
                seen[signature] = index;
            }
            return twin;
        }

        /// <summary>
        /// 실제 효과가 다른 회전만, 지금 각도부터 세어 남긴다. 대칭 질의 석판(쌍성의 위아래 등)의
        /// 회전은 효과가 같아, 걸러내지 않으면 "회전 3 → 1" 같은 아무 일도 하지 않는 회전 지시가
        /// 나온다 - 실제 세션에서 관측됐다.
        /// </summary>
        /// <summary>지금 돌아가 있는 각도. 아직 집지 않은 석판은 0 이다.</summary>
        internal static int CurrentRotation(PlacementProblem problem, TabletSlot slot) =>
            problem.CurrentTablets.TryGetValue(slot.InstanceId, out var spot) ? spot.Rotation : 0;

        private static List<int> DistinctRotations(TabletSlot slot, int currentRotation)
        {
            if (!slot.Rotatable) return new List<int> { currentRotation };

            var rotations = new List<int>(4);
            var seen = new HashSet<string>();
            for (var step = 0; step < 4; step++)
            {
                var rotation = (currentRotation + step) % 4;
                if (seen.Add(RotationSignature(slot, rotation))) rotations.Add(rotation);
            }
            return rotations;
        }

        private static string RotationSignature(TabletSlot slot, int rotation)
        {
            var query = slot.InstanceQuery ?? slot.Definition.Query;
            var condition = slot.InstanceConditionQuery ?? slot.Definition.ConditionQuery;
            return Canonical(TabletQuery.Rotated(query, rotation)) + "|" +
                   Canonical(TabletQuery.Rotated(condition, rotation));
        }

        /// <summary>줄 순서만 다른 질의는 같은 효과다(누적이 전부 교환법칙을 탄다).</summary>
        private static string Canonical(string query)
        {
            if (string.IsNullOrEmpty(query)) return "";

            var lines = query
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .OrderBy(line => line, StringComparer.Ordinal);
            return string.Join("\n", lines);
        }

        /// <summary>
        /// 각 아티팩트가 남은 칸 중 가장 나은 칸을 고르는 빔 추정. 레벨 증가를 가치 증가로
        /// 가정하지 않는다. 이웃·지원 조건은 낙관적으로 보므로 최종 점수나 상한 보장은 아니다.
        /// </summary>
        private static PlacementQuality Estimate(
            PlacementProblem problem, List<GridPos> cells, List<TabletPlacement> layout, EstimateModel model)
        {
            var occupancy = model.Occupancy;
            occupancy.Clear();
            foreach (var placement in layout) occupancy.Take(placement.Position);
            var result = model.Simulation;
            TabletSimulator.RunInto(layout, problem.FixedTablets, occupancy, result, problem.EffectsFor(null));

            var used = model.Used;
            var groups = model.Groups;
            var groupCount = 0;
            // 같은 효과의 칸은 레벨 표를 한 번만 비교한다. 남은 현재·직전 자리는 별도로 보존한다.
            for (var index = 0; index < cells.Count; index++)
            {
                var cell = cells[index];
                used[index] = !occupancy.HasCharm(cell);
                model.GroupByCell[index] = -1;
                if (used[index]) continue;
                result.Read(cell, out var level, out var multiplier, out var disabled, out var ignore);
                var left = model.HasScales && ScalesPosition.IsLeft(cell);
                var group = 0;
                while (group < groupCount && (groups[group].Level != level || groups[group].Multiplier != multiplier ||
                    groups[group].Disabled != disabled || groups[group].Ignore != ignore || groups[group].Left != left)) group++;
                if (group == groupCount)
                {
                    groups[groupCount++] = new EstimateGroup
                    {
                        Cell = cell,
                        Level = level,
                        Multiplier = multiplier,
                        Disabled = disabled,
                        Ignore = ignore,
                        Left = left,
                        Unsafe = disabled || SimulationResult.Scaled(level, multiplier) < 0
                    };
                }
                model.Members[group * model.Stride + groups[group].Count++] = index;
                model.GroupByCell[index] = group;
            }
            // 이동 비용(PlacementQuality.MoveCost)은 여기서 세지 않는다. 빔 캐시의 열쇠에 지금 자리가 없어, 어림이 지금
            // 자리에 따라 달라지면 캐시를 쓴 답과 새로 푼 답이 갈린다. 지금·직전 배치는 늘 후보로 들어가고 비용은 배정·
            // 다듬기·최종 비교가 센다.
            double total = 0, familiarity = Familiarity(problem, layout);
            int missing = 0, unheld = 0, unpreserved = 0, unsafeEmpty = 0, waste = 0;
            for (var rank = 0; rank < model.Items.Length; rank++)
            {
                var charm = model.Items[rank];
                var selected = -1;
                var best = default(PlacementQuality);
                var current = model.Current[rank];
                var planned = model.Planned[rank];
                var values = model.ScaledValueByRank[rank];
                var side = model.Side[rank];
                bool required = model.Required[rank], preserved = model.Preserved[rank];
                bool dormant = charm.IsDormant, held = charm.Held, wastes = !charm.IsFiller && !charm.IsDormant;
                int enchant = charm.Enchant, worthCap = charm.WorthLevelCap;
                for (var group = 0; group < groupCount; group++)
                {
                    ref var entry = ref groups[group];
                    while (entry.Head < entry.Count && used[model.Members[group * model.Stride + entry.Head]]) entry.Head++;
                    if (entry.Head == entry.Count) continue;
                    var index = current >= 0 && !used[current] && model.GroupByCell[current] == group ? current :
                        planned >= 0 && !used[planned] && model.GroupByCell[planned] == group ? planned :
                        model.Members[group * model.Stride + entry.Head];
                    var level = SimulationResult.Scaled(entry.Level + enchant, entry.Multiplier);
                    var active = !entry.Disabled && level >= 0 && !dormant;
                    // 값은 표에 이미 눈금을 씌웠으므로 눈금 0 으로 넘긴다.
                    var quality = new PlacementQuality((required && !active ? 1 : 0) +
                        (side == ScalesSide.Any || side == ScalesSide.Left == entry.Left ? 0 : 1),
                        preserved && !active ? 1 : 0, held && !entry.Ignore ? 1 : 0, 0, 0, 0,
                        active ? values[Math.Min(level, model.LevelCap)] : 0,
                        entry.Unsafe ? -1 : 0, wastes ? Math.Max(0, level - worthCap) : 0,
                        (index == current ? 1 : 0) + (index == planned ? PlanBonus : 0), 0);
                    if (selected >= 0)
                    {
                        var order = quality.CompareTo(best);
                        if (order < 0 || order == 0 && index >= selected) continue;
                    }
                    best = quality;
                    selected = index;
                }
                if (selected < 0)
                {
                    if (RequiresUse(problem, charm)) missing++;
                    if (ScalesPosition.Required(problem, charm)) missing++;
                    if (charm.Held) unheld++;
                    if (Preserve(charm)) unpreserved++;
                    continue;
                }
                used[selected] = true;
                total += best.Value;
                missing += best.RetentionFailures;
                unheld += best.HoldFailures;
                unpreserved += best.ActivationFailures;
                waste += best.Waste;
                familiarity += best.Familiarity;
            }
            for (var index = 0; index < cells.Count; index++)
                if (!used[index] && groups[model.GroupByCell[index]].Unsafe) unsafeEmpty++;
            return new PlacementQuality(
                missing, unpreserved, unheld, 0, 0, 0, total, unsafeEmpty, waste, familiarity, problem.Scale.ScoreStep);
        }

        private static Arrangement Evaluate(
            PlacementProblem problem, List<GridPos> cells, List<TabletPlacement> layout, SolverOptions options,
            bool polish = false, HashSet<GridPos>? reservedEmpty = null, int? forcedCharm = null, GridPos forcedCell = default,
            IReadOnlyDictionary<int, GridPos>? seed = null)
        {
            var usable = reservedEmpty is null ? cells : cells.Where(cell => !reservedEmpty.Contains(cell)).ToList();
            var occupancy = OptimisticOccupancy(usable, layout, problem);
            var taken = new HashSet<GridPos>(layout.Select(p => p.Position));
            var free = usable.Where(cell => !taken.Contains(cell)).ToList();

            Dictionary<int, GridPos> positions = new Dictionary<int, GridPos>();
            Dictionary<GridPos, CharmSlot>? neighbors = null;
            // 아직 배정이 없어 콤보 각인은 지금 수로 둔다. 배정이 나오면 그 배치의 수로 다시 푼다.
            SimulationResult result = TabletSimulator.Run(WithFixed(problem, layout), occupancy, problem.Grid, problem.EffectsFor(null));

            // 석판을 다듬을 때 이미 찾은 이웃 관계에서 이어 간다. 충돌하는 배치는 새 배정으로 푼다.
            if (seed is not null && SeedFits(problem, seed, free, forcedCharm, forcedCell))
            {
                positions = seed.ToDictionary(pair => pair.Key, pair => pair.Value);
                occupancy = OccupancyFrom(layout, positions, problem);
                neighbors = CharmsByCell(problem, positions);
                result = TabletSimulator.Run(WithFixed(problem, layout), occupancy, problem.Grid, problem.EffectsFor(neighbors));
            }

            var bestPositions = positions;
            var bestOccupancy = occupancy;
            var bestResult = result;
            var bestScore = new PlacementQuality(int.MaxValue, int.MaxValue, int.MaxValue,
                0, 0, 0, double.NegativeInfinity, int.MaxValue, int.MaxValue, 0, problem.Scale.ScoreStep);
            if (neighbors is not null)
                bestScore = ScoreOf(problem, layout, positions, occupancy, result, neighbors);

            for (var iteration = 0; iteration < options.FixpointIterations; iteration++)
            {
                var next = Assign(problem, free, result, occupancy, neighbors, forcedCharm, forcedCell);
                if (SamePositions(positions, next)) break;

                positions = next;
                occupancy = OccupancyFrom(layout, positions, problem);
                neighbors = CharmsByCell(problem, positions);

                // 배정이 바뀔 때마다 그 배치 기준으로 다시 시뮬레이션한다. 반복이 소진돼 수렴하지
                // 못하고 빠져나가도, result 는 언제나 마지막 positions 와 같은 상태를 보고 있어야
                // 보고되는 점수가 실제 배치의 점수가 된다.
                result = TabletSimulator.Run(WithFixed(problem, layout), occupancy, problem.Grid, problem.EffectsFor(neighbors));

                // 조건부 아티팩트는 배정과 조건이 서로 물려 2주기로 진동할 수 있고, 반복이 나쁜
                // 쪽 위상에서 끝날 수 있다. 마지막을 그대로 돌려주면 같은 판의 점수가 폴링마다
                // 달라져 이긴 석판 배치가 뒤바뀐다. 그래서 지나온 것 중 최선을 들고 있는다.
                var score = ScoreOf(problem, layout, positions, occupancy, result, neighbors);
                if (score.CompareTo(bestScore) <= 0) continue;

                bestScore = score;
                bestPositions = positions;
                bestOccupancy = occupancy;
                bestResult = result;
            }

            var current = problem.CurrentCharms;
            if (problem.Charms.All(charm => current.ContainsKey(charm.InstanceId)) &&
                current.Count == problem.Charms.Count && current.Values.Distinct().Count() == current.Count &&
                // 못 옮기는 아이템의 칸은 free 에 없다. 그것 때문에 지금 배치와의 비교를 통째로
                // 건너뛰면 "지금 자리를 지키는 쪽이 낫다" 는 답이 사라진다.
                problem.Charms.All(charm => charm.Immovable || free.Contains(current[charm.InstanceId])) &&
                (!forcedCharm.HasValue || current[forcedCharm.Value] == forcedCell))
            {
                var currentOccupancy = OccupancyFrom(layout, current, problem);
                var currentNeighbors = CharmsByCell(problem, current);
                var currentResult = TabletSimulator.Run(
                    WithFixed(problem, layout), currentOccupancy, problem.Grid, problem.EffectsFor(currentNeighbors));
                var currentScore = ScoreOf(problem, layout, current, currentOccupancy, currentResult, currentNeighbors);
                if (currentScore.CompareTo(bestScore) > 0)
                {
                    bestPositions = new Dictionary<int, GridPos>(current);
                    bestOccupancy = currentOccupancy;
                    bestResult = currentResult;
                }
            }
            if (polish)
            {
                Polish(problem, layout, free, bestPositions, ref bestOccupancy, ref bestResult, options);
            }
            else if (problem.Charms.Any(charm => (charm.Retained || Preserve(charm)) && DirectedCharmSupport.HasConnection(charm)))
            {
                for (var pass = 0; pass < options.PolishPasses; pass++)
                {
                    var bestNeighbors = CharmsByCell(problem, bestPositions);
                    if (!problem.Charms.Any(charm => (charm.Retained || Preserve(charm)) && DirectedCharmSupport.HasConnection(charm) &&
                        (!bestPositions.TryGetValue(charm.InstanceId, out var position) ||
                         !CanUse(problem, charm, position, bestResult, bestOccupancy, bestNeighbors)))) break;
                    if (!PolishSupportPairs(problem, layout, free, bestPositions, ref bestOccupancy,
                        ref bestResult, options, forcedCharm, forcedCell)) break;
                }
            }
            return Describe(problem, layout, bestPositions, bestOccupancy, bestResult);
        }

        private static bool SeedFits(
            PlacementProblem problem, IReadOnlyDictionary<int, GridPos> seed, List<GridPos> free,
            int? forcedCharm, GridPos forcedCell)
        {
            if (seed.Count != problem.Charms.Count || seed.Values.Distinct().Count() != seed.Count) return false;
            foreach (var charm in problem.Charms)
            {
                if (!seed.TryGetValue(charm.InstanceId, out var cell) || !problem.Grid.Contains(cell)) return false;
                if (charm.Immovable)
                {
                    if (!problem.CurrentCharms.TryGetValue(charm.InstanceId, out var pinned) || cell != pinned) return false;
                }
                else if (!free.Contains(cell)) return false;
            }
            return !forcedCharm.HasValue || seed[forcedCharm.Value] == forcedCell;
        }

        /// <summary>
        /// 수렴한 배정을 자리 맞바꾸기로 마지막까지 밀어 본다. <see cref="Assign"/>의 비용이 직전
        /// 반복의 이웃을 보고 매겨지는 근사라, 이웃에 기대는 아티팩트가 섞이면 배정기 혼자서는
        /// 못 넘는 언덕이 생긴다 - 북향의 침 두 개를 한 아티팩트 아래로 쌓는 것 같은 수는 두
        /// 아티팩트가 동시에 움직여야 좋아지기 때문이다.
        ///
        /// 교환 후보의 점유와 석판 효과를 다시 계산한 뒤 받아들인다. 이전 배치의 조건으로
        /// 채점하면 조건부 석판·아티팩트의 활성 상태와 사용 유지 조건을 잘못 판단한다.
        /// </summary>
        private static void Polish(
            PlacementProblem problem, List<TabletPlacement> layout, List<GridPos> free,
            Dictionary<int, GridPos> positions, ref GridOccupancy occupancy, ref SimulationResult result,
            SolverOptions options)
        {
            if (positions.Count == 0 || free.Count == 0) return;

            var byCell = CharmsByCell(problem, positions);
            var familiarity = Familiarity(problem, layout);
            var score = ScoreOf(problem, layout, positions, occupancy, result, byCell, familiarity);

            // 교환마다 새로 짓던 점유와 효과 행렬을 여기 한 벌만 두고 바뀐 칸만 고쳐 쓴다.
            var scratch = new PolishScratch(problem, layout, options.VerifyIncrementalPolish);
            scratch.Reset(layout, positions);
            var scoring = new PolishScoring(problem);
            scoring.Prime();
            score = ScoreOf(problem, layout, positions, occupancy, result, byCell, familiarity, scoring);

            for (var pass = 0; pass < options.PolishPasses; pass++)
            {
                options.Cancellation.ThrowIfCancellationRequested();

                var moved = false;
                foreach (var charm in problem.Charms)
                {
                    if (charm.Immovable) continue;
                    if (!positions.TryGetValue(charm.InstanceId, out var from)) continue;

                    foreach (var to in free)
                    {
                        if (to == from) continue;

                        byCell.TryGetValue(to, out var occupant);
                        Move(positions, byCell, charm, from, occupant, to);

                        var trialResult = scratch.Swap(from, occupant, to, charm, layout, positions, byCell);
                        scoring.Begin(from, to, scratch.MatrixChanged);
                        var trial = ScoreOf(
                            problem, layout, positions, scratch.Occupancy, trialResult, byCell, familiarity, scoring);
                        if (options.VerifyIncrementalPolish) VerifyScoring(
                            problem, layout, positions, scratch.Occupancy, trialResult, byCell, familiarity, trial);
                        if (trial.CompareTo(score) > 0)
                        {
                            // 호출자에게 넘기는 것은 작업 공간이 아니라 새로 지은 것이다.
                            occupancy = OccupancyFrom(layout, positions, problem);
                            result = TabletSimulator.Run(
                                WithFixed(problem, layout), occupancy, problem.Grid, problem.EffectsFor(byCell));
                            scratch.Accept();
                            // 정착한 행렬이 달라졌을 수 있다. 기억해 둔 것은 통째로 버린다.
                            scoring.Forget();
                            score = trial;
                            moved = true;
                            from = to;
                            continue;
                        }
                        Move(positions, byCell, charm, to, occupant, from);
                        scratch.Undo(from, occupant, to, charm);

                        if (occupant is not null && !occupant.Immovable && TryEject(
                            problem, layout, free, positions, byCell, charm, from, occupant, to, familiarity,
                            ref score, ref occupancy, ref result))
                        {
                            scratch.Reset(layout, positions);
                            scoring.Forget();
                            scoring.Prime();
                            score = ScoreOf(problem, layout, positions, occupancy, result, byCell, familiarity, scoring);
                            moved = true;
                            from = to;
                        }
                    }
                }
                if (PolishSupportPairs(problem, layout, free, positions, ref occupancy, ref result, options))
                {
                    moved = true;
                    byCell = CharmsByCell(problem, positions);
                    scratch.Reset(layout, positions);
                    scoring.Forget();
                    scoring.Prime();
                    score = ScoreOf(problem, layout, positions, occupancy, result, byCell, familiarity, scoring);
                }
                if (!moved) return;
            }
        }

        /// <summary>
        /// 맞바꾸기가 진 자리에서 <b>밀려나는 쪽을 빈칸으로 보내는</b> 수. 맞바꾸면 밀려난 아티팩트가
        /// 옮긴 쪽의 옛 칸에서 꺼져 활성 보호에 걸리는데, 빈칸 하나를 거치면 둘 다 켜진 채 좋아지는
        /// 경우다(제보 <c>008cffa4</c>: ★★★ 자물쇠를 조건 무시 칸으로, 그 칸의 당근을 빈 꼭대기 칸으로).
        /// 한 칸 이동이나 맞바꾸기로는 중간 배치가 늘 나빠 닿지 못한다.
        ///
        /// 그 모양일 때만 시도한다 - 옮기는 쪽이 지금 결과로 어림해 나아지고, 밀려나는 쪽이 지금 칸에서는
        /// 쓰이는데 옛 칸에서는 못 쓰이며, 쓰일 수 있는 빈칸이 있을 때다. 빈칸은 그중 어림값이 가장 큰
        /// 하나로 정하고, 받아들일지는 다시 시뮬레이션한 판을 정확히 채점해 정한다. 조건을 좁히지 않으면
        /// 정확한 채점이 시도마다 판을 새로 지어 조언 시간이 3할 넘게 늘었다.
        /// </summary>
        private static bool TryEject(
            PlacementProblem problem, List<TabletPlacement> layout, List<GridPos> free,
            Dictionary<int, GridPos> positions, Dictionary<GridPos, CharmSlot> byCell,
            CharmSlot charm, GridPos from, CharmSlot occupant, GridPos to, double familiarity,
            ref PlacementQuality score, ref GridOccupancy occupancy, ref SimulationResult result)
        {
            if (occupant.IsFiller ||
                !CanUse(problem, occupant, to, result, occupancy, byCell) ||
                CanUse(problem, occupant, from, result, occupancy, byCell) ||
                Objective(problem, charm, to, result, occupancy, byCell) <=
                Objective(problem, charm, from, result, occupancy, byCell)) return false;

            var found = false;
            GridPos exit = default;
            var exitValue = double.NegativeInfinity;
            foreach (var cell in free)
            {
                if (cell == from || cell == to || byCell.ContainsKey(cell) ||
                    !CanUse(problem, occupant, cell, result, occupancy, byCell)) continue;
                var value = Objective(problem, occupant, cell, result, occupancy, byCell);
                if (found && value <= exitValue) continue;
                found = true;
                exit = cell;
                exitValue = value;
            }
            if (!found) return false;

            positions[occupant.InstanceId] = exit;
            positions[charm.InstanceId] = to;
            byCell.Remove(from);
            byCell[to] = charm;
            byCell[exit] = occupant;
            var trialOccupancy = OccupancyFrom(layout, positions, problem);
            var trialResult = TabletSimulator.Run(
                WithFixed(problem, layout), trialOccupancy, problem.Grid, problem.EffectsFor(byCell));
            var trial = ScoreOf(problem, layout, positions, trialOccupancy, trialResult, byCell, familiarity);
            if (trial.CompareTo(score) > 0)
            {
                occupancy = trialOccupancy;
                result = trialResult;
                score = trial;
                return true;
            }

            positions[occupant.InstanceId] = to;
            positions[charm.InstanceId] = from;
            byCell.Remove(exit);
            byCell[to] = occupant;
            byCell[from] = charm;
            return false;
        }

        /// <summary>
        /// 지원 아티팩트와 대상을 사슬째 함께 옮겨 본다. 시도는 배치를 제자리에서 고쳤다 되돌리고,
        /// 효과 행렬과 채점은 <see cref="Polish"/>와 같은 작업 공간으로 바뀐 칸만 다시 본다.
        /// </summary>
        private static bool PolishSupportPairs(
            PlacementProblem problem, List<TabletPlacement> layout, List<GridPos> free,
            Dictionary<int, GridPos> positions, ref GridOccupancy occupancy, ref SimulationResult result,
            SolverOptions options, int? forcedCharm = null, GridPos forcedCell = default)
        {
            var helpers = problem.Charms.Where(charm => !charm.IsFiller && !charm.IsDormant && !charm.Immovable &&
                DirectedCharmSupport.HasConnection(charm) && positions.ContainsKey(charm.InstanceId)).ToList();
            if (helpers.Count == 0) return false;
            var targets = problem.Charms.Where(charm => !charm.IsFiller && !charm.IsDormant && !charm.Immovable &&
                positions.ContainsKey(charm.InstanceId)).ToList();
            if (targets.Count == 0) return false;
            var available = new HashSet<GridPos>(free);
            var work = new SupportWork(problem, layout, positions, occupancy, result, options, forcedCharm, forcedCell);
            var byCell = work.ByCell;
            var destinations = new Dictionary<int, GridPos>();
            var distinct = new HashSet<GridPos>();
            var moved = false;
            foreach (var helper in helpers)
            {
                var support = DirectedCharmSupport.Offset(helper);
                foreach (var target in targets)
                {
                    if (!DirectedCharmSupport.Accepts(helper, target)) continue;
                    HashSet<CharmSlot>? connected = null;
                    var pinned = false;
                    foreach (var cell in free)
                    {
                        options.Cancellation.ThrowIfCancellationRequested();
                        var targetCell = cell.Offset(support.X, support.Y);
                        if (cell == targetCell || !available.Contains(targetCell)) continue;
                        if (positions[helper.InstanceId] == cell && positions[target.InstanceId] == targetCell) continue;
                        if (connected is null)
                        {
                            connected = new HashSet<CharmSlot> { target };
                            bool expanded;
                            do
                            {
                                expanded = false;
                                foreach (var other in helpers)
                                {
                                    if (other == helper) continue;
                                    var direction = DirectedCharmSupport.Offset(other);
                                    var adjacent = positions[other.InstanceId].Offset(direction.X, direction.Y);
                                    if (!byCell.TryGetValue(adjacent, out var existingTarget) ||
                                        existingTarget == helper || !DirectedCharmSupport.Accepts(other, existingTarget)) continue;
                                    if (!connected.Contains(other) && !connected.Contains(existingTarget)) continue;
                                    expanded |= connected.Add(other);
                                    expanded |= connected.Add(existingTarget);
                                }
                            } while (expanded);
                            // 사슬은 통째로 옮긴다. 못 박힌 것이 끼면 이 대상으로는 옮길 수 없다.
                            pinned = connected.Any(other => other.Immovable);
                        }
                        if (pinned) break;
                        destinations.Clear();
                        destinations[target.InstanceId] = targetCell;
                        var origin = positions[target.InstanceId];
                        foreach (var other in connected)
                        {
                            var previous = positions[other.InstanceId];
                            destinations[other.InstanceId] = targetCell.Offset(previous.X - origin.X, previous.Y - origin.Y);
                        }
                        connected.Add(helper);
                        destinations[helper.InstanceId] = cell;
                        if (!Distinct(destinations, available, distinct)) continue;
                        if (!work.TryMove(helper, connected, destinations, ref occupancy, ref result)) continue;
                        connected = null;
                        moved = true;
                    }
                }
            }
            return moved | PolishLiftInsertions(work, helpers, available, distinct, ref occupancy, ref result);
        }

        /// <summary>
        /// 돌파의 나침반을 침과 그 위 칸 사이에 끼워 본다. 침과 그 아래 사슬을 한 칸씩 내리고, 그 자리가 없거나
        /// 나아지지 않으면 침 위의 사슬을 한 칸 올린다 - 침이 가방 맨 아랫줄에 있으면 내릴 칸이 없다.
        /// 돌파는 아래 침이 있어야 값어치가 생기고(<see cref="LiftWorth"/>) 침은 돌파가 없어도 같은 몫을 받으므로,
        /// 한 아티팩트씩 옮기거나 지원과 대상을 짝지어 옮기는 수로는 중간 배치가 나아지지 않아 닿지 못한다 -
        /// 지정 대상 바로 밑의 침 사이로 들어가는 것이 그 예다.
        /// </summary>
        private static bool PolishLiftInsertions(
            SupportWork work, List<CharmSlot> helpers, HashSet<GridPos> available, HashSet<GridPos> distinct,
            ref GridOccupancy occupancy, ref SimulationResult result)
        {
            var lifters = helpers.Where(charm => Compass.Lifts(charm.Definition)).ToList();
            if (lifters.Count == 0) return false;

            var positions = work.Positions;
            var destinations = new Dictionary<int, GridPos>();
            var moved = false;
            foreach (var lifter in lifters)
            {
                var lift = Compass.PrimaryOffset(lifter.Definition);
                foreach (var needle in helpers)
                {
                    work.Options.Cancellation.ThrowIfCancellationRequested();
                    if (needle == lifter || !Compass.Is(needle.Definition) || !PositionalWorth.IsNeedle(needle.Definition)) continue;
                    var needleCell = positions[needle.InstanceId];
                    var up = Compass.PrimaryOffset(needle.Definition);
                    var parentCell = needleCell.Offset(up.X, up.Y);
                    if (!work.ByCell.TryGetValue(parentCell, out var parent) || parent == lifter) continue;

                    var lifterCell = parentCell.Offset(-lift.X, -lift.Y);
                    var shift = (X: lifterCell.X - up.X - needleCell.X, Y: lifterCell.Y - up.Y - needleCell.Y);
                    var hanging = Hanging(work, helpers, needle);
                    if (hanging.Contains(lifter) || hanging.Any(other => other.Immovable)) hanging.Clear();

                    if (TryShifted(work, lifter, lifterCell, hanging, shift, available, distinct, destinations, ref occupancy, ref result))
                    {
                        moved = true;
                        continue;
                    }

                    var above = Above(work, parent);
                    if (above.Contains(lifter) || above.Contains(needle) || above.Any(other => other.Immovable)) continue;
                    if (TryShifted(work, lifter, parentCell, above, lift, available, distinct, destinations, ref occupancy, ref result))
                        moved = true;
                }
            }
            return moved;
        }

        private static bool TryShifted(
            SupportWork work, CharmSlot lifter, GridPos lifterCell, HashSet<CharmSlot> shifted, (int X, int Y) shift,
            HashSet<GridPos> available, HashSet<GridPos> distinct, Dictionary<int, GridPos> destinations,
            ref GridOccupancy occupancy, ref SimulationResult result)
        {
            if (shifted.Count == 0) return false;
            destinations.Clear();
            foreach (var other in shifted)
                destinations[other.InstanceId] = work.Positions[other.InstanceId].Offset(shift.X, shift.Y);
            destinations[lifter.InstanceId] = lifterCell;
            if (!Distinct(destinations, available, distinct)) return false;

            var moving = new HashSet<CharmSlot>(shifted) { lifter };
            return work.TryMove(lifter, moving, destinations, ref occupancy, ref result);
        }

        /// <summary>이 칸의 아티팩트와, 그것이 나침반이면 첫 부모 방향으로 이어지는 위 사슬 전부.</summary>
        private static HashSet<CharmSlot> Above(SupportWork work, CharmSlot bottom)
        {
            var above = new HashSet<CharmSlot>();
            var current = bottom;
            while (above.Add(current) && Compass.Is(current.Definition))
            {
                var up = Compass.PrimaryOffset(current.Definition);
                if (!work.ByCell.TryGetValue(work.Positions[current.InstanceId].Offset(up.X, up.Y), out var next)) break;
                current = next;
            }
            return above;
        }

        /// <summary>이 나침반과 그 아래로 매달린 지원 사슬 전부.</summary>
        private static HashSet<CharmSlot> Hanging(SupportWork work, List<CharmSlot> helpers, CharmSlot top)
        {
            var hanging = new HashSet<CharmSlot> { top };
            bool expanded;
            do
            {
                expanded = false;
                foreach (var other in helpers)
                {
                    if (hanging.Contains(other)) continue;
                    var direction = DirectedCharmSupport.Offset(other);
                    var adjacent = work.Positions[other.InstanceId].Offset(direction.X, direction.Y);
                    if (work.ByCell.TryGetValue(adjacent, out var above) && hanging.Contains(above) &&
                        DirectedCharmSupport.Accepts(other, above))
                        expanded |= hanging.Add(other);
                }
            } while (expanded);
            return hanging;
        }

        /// <summary>
        /// 사슬째 옮기는 수들이 함께 쓰는 작업 공간. 시도는 배치를 제자리에서 고쳤다 되돌리고, 효과 행렬과
        /// 채점은 <see cref="Polish"/>와 같은 작업 공간으로 바뀐 칸만 다시 본다.
        /// </summary>
        private sealed class SupportWork
        {
            private readonly PlacementProblem _problem;
            private readonly List<TabletPlacement> _layout;
            private readonly double _familiarity;
            private readonly PolishScratch _scratch;
            private readonly PolishScoring _scoring;
            private readonly SupportTrial _trial = new SupportTrial();
            private readonly int? _forcedCharm;
            private readonly GridPos _forcedCell;
            private PlacementQuality _score;

            public SupportWork(
                PlacementProblem problem, List<TabletPlacement> layout, Dictionary<int, GridPos> positions,
                GridOccupancy occupancy, SimulationResult result, SolverOptions options,
                int? forcedCharm, GridPos forcedCell)
            {
                _problem = problem;
                _layout = layout;
                Positions = positions;
                Options = options;
                _forcedCharm = forcedCharm;
                _forcedCell = forcedCell;
                ByCell = CharmsByCell(problem, positions);
                _familiarity = Familiarity(problem, layout);
                _scratch = new PolishScratch(problem, layout, options.VerifyIncrementalPolish);
                _scratch.Reset(layout, positions);
                _scoring = new PolishScoring(problem);
                _scoring.Prime();
                _score = ScoreOf(problem, layout, positions, occupancy, result, ByCell, _familiarity, _scoring);
            }

            public Dictionary<int, GridPos> Positions { get; }
            public Dictionary<GridPos, CharmSlot> ByCell { get; }
            public SolverOptions Options { get; }

            /// <summary>
            /// <paramref name="moving"/> 를 <paramref name="destinations"/> 로 옮겨 보고 나아지면 남긴다. 밀려난
            /// 아이템은 교환으로 보존한다.
            /// </summary>
            public bool TryMove(
                CharmSlot helper, HashSet<CharmSlot> moving, Dictionary<int, GridPos> destinations,
                ref GridOccupancy occupancy, ref SimulationResult result)
            {
                _trial.Begin();
                foreach (var other in moving)
                    _trial.Move(Positions, ByCell, other, destinations[other.InstanceId]);
                if (_forcedCharm.HasValue && Positions[_forcedCharm.Value] != _forcedCell)
                {
                    _trial.Undo(Positions, ByCell);
                    return false;
                }
                var trialResult = _scratch.Apply(_trial.Touched, _layout, Positions, ByCell);
                var trialOccupancy = _scratch.Occupancy;
                if (!CanUse(_problem, helper, Positions[helper.InstanceId], trialResult, trialOccupancy, ByCell) ||
                    BrokenSupport(_problem, moving, Positions, trialResult, trialOccupancy, ByCell))
                {
                    _trial.Undo(Positions, ByCell);
                    _scratch.Undo(_trial.Touched, ByCell);
                    return false;
                }
                _scoring.Begin(_trial.Touched, _scratch.MatrixChanged);
                var quality = ScoreOf(
                    _problem, _layout, Positions, trialOccupancy, trialResult, ByCell, _familiarity, _scoring);
                if (Options.VerifyIncrementalPolish) VerifyScoring(
                    _problem, _layout, Positions, trialOccupancy, trialResult, ByCell, _familiarity, quality);
                if (quality.CompareTo(_score) <= 0)
                {
                    _trial.Undo(Positions, ByCell);
                    _scratch.Undo(_trial.Touched, ByCell);
                    return false;
                }
                // 호출자에게 넘기는 것은 작업 공간이 아니라 새로 지은 것이다.
                occupancy = OccupancyFrom(_layout, Positions, _problem);
                result = TabletSimulator.Run(
                    WithFixed(_problem, _layout), occupancy, _problem.Grid, _problem.EffectsFor(ByCell));
                _scratch.Accept();
                _scoring.Forget();
                _score = quality;
                return true;
            }
        }

        private static bool Distinct(Dictionary<int, GridPos> destinations, HashSet<GridPos> available, HashSet<GridPos> seen)
        {
            seen.Clear();
            foreach (var destination in destinations.Values)
                if (!available.Contains(destination) || !seen.Add(destination)) return false;
            return true;
        }

        private static bool BrokenSupport(
            PlacementProblem problem, HashSet<CharmSlot> connected, Dictionary<int, GridPos> positions,
            SimulationResult result, GridOccupancy occupancy, Dictionary<GridPos, CharmSlot> byCell)
        {
            foreach (var other in connected)
                if (DirectedCharmSupport.HasConnection(other) &&
                    !DirectedCharmSupport.IsConnected(other, positions[other.InstanceId], result, problem.Grid, occupancy, byCell))
                    return true;
            return false;
        }

        /// <summary>
        /// 여러 아티팩트를 차례로 옮기고 그대로 되돌릴 수 있게 처음 상태를 적어 두는 자리. 옮기는 동안
        /// 주인이 바뀌었을 수 있는 칸을 <see cref="Touched"/>로 모은다.
        /// </summary>
        private sealed class SupportTrial
        {
            private readonly List<(int Id, GridPos Position)> _positions = new List<(int, GridPos)>();
            private readonly List<(GridPos Cell, CharmSlot? Charm)> _cells = new List<(GridPos, CharmSlot?)>();

            public List<GridPos> Touched { get; } = new List<GridPos>();

            public void Begin()
            {
                _positions.Clear();
                _cells.Clear();
                Touched.Clear();
            }

            public void Move(
                Dictionary<int, GridPos> positions, Dictionary<GridPos, CharmSlot> byCell, CharmSlot charm, GridPos to)
            {
                var from = positions[charm.InstanceId];
                byCell.TryGetValue(to, out var occupant);
                Remember(positions, charm.InstanceId);
                if (occupant is not null) Remember(positions, occupant.InstanceId);
                Remember(byCell, from);
                Remember(byCell, to);
                PlacementSolver.Move(positions, byCell, charm, from, occupant, to);
            }

            public void Undo(Dictionary<int, GridPos> positions, Dictionary<GridPos, CharmSlot> byCell)
            {
                foreach (var (cell, charm) in _cells)
                {
                    if (charm is null) byCell.Remove(cell);
                    else byCell[cell] = charm;
                }
                foreach (var (id, position) in _positions) positions[id] = position;
            }

            private void Remember(Dictionary<int, GridPos> positions, int id)
            {
                foreach (var (known, _) in _positions)
                    if (known == id) return;
                _positions.Add((id, positions[id]));
            }

            private void Remember(Dictionary<GridPos, CharmSlot> byCell, GridPos cell)
            {
                if (Touched.Contains(cell)) return;
                Touched.Add(cell);
                byCell.TryGetValue(cell, out var charm);
                _cells.Add((cell, charm));
            }
        }

        /// <summary>
        /// <paramref name="charm"/>을 <paramref name="to"/>로 옮기고, 거기 있던 것이 있으면 자리를
        /// 맞바꾼다. 되돌리기도 같은 호출이라 후보마다 사전을 새로 만들지 않는다.
        /// </summary>
        private static void Move(
            Dictionary<int, GridPos> positions, Dictionary<GridPos, CharmSlot> byCell,
            CharmSlot charm, GridPos from, CharmSlot? occupant, GridPos to)
        {
            positions[charm.InstanceId] = to;
            byCell[to] = charm;

            if (occupant is null) byCell.Remove(from);
            else
            {
                positions[occupant.InstanceId] = from;
                byCell[from] = occupant;
            }
        }

        /// <summary>
        /// <see cref="Describe"/>가 매기는 <see cref="Arrangement.Preference"/>와 같은 값. 반복마다
        /// 견주기만 하면 되므로 격자와 목록까지 짓지 않는다 - 후보 배치마다 도는 자리라 그 할당이
        /// 그대로 GC 부담이 된다.
        /// </summary>
        /// <param name="layoutFamiliarity">
        /// <see cref="Familiarity"/>는 배치만 보므로 <see cref="Polish"/>의 교환 수만 번 동안
        /// 같은 값이다. 미리 잰 것이 있으면 받는다.
        /// </param>
        private static PlacementQuality ScoreOf(
            PlacementProblem problem, List<TabletPlacement> layout, Dictionary<int, GridPos> positions,
            GridOccupancy occupancy, SimulationResult result, Dictionary<GridPos, CharmSlot>? neighbors,
            double? layoutFamiliarity = null, PolishScoring? reuse = null)
        {
            var familiarity = layoutFamiliarity ?? Familiarity(problem, layout);
            double score = 0;
            int missing = 0, unpreserved = 0, unheld = 0, waste = 0, unsafeEmpty = 0, supportMatches = 0;
            var designated = problem.DesignatedTargets.Count > 0;
            List<string>? categories = null;
            if (problem.PriorityCategories.Count > 0 && neighbors is not null)
            {
                categories = _scoreCategories ??= new List<string>();
                categories.Clear();
            }
            var comboMatches = 0;
            double comboProgress = 0;
            for (var index = 0; index < problem.Charms.Count; index++)
            {
                var charm = problem.Charms[index];
                if (reuse is null || !reuse.Reuse(index, positions, out var part))
                {
                    part = ScoreCharm(problem, charm, positions, result, occupancy, neighbors);
                    reuse?.Store(index, positions, part);
                }

                missing += part.Missing;
                unpreserved += part.Unpreserved;
                unheld += part.Unheld;
                if (!part.Placed) continue;

                score += part.Value;
                familiarity += part.Anchors;
                waste += part.Waste;
                if (categories is not null && !charm.IsFiller && PriorityPlacement.Applies(charm.Definition) &&
                    PriorityPlacement.Contribute(problem, charm, true, positions[charm.InstanceId],
                        neighbors!, new CharmActivity(result, problem.Grid, occupancy), categories, ref comboProgress))
                    comboMatches++;
                if (designated && !part.Inactive && (DirectedCharmSupport.Strengthens(charm)
                        ? DirectedCharmSupport.ConnectedTarget(charm, positions[charm.InstanceId], result, problem.Grid,
                            occupancy, neighbors, out var linked) && linked.IsSupportTarget
                        : DirectedCharmSupport.LiftsDesignatedTarget(charm, positions[charm.InstanceId], result,
                            problem.Grid, occupancy, neighbors))) supportMatches++;
            }
            for (var index = 0; index < problem.Grid.Storage; index++)
            {
                var cell = problem.Grid.ToPosition(index);
                if (!occupancy.HasItem(cell) && Unsafe(cell, result)) unsafeEmpty++;
            }
            score -= CriticalCap.Penalty(problem, positions, result, occupancy);
            score += PlacementQuality.KeptWorth(familiarity);
            // 재료를 잃는 것은 사용 유지를 어긴 것과 같은 무게로 본다.
            missing += CombineRecipes.Count(problem, positions);
            return new PlacementQuality(missing, unpreserved, unheld, comboMatches,
                comboProgress, supportMatches, score, unsafeEmpty, waste, familiarity,
                problem.Scale.ScoreStep);
        }

        // 한 채점 안에서 채우고 다 읽는다. Contribute 가 부를 때마다 비운다.
        [ThreadStatic] private static List<string>? _scoreCategories;

        /// <summary>
        /// 기억해 쓴 채점이 아티팩트를 전부 다시 잰 것과 같은지 본다. <see cref="SolverOptions"/>의
        /// 테스트 전용 스위치가 켰을 때만 돈다 - 여기서 한 자리만 어긋나도 추천이 조용히 달라진다.
        /// </summary>
        private static void VerifyScoring(
            PlacementProblem problem, List<TabletPlacement> layout, Dictionary<int, GridPos> positions,
            GridOccupancy occupancy, SimulationResult result, Dictionary<GridPos, CharmSlot>? neighbors,
            double familiarity, PlacementQuality used)
        {
            var full = ScoreOf(problem, layout, positions, occupancy, result, neighbors, familiarity);
            if (full.RetentionFailures == used.RetentionFailures &&
                full.ActivationFailures == used.ActivationFailures &&
                full.HoldFailures == used.HoldFailures && full.ComboMatches == used.ComboMatches &&
                full.SupportMatches == used.SupportMatches &&
                full.UnsafeEmpty == used.UnsafeEmpty && full.Waste == used.Waste &&
                full.ComboProgress.Equals(used.ComboProgress) && full.Value.Equals(used.Value) &&
                full.Familiarity.Equals(used.Familiarity)) return;

            throw new InvalidOperationException(
                $"기억해 쓴 채점이 다시 잰 것과 다릅니다: 점수 {used.Value} 대 {full.Value}, " +
                $"유지 {used.RetentionFailures}/{full.RetentionFailures}, " +
                $"활성 {used.ActivationFailures}/{full.ActivationFailures}");
        }

        /// <summary>아티팩트 하나가 <see cref="ScoreOf"/>에 보태는 몫 전부.</summary>
        private readonly struct CharmScore
        {
            public readonly int Missing, Unpreserved, Unheld, Waste;
            public readonly double Value, Anchors;
            public readonly bool Placed, Inactive;

            public CharmScore(int missing, int unpreserved, int unheld, int waste,
                double value, double anchors, bool placed, bool inactive)
            {
                Missing = missing;
                Unpreserved = unpreserved;
                Unheld = unheld;
                Waste = waste;
                Value = value;
                Anchors = anchors;
                Placed = placed;
                Inactive = inactive;
            }
        }

        private static CharmScore ScoreCharm(
            PlacementProblem problem, CharmSlot charm, Dictionary<int, GridPos> positions,
            SimulationResult result, GridOccupancy occupancy, Dictionary<GridPos, CharmSlot>? neighbors)
        {
            if (!positions.TryGetValue(charm.InstanceId, out var position))
                return new CharmScore(
                    (RequiresUse(problem, charm) && !charm.IsFiller ? 1 : 0) +
                    (ScalesPosition.Required(problem, charm) ? 1 : 0),
                    Preserve(charm) ? 1 : 0,
                    charm.Held && !charm.IsFiller ? 1 : 0,
                    0, 0, 0, placed: false, inactive: false);

            // 조건 판정은 아래에서 셋이 함께 쓴다. 예전에는 CanUse 와 콤보 기록이 따로 물었다.
            var reason = Reason(charm, position, result, problem.Grid, occupancy);
            var usable = reason == CharmInactiveReason.None &&
                (!DirectedCharmSupport.HasConnection(charm) ||
                 DirectedCharmSupport.IsConnected(charm, position, result, problem.Grid, occupancy, neighbors));

            var missing = ScalesPosition.Accepts(problem, charm, position) ? 0 : 1;
            var unpreserved = 0;
            if (!usable)
            {
                if (RequiresUse(problem, charm) && !charm.IsFiller) missing++;
                if (Preserve(charm)) unpreserved++;
            }
            return new CharmScore(
                missing, unpreserved,
                charm.Held && !charm.IsFiller && result.IgnoreCriteriaAt(position) <= 0 ? 1 : 0,
                Waste(charm, position, result),
                Objective(problem, charm, position, result, occupancy, neighbors),
                Anchors(problem, charm, position),
                placed: true,
                inactive: reason != CharmInactiveReason.None);
        }

        internal static bool Preserve(CharmSlot charm) => !charm.IsFiller && !charm.IsDormant && !charm.Definition.HasNoActivationEffect && !charm.AllowDeactivation && !charm.ComboOnly;
        private static bool RequiresUse(PlacementProblem problem, CharmSlot charm) =>
            charm.Retained || problem.ProtectedActive.Contains(charm.InstanceId);

        private static bool Unsafe(GridPos cell, SimulationResult result) =>
            result.IsDisabled(cell) || result.EffectiveLevel(cell, 0) < 0;

        private static int Waste(CharmSlot charm, GridPos cell, SimulationResult result) =>
            charm.IsFiller || charm.IsDormant ? 0 : Math.Max(0, result.EffectiveLevel(cell, charm.Enchant) - charm.WorthLevelCap);

        // List.Exists(set.Contains) 는 부를 때마다 대리자를 짓는다. 배정 비용 행렬의 칸마다 불린다.
        private static bool ContainsAny(HashSet<string> set, List<string> items)
        {
            foreach (var item in items)
            {
                if (set.Contains(item)) return true;
            }
            return false;
        }

        private static Dictionary<GridPos, CharmSlot> CharmsByCell(
            PlacementProblem problem, Dictionary<int, GridPos> positions)
        {
            var map = new Dictionary<GridPos, CharmSlot>();
            foreach (var charm in problem.Charms)
            {
                if (positions.TryGetValue(charm.InstanceId, out var position)) map[position] = charm;
            }
            return map;
        }

        private static Dictionary<int, GridPos> Assign(
            PlacementProblem problem, List<GridPos> free, SimulationResult result, GridOccupancy occupancy,
            Dictionary<GridPos, CharmSlot>? neighbors, int? forcedCharm = null, GridPos forcedCell = default)
        {
            var positions = new Dictionary<int, GridPos>();

            // 못 옮기는 아이템은 배정할 것이 없다. 지금 칸에 못 박고 나머지를 그 주위로 푼다.
            var movable = problem.Charms;
            if (problem.Charms.Any(charm => charm.Immovable))
            {
                movable = new List<CharmSlot>(problem.Charms.Count);
                foreach (var charm in problem.Charms)
                {
                    if (!charm.Immovable) movable.Add(charm);
                    else if (problem.CurrentCharms.TryGetValue(charm.InstanceId, out var pinned))
                        positions[charm.InstanceId] = pinned;
                }
            }

            if (movable.Count == 0 || free.Count == 0) return positions;

            var charmsAreRows = movable.Count <= free.Count;
            var rows = charmsAreRows ? movable.Count : free.Count;
            var columns = charmsAreRows ? free.Count : movable.Count;
            var cost = AssignmentScratch(rows, columns);
            var unit = rows + 1.0;
            var comboNeighbors = (IReadOnlyDictionary<GridPos, CharmSlot>?)neighbors ?? new Dictionary<GridPos, CharmSlot>();
            var comboActivity = new CharmActivity(result, problem.Grid, occupancy);
            var comboCategories = new List<string>();
            var designated = problem.DesignatedTargets.Count > 0;

            for (var charmIndex = 0; charmIndex < movable.Count; charmIndex++)
            {
                for (var cellIndex = 0; cellIndex < free.Count; cellIndex++)
                {
                    // 헝가리안은 비용을 최소화하므로 점수를 뒤집어 넣는다. 자리를 지키는 몫은
                    // 여기서 더해야 뜻이 있다 - 채점할 때만 더하면 배정기가 이미 자리를 바꿔 놓은
                    // 뒤라, 이득이 없는데도 맞바꾸라는 제안이 나온다.
                    var charm = movable[charmIndex];
                    var cell = free[cellIndex];
                    var usable = CanUse(problem, charm, cell, result, occupancy, neighbors);
                    var priority = 0.0;
                    // 하위 조건의 전체 위반 수보다 큰 기수로 강제 배치·사용 유지·고정·지정 대상·지정 콤보·활성을
                    // 순서대로 비교한다. PlacementQuality 의 단계 순서와 같아야 한다 - 빠진 단계가 있으면
                    // 배정이 그 단계를 버리고 값어치를 좇아, 그 배치가 비교에서 통째로 진다.
                    if (RequiresUse(problem, charm) && !charm.IsFiller && usable) priority -= unit * unit * unit * unit;
                    if (!ScalesPosition.Accepts(problem, charm, cell)) priority += unit * unit * unit * unit;
                    if (charm.Held && !charm.IsFiller && result.IgnoreCriteriaAt(cell) > 0) priority -= unit * unit * unit;
                    if (designated && !charm.IsFiller &&
                        Reason(charm, cell, result, problem.Grid, occupancy) == CharmInactiveReason.None &&
                        (DirectedCharmSupport.Strengthens(charm)
                            ? DirectedCharmSupport.ConnectedTarget(charm, cell, result, problem.Grid, occupancy, neighbors, out var linked) &&
                              linked.IsSupportTarget
                            : DirectedCharmSupport.LiftsDesignatedTarget(charm, cell, result, problem.Grid, occupancy, neighbors)))
                        priority -= unit * unit;
                    if (problem.PriorityCategories.Count > 0 && !charm.IsFiller && PriorityPlacement.Applies(charm.Definition))
                    {
                        comboCategories.Clear();
                        ComboCounting.PositionalCategories(charm, cell, comboNeighbors, comboCategories, comboActivity);
                        if (ContainsAny(problem.PriorityCategories, comboCategories)) priority -= unit;
                    }
                    if (Preserve(charm) && usable) priority--;
                    var row = charmsAreRows ? charmIndex : cellIndex;
                    var column = charmsAreRows ? cellIndex : charmIndex;
                    if (forcedCharm.HasValue &&
                        ((charm.InstanceId == forcedCharm.Value) != (free[cellIndex] == forcedCell)))
                        priority += 2 * unit * unit * unit * unit * unit;
                    var value = Objective(problem, charm, cell, result, occupancy, neighbors);
                    if (usable) value += PositionalWorth.ReceivedEnhanceWorth(
                        charm, cell, neighbors, result, problem.Grid, occupancy);
                    var anchors = Anchors(problem, charm, cell);
                    cost[row, column] = new AssignmentCost(priority,
                        -value - PlacementQuality.KeptWorth(anchors),
                        Unsafe(cell, result) ? -1 : 0, Waste(charm, cell, result), -anchors);
                }
            }

            var assignment = HungarianAssignment.Solve(cost, rows, columns);
            for (var row = 0; row < assignment.Length; row++)
            {
                if (assignment[row] < 0) continue;

                var charmIndex = charmsAreRows ? row : assignment[row];
                var cellIndex = charmsAreRows ? assignment[row] : row;
                positions[movable[charmIndex].InstanceId] = free[cellIndex];
            }
            return positions;
        }

        // 배정 한 번 안에서 채우고 다 읽는다. 돌려주지 않으므로 다음 배정이 덮어써도 된다.
        [ThreadStatic] private static AssignmentCost[,]? _assignmentScratch;

        private static AssignmentCost[,] AssignmentScratch(int rows, int columns)
        {
            var scratch = _assignmentScratch;
            if (scratch is null || scratch.GetLength(0) < rows || scratch.GetLength(1) < columns)
                _assignmentScratch = scratch = new AssignmentCost[
                    Math.Max(rows, scratch?.GetLength(0) ?? 0), Math.Max(columns, scratch?.GetLength(1) ?? 0)];
            return scratch;
        }

        /// <summary>
        /// 이 아티팩트가 그 칸에서 갖는 값어치. 보고되는 점수는 이것의 합이다. 자리를 지키는 몫은
        /// 여기 없고 <see cref="Anchors"/>가 따로 매긴다 - 점수에 섞으면 안 되기 때문이다.
        /// </summary>
        private static double Value(
            PlacementProblem problem, CharmSlot charm, GridPos cell,
            SimulationResult result, GridOccupancy occupancy, Dictionary<GridPos, CharmSlot>? neighbors)
        {
            if (charm.IsFiller) return 0;
            var inactive = Reason(charm, cell, result, problem.Grid, occupancy) != CharmInactiveReason.None;
            var activity = new CharmActivity(result, problem.Grid, occupancy);
            var offCombo = inactive
                ? CharmWorth.ApplyWeight(PositionalWorth.ComboWorth(problem, charm, cell, neighbors, activity), charm.Weight)
                : 0;

            if (charm.ComboOnly)
                return CharmWorth.ApplyWeight(PositionalWorth.ComboWorth(problem, charm, cell, neighbors, activity), charm.Weight);
            if (inactive && !PositionalWorth.WorksWhileDisabled(charm.Definition))
                return offCombo;

            var level = result.EffectiveLevel(cell, charm.Enchant);

            // 게임 상한과 사용자가 건 제한 중 낮은 쪽까지만 센다. 제한 위의 레벨은 그 사람에게는
            // 값이 아니므로, 솔버가 그 칸을 이 아티팩트에게 줄 이유도 없어진다.
            var effective = inactive ? 0 : Math.Min(charm.WorthLevelCap, level);
            if (charm.Definition.MagicSupport is not null)
                return DirectedCharmSupport.Value(problem, charm, cell, effective, result, occupancy, neighbors);

            // 북향의 침은 강화할 대상이 있어야 제 몫을 한다. 대상 없이 선 침은 값어치가 0 이라,
            // 이것이 없으면 솔버가 침을 아무 데나 세우고도 최적이라고 한다.
            double factor;
            if (Compass.Is(charm.Definition))
                factor = neighbors is null ? 1 : Compass.Factor(problem, charm, cell, effective, neighbors, activity);
            else
            {
                factor = PositionalWorth.DependencyFactor(problem, charm, cell, effective, neighbors);
                if (PositionalWorth.IsNeedle(charm.Definition) && neighbors is not null &&
                    !DirectedCharmSupport.IsConnected(charm, cell, result, problem.Grid, occupancy, neighbors)) factor = 0;
            }
            // DisableEffect는 침의 보너스 요청을 끄지 않고 limitedEffectEnabledLevel만 0으로 만든다.
            if (inactive) return charm.Worth.WeightedAt(0, charm.Weight) * factor + offCombo;

            var value = BuildStatWorth.Value(problem, charm, effective, result, occupancy, neighbors) * factor;
            if (charm.Definition.ContextStats.Count > 0)
                value = ContextStatWorth.Value(problem, charm, cell, effective, neighbors, result: result, occupancy: occupancy);

            if (charm.Definition.Behavior == "Charm_NearLevelDamage")
                value += CharmWorth.ApplyWeight(
                    NearLevelDamageWorth(problem, charm, cell, effective, result, neighbors), charm.Weight);
            if (neighbors is not null && Compass.Lifts(charm.Definition))
                value += LiftWorth(problem, charm, cell, result, occupancy, neighbors, activity);

            // 자리가 대상을 정하는 것들. 무엇이 걸리는지는 정의가 답한다.
            value += CharmWorth.ApplyWeight(PositionalWorth.ComboWorth(problem, charm, cell, neighbors, activity), charm.Weight);
            value += CharmWorth.ApplyWeight(PositionalWorth.NeighborEnhanceWorth(charm, cell, neighbors), charm.Weight);
            value += CharmWorth.ApplyWeight(PositionalWorth.RowCompanionWorth(charm, cell, problem.Grid, neighbors), charm.Weight);

            return value;
        }

        /// <summary>
        /// 돌파의 나침반이 아래 침에게 풀어 주는 희귀도 조건의 몫. 침은 돌파가 없을 때의 몫만 갖고
        /// (<see cref="Compass.Factor"/>) 그 차이를 여기서 돌파가 갖는다 - 둘을 더하면 게임이 주는 것과 같다.
        /// 침의 값어치는 그 침 자신을 채점할 때와 같은 레벨·가중치로 잰다.
        /// </summary>
        private static double LiftWorth(
            PlacementProblem problem, CharmSlot breakthrough, GridPos cell, SimulationResult result,
            GridOccupancy occupancy, Dictionary<GridPos, CharmSlot> neighbors, in CharmActivity activity)
        {
            var lifted = _lifted ??= new List<LiftedRoot>();
            Compass.Lifted(breakthrough, cell, neighbors, activity, lifted);
            var value = 0.0;
            foreach (var entry in lifted)
            {
                var needle = entry.Needle;
                if (needle.IsFiller || needle.ComboOnly) continue;
                var level = Math.Min(needle.WorthLevelCap, result.EffectiveLevel(entry.NeedleCell, needle.Enchant));
                var gain = PositionalWorth.TargetFactor(problem, needle, entry.Root, level, bypassRarity: true) -
                           PositionalWorth.TargetFactor(problem, needle, entry.Root, level, bypassRarity: false);
                if (gain <= 0) continue;
                value += BuildStatWorth.Value(problem, needle, level, result, occupancy, neighbors) * gain;
            }
            return value;
        }

        // LiftWorth 한 호출 안에서 채우고 다 읽는다.
        [ThreadStatic] private static List<LiftedRoot>? _lifted;

        /// <summary>
        /// 필수 조건·효과·감점·초과 강화가 같을 때 현재 자리, 직전 제안 순으로 유지한다.
        /// 필러와 꺼진 아티팩트도 받는다 - 값어치가 0 이라 전 칸이 동률이면 배정기가 풀 때마다
        /// 아무 데나 보내고, 그 자리가 바뀌면 이웃을 보는 조건과 이웃 의존 가치가 따라 흔들려
        /// 석판 배치의 점수까지 폴링마다 달라진다.
        /// </summary>
        private static double Anchors(PlacementProblem problem, CharmSlot charm, GridPos cell)
        {
            var value = 0.0;
            if (problem.CurrentCharms.TryGetValue(charm.InstanceId, out var current) && current == cell)
                value += 1;
            if (problem.PlannedCharms.TryGetValue(charm.InstanceId, out var planned) && planned == cell)
                value += PlanBonus;
            return value;
        }

        /// <summary>이웃 여덟 칸. 게임 <c>Charm_NearLevelDamage.directions</c>와 같은 집합이다.</summary>
        private static readonly (int X, int Y)[] Around =
        {
            (-1, 0), (1, 0), (0, -1), (0, 1), (-1, -1), (1, -1), (-1, 1), (1, 1),
        };

        /// <summary>
        /// 조화의 수정은 이웃 여덟 칸에 있는 아티팩트들의 유효 레벨을 모두 더한 만큼 전체 피해를
        /// 올린다(게임 <c>Charm_NearLevelDamage</c>: 칸마다 <c>min(레벨, 상한)</c>을 더하고 자기
        /// 레벨에 해당하는 배수를 곱한다). 자기 레벨만 보는 점수로는 이 아티팩트를 구석에 두든
        /// 한가운데 두든 똑같아 보이므로, 자리 가치를 여기서 되살린다.
        ///
        /// 하얀 종이와 같은 근사가 걸린다 — 이웃은 직전 반복의 배정 결과라, 이웃을 이 아티팩트
        /// 주위로 다시 모으는 탐색까지는 하지 못하고 이미 모여 있는 자리를 찾아간다.
        /// </summary>
        private static double NearLevelDamageWorth(
            PlacementProblem problem, CharmSlot charm, GridPos cell, int ownLevel,
            SimulationResult result, Dictionary<GridPos, CharmSlot>? neighbors)
        {
            var table = charm.Definition.NeighborLevelBonus;
            if (neighbors is null || table.Count == 0) return 0;

            var perLevel = table[Math.Min(Math.Max(ownLevel, 0), table.Count - 1)];
            if (perLevel == 0) return 0;

            var sum = 0;
            foreach (var (dx, dy) in Around)
            {
                var spot = cell.Offset(dx, dy);
                if (!neighbors.TryGetValue(spot, out var neighbor)) continue;

                // 직전 반복에서 자기가 서 있던 칸이 이웃으로 잡히는 경우다. 그대로 세면 자기를
                // 세는 셈이고 건너뛰면 빈 칸으로 치는데, 배정은 자리 맞바꾸기라 실제로는 지금
                // 목표 칸에 있는 아티팩트가 그 자리를 채우게 된다. 그것으로 갈음한다.
                if (neighbor == charm && !neighbors.TryGetValue(cell, out neighbor)) continue;
                if (neighbor == charm || neighbor.IsFiller) continue;

                // 게임은 상한만 씌우고 아래로는 자르지 않는다. 음수 레벨 이웃은 오히려 깎는다.
                sum += Math.Min(
                    result.EffectiveLevel(spot, neighbor.Enchant), neighbor.Definition.MaxLevel);
            }
            return Math.Floor(perLevel * sum) * problem.Scale.DamageBonus;
        }

        private static bool CanUse(
            PlacementProblem problem, CharmSlot charm, GridPos cell, SimulationResult result,
            GridOccupancy occupancy, IReadOnlyDictionary<GridPos, CharmSlot>? neighbors) =>
            Reason(charm, cell, result, problem.Grid, occupancy) == CharmInactiveReason.None &&
            (!DirectedCharmSupport.HasConnection(charm) ||
             DirectedCharmSupport.IsConnected(charm, cell, result, problem.Grid, occupancy, neighbors));

        /// <summary>
        /// 연동 무기를 안 들어 꺼져 있는데 사용자가 강화 우선을 지정한 아티팩트의 자리 값어치.
        ///
        /// 꺼진 아티팩트는 지금 어느 칸에서도 주는 것이 없으므로 배수를 곱해도 0 이고, 그래서
        /// 별을 셋 줘도 남는 칸으로 밀렸다. 그런데 <b>별은 우리가 추정한 값이 아니라 사용자가
        /// 넣은 바깥 정보다</b> - 꺼진 것에 굳이 별을 주는 이유는 무기를 바꿀 생각이기 때문이다.
        /// 그래서 무기를 바꿨을 때 받게 될 값어치로 자리를 다투게 한다.
        ///
        /// <b>이 값은 화면 점수에 넣지 않고 견줄 때만 쓴다</b>(<see cref="Objective"/>). 지금 실제로 받는
        /// 것은 여전히 0 이고, 화면 점수가 그 사실을 말해야 한다. 자리만 잡아 주고 점수는 정직하게 둔다.
        /// 1.0.33 침과 <c>콤보만</c> 아티팩트는 꺼져도 자리로 값을 내므로 이 몫을 받지 않는다.
        ///
        /// 칸이 죽어 있거나 배치 조건을 못 맞추면 0 이다 - 무기를 바꿔도 켜지지 않는 자리다.
        /// </summary>
        private static double DormantPreference(
            PlacementProblem problem, CharmSlot charm, GridPos cell,
            SimulationResult result, GridOccupancy occupancy)
        {
            if (!charm.IsDormant || charm.Weight <= 1 || charm.IsFiller || charm.ComboOnly ||
                PositionalWorth.WorksWhileDisabled(charm.Definition)) return 0;
            if (ReasonIgnoringWeapon(charm, cell, result, problem.Grid, occupancy) != CharmInactiveReason.None)
                return 0;

            var level = Math.Max(0, Math.Min(charm.WorthLevelCap, result.EffectiveLevel(cell, charm.Enchant)));
            return charm.Worth.WeightedAt(level, charm.Weight);
        }

        /// <summary>
        /// 배치를 견줄 때 쓰는 몫. 실제로 받는 값어치(<see cref="Value"/>)에 자리 선호를 더한다.
        /// 배정·채점·최종 비교가 모두 이것을 써야 한 판 안의 탐색과 석판 배치끼리의 비교가 같은 것을 좇는다.
        /// </summary>
        private static double Objective(
            PlacementProblem problem, CharmSlot charm, GridPos cell,
            SimulationResult result, GridOccupancy occupancy, Dictionary<GridPos, CharmSlot>? neighbors) =>
            Value(problem, charm, cell, result, occupancy, neighbors)
            + DormantPreference(problem, charm, cell, result, occupancy);

        /// 효과가 꺼졌다면 그 이유. 게임의 <c>Charm_Basic.RefreshCharm</c>이 보는 조건과 같고,
        /// 자리를 옮겨서는 풀 수 없는 무기 불일치를 먼저 본다.
        /// </summary>
        internal static CharmInactiveReason Reason(
            CharmSlot charm, GridPos cell, SimulationResult result, GridSpec grid, GridOccupancy occupancy)
        {
            if (charm.IsDormant) return CharmInactiveReason.Weapon;
            return ReasonIgnoringWeapon(charm, cell, result, grid, occupancy);
        }

        /// <summary>무기를 뺀 나머지 조건. 무기를 바꾸면 켜질 자리인지 보는 데 쓴다.</summary>
        private static CharmInactiveReason ReasonIgnoringWeapon(
            CharmSlot charm, GridPos cell, SimulationResult result, GridSpec grid, GridOccupancy occupancy)
        {
            if (result.IsDisabled(cell)) return CharmInactiveReason.Disabled;
            if (result.EffectiveLevel(cell, charm.Enchant) < 0) return CharmInactiveReason.NegativeLevel;

            if (result.IgnoreCriteriaAt(cell) > 0)
                return CharmInactiveReason.None;

            return CharmCriteria.IsSatisfied(charm.Criteria, cell, grid, occupancy)
                ? CharmInactiveReason.None
                : CharmInactiveReason.Criteria;
        }

        private static GridOccupancy OptimisticOccupancy(
            List<GridPos> cells, List<TabletPlacement> layout, PlacementProblem problem)
        {
            // 아직 아티팩트를 배정하기 전이라 빈 칸이 모두 찬다고 본다. 수렴 단계에서 실제 배치로 대체된다.
            var occupancy = new GridOccupancy();
            var taken = new HashSet<GridPos>(layout.Select(p => p.Position));
            var anyMagic = problem.Charms.Any(c => c.Definition.IsMagic);

            foreach (var cell in cells)
                occupancy.AddItem(cell, !taken.Contains(cell), anyMagic && !taken.Contains(cell));

            return occupancy;
        }

        private static GridOccupancy OccupancyFrom(
            List<TabletPlacement> layout, Dictionary<int, GridPos> positions, PlacementProblem problem)
        {
            var occupancy = new GridOccupancy();
            foreach (var placement in layout) occupancy.AddItem(placement.Position, false);

            foreach (var charm in problem.Charms)
            {
                if (!positions.TryGetValue(charm.InstanceId, out var position)) continue;
                occupancy.AddItem(position, !charm.IsFiller, !charm.IsFiller && charm.Definition.IsMagic);
            }
            return occupancy;
        }

        /// <summary>
        /// 지금과 같은 자리·각도에 있는 석판 수와, 직전 제안과 같은 자리에 있는
        /// 석판마다 아주 작은 값을 더한다. 회전만 바뀌는 것도 한 수다. 아티팩트 몫은 배정 단계에서
        /// 반영해야 뜻이 있어 <see cref="Anchors"/>가 따로 챙긴다.
        /// </summary>
        private static double Familiarity(PlacementProblem problem, List<TabletPlacement> layout)
        {
            var value = 0.0;

            for (var i = 0; i < layout.Count && i < problem.Tablets.Count; i++)
            {
                var id = problem.Tablets[i].InstanceId;
                if (problem.CurrentTablets.TryGetValue(id, out var spot) &&
                    spot.Position == layout[i].Position && spot.Rotation == layout[i].Rotation)
                {
                    value += 1;
                }
                if (problem.PlannedTablets.TryGetValue(id, out var planned) &&
                    planned.Position == layout[i].Position && planned.Rotation == layout[i].Rotation)
                {
                    value += PlanBonus;
                }
            }
            return value;
        }

        private static bool SamePositions(Dictionary<int, GridPos> left, Dictionary<int, GridPos> right)
        {
            if (left.Count != right.Count) return false;
            foreach (var pair in left)
                if (!right.TryGetValue(pair.Key, out var position) || position != pair.Value) return false;
            return true;
        }

        private static Arrangement Describe(
            PlacementProblem problem, List<TabletPlacement> layout, Dictionary<int, GridPos> positions,
            GridOccupancy occupancy, SimulationResult result)
        {
            var arrangement = new Arrangement { ScoreStep = problem.Scale.ScoreStep };
            arrangement.Tablets.AddRange(layout);
            arrangement.UnplacedTablets = problem.Tablets.Count - layout.Count;
            arrangement.Preference = Familiarity(problem, layout);

            for (var i = 0; i < problem.Tablets.Count && i < layout.Count && i < result.Applied.Length; i++)
            {
                arrangement.AppliedTablets[problem.Tablets[i].InstanceId] = result.Applied[i];
                arrangement.TabletPositions[problem.Tablets[i].InstanceId] =
                    new TabletSpot(layout[i].Position, layout[i].Rotation);
            }

            // 시뮬레이터에는 옮길 석판 뒤에 고정 석판이 이어 붙는다(WithFixed).
            foreach (var pair in problem.PinnedTablets)
            {
                var index = layout.Count + pair.Value;
                if (index >= result.Applied.Length) continue;
                var pinned = problem.FixedTablets[pair.Value];
                arrangement.AppliedTablets[pair.Key] = result.Applied[index];
                arrangement.TabletPositions[pair.Key] = new TabletSpot(pinned.Position, pinned.Rotation);
            }

            // 하얀 종이 같은 이웃 의존 가치를 최종 배치 기준으로 다시 매긴다.
            var neighbors = CharmsByCell(problem, positions);

            var wastedLevels = 0;
            foreach (var charm in problem.Charms)
            {
                if (!positions.TryGetValue(charm.InstanceId, out var position))
                {
                    if (!charm.IsFiller) arrangement.InactiveCharms.Add(charm.InstanceId);
                    if (charm.Held && !charm.IsFiller) arrangement.UnheldCharms.Add(charm.InstanceId);
                    continue;
                }

                arrangement.CharmPositions[charm.InstanceId] = position;
                arrangement.Preference += Anchors(problem, charm, position);
                wastedLevels += Waste(charm, position, result);
                if (charm.Held && !charm.IsFiller && result.IgnoreCriteriaAt(position) <= 0)
                    arrangement.UnheldCharms.Add(charm.InstanceId);

                var level = result.EffectiveLevel(position, charm.Enchant);
                arrangement.Levels[position] = level;
                if (charm.IsFiller) continue;

                var reason = Reason(charm, position, result, problem.Grid, occupancy);
                if (reason != CharmInactiveReason.None)
                {
                    // 꺼진 아티팩트는 레벨이 얼마든 효과가 없다. 칸에 레벨을 그대로 보여 주면
                    // 켜져 있는 것처럼 읽힌다.
                    arrangement.EffectiveLevels[position] = 0;
                    arrangement.InactiveCells[position] = reason;
                    arrangement.InactiveCharms.Add(charm.InstanceId);
                    var residual = Value(problem, charm, position, result, occupancy, neighbors);
                    arrangement.Score += residual;
                    arrangement.Objective += residual + DormantPreference(problem, charm, position, result, occupancy);
                    continue;
                }

                arrangement.EffectiveLevels[position] = Math.Max(0, Math.Min(charm.Definition.MaxLevel, level));
                var value = Value(problem, charm, position, result, occupancy, neighbors);
                arrangement.Score += value;
                arrangement.Objective += value;
            }

            // 아티팩트가 놓인 칸은 인챈트가 더해진 위 값을, 나머지 칸은 시뮬레이션 값을 쓴다.
            var unsafeEmpty = 0;
            for (var index = 0; index < problem.Grid.Storage; index++)
            {
                var cell = problem.Grid.ToPosition(index);
                arrangement.CellLevels[cell] = arrangement.Levels.TryGetValue(cell, out var withEnchant)
                    ? withEnchant
                    : result.EffectiveLevel(cell, 0);
                if (result.IsDisabled(cell)) arrangement.DisabledCells.Add(cell);
                if (!occupancy.HasItem(cell) && Unsafe(cell, result)) unsafeEmpty++;
            }
            foreach (var charm in problem.Charms)
            {
                if (charm.IsFiller) continue;
                if (!arrangement.CharmPositions.TryGetValue(charm.InstanceId, out var actualPosition) ||
                    !ScalesPosition.Accepts(problem, charm, actualPosition))
                {
                    if (ScalesPosition.Required(problem, charm)) arrangement.WrongSideCharms.Add(charm.InstanceId);
                }
                var inactive = arrangement.InactiveCharms.Contains(charm.InstanceId);
                var unlinked = false;
                if (!inactive && DirectedCharmSupport.HasConnection(charm))
                {
                    var connected = DirectedCharmSupport.ConnectedTarget(charm, positions[charm.InstanceId], result,
                        problem.Grid, occupancy, neighbors, out var linked);
                    unlinked = !connected;
                    if (problem.DesignatedTargets.Count > 0 && DirectedCharmSupport.Strengthens(charm))
                    {
                        if (connected && linked.IsSupportTarget) arrangement.SupportTargetMatches++;
                        else if (DirectedCharmSupport.WantsDesignatedTarget(problem, charm))
                            arrangement.UnmatchedSupportCharms.Add(charm.InstanceId);
                    }
                    else if (problem.DesignatedTargets.Count > 0 && DirectedCharmSupport.LiftsDesignatedTarget(
                                 charm, positions[charm.InstanceId], result, problem.Grid, occupancy, neighbors))
                    {
                        arrangement.SupportTargetMatches++;
                        arrangement.LiftingCharms.Add(charm.InstanceId);
                    }
                }
                if (unlinked) arrangement.UnlinkedCharms.Add(charm.InstanceId);
                if (charm.Retained && (inactive || unlinked)) arrangement.UnretainedCharms.Add(charm.InstanceId);
                if (Preserve(charm) && (inactive || unlinked)) arrangement.UnpreservedCharms.Add(charm.InstanceId);
                if (!charm.Retained && problem.ProtectedActive.Contains(charm.InstanceId) && (inactive || unlinked))
                    arrangement.UnapprovedDeactivations.Add(charm.InstanceId);
            }
            var overflow = CriticalCap.Penalty(problem, positions, result, occupancy);
            arrangement.Score -= overflow;
            arrangement.Objective -= overflow;
            PriorityPlacement.Describe(problem, arrangement, neighbors, new CharmActivity(result, problem.Grid, occupancy));
            arrangement.CombinedCharms.AddRange(CombineRecipes.Groups(problem, positions));
            arrangement.UnsafeEmptyCells = unsafeEmpty;
            arrangement.WastedLevels = wastedLevels;
            return arrangement;
        }
    }
}
