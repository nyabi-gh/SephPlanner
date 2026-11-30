using SephPlanner.Core.Planning;
using SephPlanner.Core.Solver;
using SephPlanner.Core.Text;
using static SephPlanner.Core.Text.Localization;

namespace SephPlanner.Core.Runtime
{
    public sealed class AutoPlaceContext
    {
        public PlanRunState? Runner { get; set; }
        public bool CatalogVerified { get; set; }
        public string CatalogGeneration { get; set; } = "";
        public PlanVerificationStatus RuntimeVerification { get; set; }
        public string RuntimeVerificationReason { get; set; } = "";
        public string CurrentPlacementFingerprint { get; set; } = "";
        public bool IsMultiplayer { get; set; }
        public bool AllowMultiplayer { get; set; }

        /// <summary>설정 창 단축키 이름. 멀티 거절 사유가 켜는 곳을 말할 때 쓴다.</summary>
        public string SettingsKey { get; set; } = "";

        /// <summary>네트워크 세션이 살아 있는가. 호스트든 참가자든 상관없다 - 쓰기가 나갈 곳이 있는지다.</summary>
        public bool SessionActive { get; set; }

        /// <summary>가방 쓰기가 그 자리에서 반영되는가(호스트). 참가자는 걸음마다 서버 왕복을 기다린다.</summary>
        public bool WritesLandImmediately { get; set; }

        /// <summary>
        /// 앞선 적용이 아직 도는 중인가. 참가자 세션에서는 걸음마다 서버 왕복을 기다리므로 수 초가
        /// 걸린다. 그동안 안내 줄이 계속 키를 광고하면 눌러야만 진행 중인 줄 알게 된다.
        /// </summary>
        public bool Applying { get; set; }
        public bool RecoveryRequired { get; set; }
        public bool Previewing { get; set; }

        /// <summary>내 플레이어가 쓰러져 있다. 멀티에서는 동료가 살릴 때까지 런이 이어져 계획은 계속 보인다.</summary>
        public bool Downed { get; set; }

        /// <summary>가방이나 상점에서 아이템을 집어 들고 있다.</summary>
        public bool HoldingItem { get; set; }
    }

    public sealed class AutoPlaceDecision
    {
        private AutoPlaceDecision(bool allowed, string reason)
        {
            Allowed = allowed;
            Reason = reason;
        }

        public bool Allowed { get; }
        public string Reason { get; }

        public static AutoPlaceDecision Allow() => new AutoPlaceDecision(true, Tr("자동 배치를 실행할 수 있습니다."));

        public static AutoPlaceDecision Deny(string reason) => new AutoPlaceDecision(false, reason);
    }

    public static class AutoPlacePolicy
    {
        /// <summary>멀티 세션의 거절 사유. 이 정책과 적용기의 사전 검증이 같은 말을 쓴다.</summary>
        public static Phrase MultiplayerLocked(string settingsKey) =>
            new Phrase("멀티플레이 세션에서는 자동 배치를 실행하지 않습니다. 함께하는 사람의 동의를 받은 뒤 설정({0})의 ‘멀티 자동 배치’에서 켤 수 있습니다.", settingsKey);

        /// <summary>참가자가 도중에 맞붙는 계획을 적용하려 할 때의 거절 사유. 정책과 적용기가 같은 말을 쓴다.</summary>
        public static Phrase TransitCombineRefused() =>
            new Phrase("방에 참가한 쪽에서는 옮기는 도중에 게임이 합칠 아티팩트가 맞붙어 자동 배치를 실행하지 않습니다.");

        /// <summary>
        /// 쓰러진 동안의 거절 사유. 정책과 적용기가 같은 말을 쓴다. 죽은 플레이어의 가방 쓰기를 서버가 어떻게 다루는지
        /// 확인하지 못해 막는다.
        /// </summary>
        public static Phrase DownedRefused() =>
            new Phrase("쓰러져 있는 동안에는 자동 배치를 실행하지 않습니다. 부활한 뒤 다시 시도하세요.");

        /// <summary>
        /// 아이템을 집어 든 동안의 거절 사유. 정책과 적용기가 같은 말을 쓴다. 게임의 집기는 아이템이 아니라 칸을 쥐고 있어서
        /// (<c>UI_NewItemPicker.CurrentPickedUp</c>), 자동 배치가 그 칸에 다른 아이템을 옮겨 놓으면 뒤이은 판매·놓기가 그 아이템에 걸린다.
        /// 집기를 우리가 풀면 게임 UI 상태를 바꾸게 되므로 거절한다.
        /// </summary>
        public static Phrase HoldingItemRefused() =>
            new Phrase("아이템을 집어 든 동안에는 자동 배치를 실행하지 않습니다. 아이템을 내려놓은 뒤 다시 시도하세요.");

        public static AutoPlaceDecision Evaluate(AutoPlaceContext context)
        {
            if (context.Applying) return AutoPlaceDecision.Deny(Tr("자동 배치가 아직 진행 중입니다."));
            if (context.RecoveryRequired)
                return AutoPlaceDecision.Deny(Tr("이전 명령의 서버 반영이 불확실해 자동 배치를 잠갔습니다. 방에 재접속한 뒤 시도하세요."));
            if (context.Previewing)
                return AutoPlaceDecision.Deny(Tr("후보 미리보기 중입니다. 현재 가방 배치로 돌아온 뒤 자동 배치를 실행하세요."));
            if (context.Downed) return AutoPlaceDecision.Deny(DownedRefused().ToString());
            if (context.HoldingItem) return AutoPlaceDecision.Deny(HoldingItemRefused().ToString());

            var state = context.Runner;
            if (state is null) return AutoPlaceDecision.Deny(Tr("계획 데이터가 아직 준비되지 않았습니다."));
            if (state.Error is not null) return AutoPlaceDecision.Deny(Tr("계산 실패 - {0}", state.Error));
            // 무엇을 해야 하는지까지 말한다. 이 거절은 잠깐 뒤면 저절로 풀리는 것이라, 이유만
            // 적어 두면 눌러도 아무 일이 없는 것으로 읽힌다.
            if (state.Latest is null && (state.IsBusy || state.HasPending || !state.IsCurrent))
                return AutoPlaceDecision.Deny(Tr("최신 게임 상태의 계획을 계산 중입니다. 잠시 뒤 다시 누르세요."));

            var plan = state.Latest;
            if (plan is null) return AutoPlaceDecision.Deny(Tr("옮길 것이 없습니다."));
            if (plan.RequestGeneration <= 0 || plan.RequestGeneration != state.PublishedGeneration)
                return AutoPlaceDecision.Deny(Tr("지금 보이는 계획이 최신 요청의 것이 아닙니다. 잠시 뒤 다시 누르세요."));
            if (!context.CatalogVerified || plan.CatalogGeneration != context.CatalogGeneration)
                return AutoPlaceDecision.Deny(
                    Tr("석판 효과 계산을 검증하지 못해 자동 배치를 사용할 수 없습니다. ‘아이템 데이터 다시 읽기’(기본 F9)를 실행하세요."));
            if (!plan.Verification.Passed) return AutoPlaceDecision.Deny(plan.Verification.Reason);
            if (context.RuntimeVerification != PlanVerificationStatus.Passed)
            {
                return AutoPlaceDecision.Deny(
                    context.RuntimeVerificationReason.Length > 0
                        ? context.RuntimeVerificationReason
                        : Tr("실시간 시뮬레이션 검증이 끝나지 않아 자동 배치를 사용할 수 없습니다."));
            }
            if (plan.PlacementFingerprint.Length == 0 ||
                plan.PlacementFingerprint != context.CurrentPlacementFingerprint)
                return AutoPlaceDecision.Deny(Tr("배치 계산 이후 게임 상태가 바뀌어 최신 계획을 기다립니다."));
            // 놓을 자리가 없는 석판이 있으면 계획이 목표를 비우므로, 사유를 가르지 않으면
            // "옮길 것이 없습니다"가 되어 화면의 경고와 딴소리를 하게 된다.
            if (plan.Best.UnplacedTablets > 0)
                return AutoPlaceDecision.Deny(
                    Tr("석판 {0}개를 놓을 자리가 없어 자동 배치를 실행하지 않습니다.", plan.Best.UnplacedTablets));
            if (plan.Best.WrongSideCharms.Count > 0)
                return AutoPlaceDecision.Deny(Tr("대립의 천칭을 있어야 할 쪽에 두지 못해 자동 배치를 실행하지 않습니다."));
            if (plan.Best.UnretainedCharms.Count > 0)
                return AutoPlaceDecision.Deny(Tr("사용 유지 조건을 만족하는 배치를 찾지 못해 자동 배치를 실행하지 않습니다."));
            if (plan.Best.CombinedCharms.Count > 0)
                return AutoPlaceDecision.Deny(Tr("게임이 합칠 아티팩트를 떼어 두지 못해 자동 배치를 실행하지 않습니다."));
            if (plan.CombinesInTransit && !context.WritesLandImmediately)
                return AutoPlaceDecision.Deny(TransitCombineRefused().ToString());
            if (plan.HasUnapprovedDeactivation || !ActivationPolicy.AllowsTransition(plan.Current, plan.Best))
                return AutoPlaceDecision.Deny(Tr("끄기 허용 없이 아티팩트를 새로 비활성화하는 배치는 적용하지 않습니다."));
            if (!plan.HasPlacementChanges || plan.Targets.Count == 0)
                return AutoPlaceDecision.Deny(Tr("옮길 것이 없습니다."));
            // 멀티 세션은 기본으로 잠근다. 개발사가 금지한 것은 아니고 인벤토리 동기화 구현을
            // 바꾸는 중이라 잠가 두는 편이 안전하다고 답했다(docs/LEGAL.md "받은 답변"). 그래서
            // 켜는 길은 두되 기본은 꺼짐이다. 켜면 호스트와 참가자 양쪽에서 돈다 - 이동은
            // CmdSwap, 회전은 CmdDoClickAction 으로 게임 자신이 클라이언트에게 열어 둔 길이 있다
            // (docs/RESEARCH.md 의 "멀티플레이").
            if (context.IsMultiplayer && !context.AllowMultiplayer)
                return AutoPlaceDecision.Deny(MultiplayerLocked(context.SettingsKey).ToString());
            if (!context.SessionActive)
                return AutoPlaceDecision.Deny(Tr("네트워크 세션이 없어 자동 배치를 실행할 수 없습니다."));

            return AutoPlaceDecision.Allow();
        }
    }
}
