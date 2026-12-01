using System;
using System.Collections.Generic;
using System.Linq;
using SephPlanner.Core.Model;
using SephPlanner.Core.Planning;
using SephPlanner.Core.Tablets;
using static SephPlanner.Core.Text.Localization;

namespace SephPlanner.Core.Solver
{
    /// <summary>
    /// F2 지정은 점수 배수가 아니라 배치 선택의 우선순위다. 표시 점수에는 섞지 않는다.
    ///
    /// 둘을 다룬다 - 지정 콤보(열쇠·종이·침처럼 자리가 카테고리를 정하는 것)와 지정한 강화
    /// 대상(침·모래시계가 누구를 강화할지)이다. 한 패스로 도는 것은 둘이 같은 아티팩트에 함께
    /// 걸릴 수 있어서다 - 침은 양쪽 모두의 대상이라, 따로 돌면 두 패스가 서로의 답을 되돌린다.
    /// </summary>
    public static class PriorityPlacement
    {
        private const int Passes = 3;

        public static bool Applies(CharmDefinition definition) =>
            ComboCounting.IsPositional(definition);

        internal static string FailureReason(PlacementProblem problem, CharmSlot charm, Arrangement best)
        {
            var cells = Enumerable.Range(0, problem.Grid.Storage).Select(problem.Grid.ToPosition).ToList();

            // 강화 대상 지정이 콤보 우선보다 앞서므로, 침이 지정을 따르느라 콤보를 못 보인 것이
            // 가장 흔한 이유다. "자리를 못 찾았다" 로 뭉뚱그리면 사용자가 없는 자리를 찾으러 간다.
            // 돌파의 나침반도 지정 대상과 침 사이에서 희귀도 조건을 푸는 동안은 같은 까닭으로 사슬에 남는다.
            if (problem.DesignatedTargets.Count > 0 &&
                (DirectedCharmSupport.Strengthens(charm) && DirectedCharmSupport.WantsDesignatedTarget(problem, charm) ||
                 best.LiftingCharms.Contains(charm.InstanceId)))
                return Tr("‘침·모래시계·별조각 우선’으로 지정한 아이템을 강화하느라 이 콤보를 복사하지 못했습니다. 콤보를 우선하려면 빌드 창(기본 F2)에서 강화받는 아이템의 ‘침·모래시계·별조각 우선’을 끄세요.");

            if (charm.Definition.LineCategories.Count > 0)
            {
                if (!charm.Definition.LineCategories.Any(problem.PriorityCategories.Contains))
                    return Tr("열쇠가 제공하는 콤보 중 F2에서 선택한 것이 없습니다.");
                if (!cells.Any(cell => problem.PriorityCategories.Contains(PositionalWorth.LineCategory(charm.Definition, cell))))
                    return Tr("지정 콤보에 해당하는 행이 아직 열리지 않았습니다.");
            }
            else if (InheritsTarget(charm.Definition))
            {
                var parents = TargetOffsets(charm.Definition);
                if (!cells.Any(cell => parents.Any(offset => problem.Grid.Contains(cell.Offset(offset.X, offset.Y)))))
                    return Tr("침의 방향에 대상을 놓을 칸이 없습니다.");
                if (!problem.Charms.Any(other => other != charm && !InheritsTarget(other.Definition) &&
                        DirectedCharmSupport.Accepts(charm, other) && cells.Any(cell =>
                            PositionalWorth.CategoriesOf(other, cell).Any(problem.PriorityCategories.Contains))))
                    return Tr("지정 콤보를 가진 공격 가능한 대상을 찾지 못했습니다.");
            }
            else
            {
                var centers = cells.Where(cell => problem.Grid.Contains(cell.Offset(-1, 0)) &&
                                                 problem.Grid.Contains(cell.Offset(1, 0))).ToList();
                if (centers.Count == 0) return Tr("종이를 끼울 가로 세 칸이 없습니다.");
                if (!centers.Any(cell => problem.PriorityCategories.Any(category => problem.Charms.Count(other =>
                        other != charm && !other.IsFiller && PositionalWorth.CategoriesOf(other, cell).Contains(category)) >= 2)))
                    return Tr("지정 콤보를 공유하는 양옆 아티팩트 둘을 찾지 못했습니다.");
            }
            return Tr("자리·활성 조건·‘조건 무시 칸’ 지정을 만족하는 콤보 배치를 찾지 못했습니다.");
        }

        internal static string SupportFailureReason(PlacementProblem problem, CharmSlot charm)
        {
            var (dx, dy) = DirectedCharmSupport.Offset(charm);
            var cells = Enumerable.Range(0, problem.Grid.Storage).Select(problem.Grid.ToPosition);
            if (!cells.Any(cell => problem.Grid.Contains(cell.Offset(dx, dy))))
                return Tr("강화 방향에 대상을 놓을 칸이 없습니다.");

            // 지정한 대상이 지금 꺼져 있으면 옮겨 봐야 연결이 서지 않는다. 자리 이야기를 하면
            // 사용자가 칸을 옮겨 보며 시간을 버린다.
            var blocked = problem.DesignatedTargets
                .Where(target => DirectedCharmSupport.Accepts(charm, target) && target.IsDormant)
                .Select(target => Naming.Of(target.Definition.Names, target.Definition.Id, Tr("아티팩트")))
                .ToList();
            if (blocked.Count > 0)
                return Tr("‘침·모래시계·별조각 우선’으로 지정한 아이템({0})이 꺼져 있어 강화할 수 없습니다.", string.Join(", ", blocked));

            return Tr("‘침·모래시계·별조각 우선’으로 지정한 아이템에 닿는 배치를 찾지 못했습니다. 다른 지정과 부딪히거나 대상이 그 자리에서 조건을 만족하지 못하는 경우입니다.");
        }

        /// <summary>
        /// 가방 안의 어느 침·모래시계도 강화할 수 없는 지정. 예전에는 아무 말 없이 무시됐다 -
        /// F2 목록은 가방에 없는 아티팩트의 지정도 들고 있으므로, 다른 판에서 걸어 둔 지정이
        /// 이번 판에서 죽은 채로 남아 있어도 화면에 아무 자취가 없었다(2026-09-14 제보 점검).
        /// </summary>
        internal static List<string> UnusableDesignations(PlacementProblem problem)
        {
            var warnings = new List<string>();
            if (problem.DesignatedTargets.Count == 0) return warnings;

            var helpers = problem.Charms.FindAll(
                charm => !charm.IsFiller && DirectedCharmSupport.Strengthens(charm));
            if (helpers.Count == 0) return warnings;

            foreach (var target in problem.DesignatedTargets)
            {
                if (helpers.Exists(helper => DirectedCharmSupport.Accepts(helper, target))) continue;

                warnings.Add(Naming.Of(target.Definition.Names, target.Definition.Id, Tr("아티팩트")) + ": " +
                    Tr("‘침·모래시계·별조각 우선’이 켜져 있지만 가방의 지원 아이템이 연결할 수 없는 종류입니다. 침은 공격 가능한 아티팩트만, 모래시계와 별조각은 마법만 지원합니다."));
            }
            return warnings;
        }

        public static int Compare(Arrangement left, Arrangement right)
            => PlacementQuality.From(left).CompareTo(PlacementQuality.From(right));

        internal static void Describe(
            PlacementProblem problem, Arrangement arrangement, Dictionary<GridPos, CharmSlot> neighbors, in CharmActivity activity)
        {
            if (problem.PriorityCategories.Count == 0) return;
            var categories = new List<string>();
            var progress = arrangement.PriorityComboProgress;
            foreach (var charm in problem.Charms)
            {
                if (charm.IsFiller || !Applies(charm.Definition)) continue;
                var placed = arrangement.CharmPositions.TryGetValue(charm.InstanceId, out var cell);
                if (Contribute(problem, charm, placed, cell, neighbors, activity, categories, ref progress))
                    arrangement.PriorityComboMatches++;
                else arrangement.UnmatchedComboCharms.Add(charm.InstanceId);
            }
            arrangement.PriorityComboProgress = progress;
        }

        /// <summary>
        /// 아티팩트 하나가 지정 콤보에 보태는 몫. <paramref name="progress"/> 에 곧바로 더한다 - 합을
        /// 따로 모았다 더하면 덧셈 순서가 바뀌어 점수 비교가 끝자리에서 갈릴 수 있다.
        /// </summary>
        internal static bool Contribute(
            PlacementProblem problem, CharmSlot charm, bool placed, GridPos cell,
            Dictionary<GridPos, CharmSlot> neighbors, in CharmActivity activity, List<string> categories, ref double progress)
        {
            categories.Clear();
            // 1.1 의 나침반은 꺼지면 카테고리를 비운다. 활성을 넘기지 않으면 꺼진 나침반도 지정 콤보를 채운 것으로 센다.
            if (placed) ComboCounting.PositionalCategories(charm, cell, neighbors, categories, activity);

            var matched = false;
            foreach (var category in categories)
            {
                if (!problem.PriorityCategories.Contains(category)) continue;
                matched = true;
                var combo = problem.Combos?.Invoke(category);
                if (combo != null)
                    progress += problem.ComboStep(combo,
                        ComboCounting.CountFor(problem, charm, category, neighbors, activity), out _, out _);
            }
            return matched;
        }

        internal static Arrangement Improve(PlacementProblem problem, Arrangement best, SolverOptions options)
        {
            var cancellation = options.Cancellation;
            var designated = problem.DesignatedTargets.Count > 0;
            if (problem.PriorityCategories.Count == 0 && !designated) return best;
            cancellation.ThrowIfCancellationRequested();
            var flexible = problem.Charms.Where(charm => !charm.IsFiller && !charm.Immovable &&
                    (problem.PriorityCategories.Count > 0 && Applies(charm.Definition) ||
                     designated && DirectedCharmSupport.WantsDesignatedTarget(problem, charm)))
                .OrderBy(charm => charm.InstanceId).ToList();
            if (flexible.Count == 0 || best.UnplacedTablets > 0 || best.CharmPositions.Count != problem.Charms.Count)
                return best;

            // 보통 점수의 탐색이 이미 지킨 콤보를 버렸더라도 현재 배치에서 다시 출발할 수 있다.
            if (problem.CurrentCharms.Count == problem.Charms.Count &&
                problem.Tablets.All(slot => problem.CurrentTablets.ContainsKey(slot.InstanceId)))
            {
                var layout = problem.Tablets.Select(slot =>
                {
                    var spot = problem.CurrentTablets[slot.InstanceId];
                    return slot.At(spot.Position, spot.Rotation);
                }).ToList();
                var occupied = new HashSet<GridPos>(problem.CurrentCharms.Values);
                if (occupied.Count == problem.Charms.Count && occupied.All(problem.Grid.Contains) &&
                    layout.All(tablet => problem.Grid.Contains(tablet.Position) && occupied.Add(tablet.Position)))
                {
                    var current = PlacementSolver.Score(problem, layout, problem.CurrentCharms);
                    if (Compare(current, best) > 0) best = current;
                }
            }

            var pinned = PlacementSolver.Pinned(problem);
            var cells = Enumerable.Range(0, problem.Grid.Storage).Select(problem.Grid.ToPosition)
                .Where(cell => !pinned.Contains(cell)).ToList();
            if (options.PriorityComboTrials <= 0) return best;
            var remaining = options.PriorityComboTrials;
            var perItem = Math.Max(1, remaining / (Passes * flexible.Count));
            for (var pass = 0; pass < Passes; pass++)
            {
                var changed = false;
                foreach (var charm in flexible)
                {
                    if (problem.PriorityCategories.Count == 1 &&
                        !best.UnmatchedComboCharms.Contains(charm.InstanceId) &&
                        !best.UnmatchedSupportCharms.Contains(charm.InstanceId)) continue;
                    var seed = best;
                    var trials = 0;
                    foreach (var targets in Targets(problem, seed, charm, cells))
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if (trials++ >= perItem) break;
                        if (remaining-- <= 0) return best;
                        var trial = Place(problem, seed, targets);
                        if (trial is null || Compare(trial, best) <= 0) continue;
                        best = trial;
                        changed = true;
                    }
                }
                if (!changed) break;
            }
            return best;
        }

        private static IEnumerable<(int Id, GridPos Cell)[]> Targets(
            PlacementProblem problem, Arrangement seed, CharmSlot charm, List<GridPos> cells)
        {
            var ordered = cells.OrderBy(cell => cell == seed.CharmPositions[charm.InstanceId] ? 0 : 1);
            var pending = new Queue<IEnumerator<(int Id, GridPos Cell)[]>>();
            foreach (var cell in ordered) pending.Enqueue(TargetsAt(problem, seed, charm, cell).GetEnumerator());
            try
            {
                // 한 칸의 이웃 조합이 예산을 독점하지 않게 각 중심 칸을 번갈아 탐색한다.
                while (pending.Count > 0)
                {
                    var iterator = pending.Dequeue();
                    if (!iterator.MoveNext()) { iterator.Dispose(); continue; }
                    pending.Enqueue(iterator);
                    yield return iterator.Current;
                }
            }
            finally
            {
                foreach (var iterator in pending) iterator.Dispose();
            }
        }

        private static IEnumerable<(int Id, GridPos Cell)[]> TargetsAt(
            PlacementProblem problem, Arrangement seed, CharmSlot charm, GridPos cell)
        {
            if (charm.Definition.LineCategories.Count > 0)
            {
                if (problem.PriorityCategories.Contains(PositionalWorth.LineCategory(charm.Definition, cell)))
                    yield return new[] { (charm.InstanceId, cell) };
                yield break;
            }

            if (InheritsTarget(charm.Definition))
            {
                // 시드는 아티팩트마다 서로 다른 칸을 쓴다. 솔버 배정은 못 박힌 칸을 뺀 칸에 일대일로 놓고
                // (PlacementSolver.Cells·Assign), 현재 배치는 칸이 겹치지 않을 때만 시드가 되며, Place 는 맞바꾸기만
                // 한다. 겹치면 여기서 던지는 것이 맞다 - 한 칸에 둘을 두는 계획은 게임에 옮길 수 없다.
                var neighbors = problem.Charms.ToDictionary(other => seed.CharmPositions[other.InstanceId]);
                foreach (var offset in TargetOffsets(charm.Definition))
                {
                    var targetCell = cell.Offset(offset.X, offset.Y);
                    if (targetCell == cell || !problem.Grid.Contains(targetCell)) continue;
                    foreach (var target in problem.Charms.OrderBy(other => seed.CharmPositions[other.InstanceId] == targetCell ? 0 : 1))
                    {
                        if (!DirectedCharmSupport.Accepts(charm, target) ||
                            !target.IsSupportTarget &&
                            !PositionalWorth.CategoriesOf(target, targetCell, neighbors).Any(problem.PriorityCategories.Contains)) continue;
                        yield return new[] { (charm.InstanceId, cell), (target.InstanceId, targetCell) };
                    }
                }
                yield break;
            }

            // 모래시계·별조각은 카테고리를 물려받지 않으므로 지정한 대상일 때만 옮겨 볼 것이 있다.
            if (charm.Definition.MagicSupport is { } support)
            {
                var magicCell = cell.Offset(support.OffsetX, support.OffsetY);
                if (magicCell == cell || !problem.Grid.Contains(magicCell)) yield break;
                foreach (var target in problem.Charms.OrderBy(other => seed.CharmPositions[other.InstanceId] == magicCell ? 0 : 1))
                {
                    if (!target.IsSupportTarget || !DirectedCharmSupport.Accepts(charm, target)) continue;
                    yield return new[] { (charm.InstanceId, cell), (target.InstanceId, magicCell) };
                }
                yield break;
            }

            var left = cell.Offset(-1, 0);
            var right = cell.Offset(1, 0);
            if (!problem.Grid.Contains(left) || !problem.Grid.Contains(right)) yield break;
            foreach (var category in problem.PriorityCategories.OrderBy(value => value, StringComparer.Ordinal))
            {
                var candidates = problem.Charms.Where(other => other != charm && !other.IsFiller &&
                    PositionalWorth.CategoriesOf(other, cell).Contains(category)).ToList();
                foreach (var a in candidates.OrderBy(other => seed.CharmPositions[other.InstanceId] == left ? 0 : 1))
                {
                    foreach (var b in candidates.OrderBy(other => seed.CharmPositions[other.InstanceId] == right ? 0 : 1))
                    {
                        if (a == b) continue;
                        yield return new[] { (charm.InstanceId, cell), (a.InstanceId, left), (b.InstanceId, right) };
                    }
                }
            }
        }

        /// <summary>대상에게서 카테고리를 물려받는 것 - 1.0.33 침과 1.1.0 나침반.</summary>
        private static bool InheritsTarget(CharmDefinition definition) =>
            PositionalWorth.IsNeedle(definition) || Compass.Is(definition);

        /// <summary>대상을 찾는 칸들. 나침반은 부모 칸 전부, 1.0.33 침은 한 칸이다.</summary>
        private static IReadOnlyList<GridPos> TargetOffsets(CharmDefinition definition) =>
            Compass.Is(definition)
                ? definition.DependencyParents
                : new[] { new GridPos(definition.DependencyOffsetX, definition.DependencyOffsetY) };

        /// <summary>
        /// 목표대로 옮긴 배치. 못 옮기는 아이템을 움직이는 조합이면 null 이다 - 그 배치가 이기면
        /// 자동 배치가 그 칸에서 멈춘다.
        /// </summary>
        private static Arrangement? Place(
            PlacementProblem problem, Arrangement seed, (int Id, GridPos Cell)[] targets)
        {
            var positions = new Dictionary<int, GridPos>(seed.CharmPositions);
            var immovable = new HashSet<int>(problem.Charms.Where(charm => charm.Immovable).Select(charm => charm.InstanceId));
            var layout = seed.Tablets.Select((tablet, index) =>
                problem.Tablets[index].At(tablet.Position, tablet.Rotation)).ToList();
            foreach (var target in targets)
            {
                var from = positions[target.Id];
                if (from == target.Cell) continue;
                if (immovable.Contains(target.Id)) return null;
                foreach (var pair in positions)
                {
                    if (pair.Value != target.Cell) continue;
                    if (immovable.Contains(pair.Key)) return null;
                    positions[pair.Key] = from;
                    break;
                }
                // 석판이 가로막은 세 칸도 교환으로 비운다. 석판 인스턴스 순서와 회전은 보존한다.
                for (var index = 0; index < layout.Count; index++)
                {
                    if (layout[index].Position != target.Cell) continue;
                    layout[index] = problem.Tablets[index].At(from, layout[index].Rotation);
                    break;
                }
                positions[target.Id] = target.Cell;
            }
            return PlacementSolver.Score(problem, layout, positions);
        }
    }
}
