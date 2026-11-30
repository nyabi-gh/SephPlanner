using SephPlanner.Core.Planning;
using SephPlanner.Core.Runtime;

namespace SephPlanner.Tests;

public class AutoPlacePolicyTests
{
    [Fact]
    public void UnapprovedDeactivationIsCheckedEvenWhenThePlanFlagIsMissing()
    {
        var context = Context();
        var plan = context.Runner!.Latest!;
        plan.Current.CharmPositions[99] = new SephPlanner.Core.Model.GridPos(0, 0);
        plan.Best.UnpreservedCharms.Add(99);
        Assert.False(plan.HasUnapprovedDeactivation);
        var denied = AutoPlacePolicy.Evaluate(context);
        Assert.False(denied.Allowed);
        Assert.Contains("끄기 허용", denied.Reason);
    }

    [Fact]
    public void UnsatisfiedRetentionBlocksAutoPlacement()
    {
        var context = Context();
        context.Runner!.Latest!.Best.UnretainedCharms.Add(1);
        var decision = AutoPlacePolicy.Evaluate(context);
        Assert.False(decision.Allowed);
        Assert.Contains("사용 유지", decision.Reason);
    }

    [Fact]
    public void AnUnconfirmedWriteBlocksEvenWithoutANewPlan()
    {
        var decision = AutoPlacePolicy.Evaluate(new AutoPlaceContext { RecoveryRequired = true });
        Assert.False(decision.Allowed);
        Assert.Contains("재접속", decision.Reason);
    }
    [Fact]
    public void AVerifiedCurrentPlanIsAllowed()
    {
        Assert.True(AutoPlacePolicy.Evaluate(Context()).Allowed);
    }

    [Fact]
    public void AStalePlanIsDeniedBeforeItCanBeApplied()
    {
        var context = Context();
        context.Runner!.RequestedGeneration++;
        context.CurrentPlacementFingerprint = "changed-placement";

        var decision = AutoPlacePolicy.Evaluate(context);

        Assert.False(decision.Allowed);
        Assert.Contains("최신", decision.Reason);
    }

    [Fact]
    public void RecommendationRefreshDoesNotBlockAnUnchangedVerifiedPlacement()
    {
        var context = Context();
        context.Runner!.RequestedGeneration++;
        context.Runner.IsBusy = true;
        context.Runner.HasPending = true;
        Assert.True(AutoPlacePolicy.Evaluate(context).Allowed);
        context.CurrentPlacementFingerprint = "changed-placement";
        Assert.False(AutoPlacePolicy.Evaluate(context).Allowed);
    }

    [Fact]
    public void PreviewCannotApplyTheUnderlyingInventoryPlan()
    {
        var context = Context();
        context.Previewing = true;
        var decision = AutoPlacePolicy.Evaluate(context);
        Assert.False(decision.Allowed);
        Assert.Contains("미리보기", decision.Reason);
    }

    /// <summary>멀티에서 쓰러진 동안에도 계획은 보인다. 적용기가 거절할 것을 안내 줄이 F8 로 광고하지 않게 정책도 거절한다.</summary>
    [Fact]
    public void ADownedPlayerIsNotOfferedAutoPlace()
    {
        var context = Context();
        Assert.True(AutoPlacePolicy.Evaluate(context).Allowed);
        context.Downed = true;
        var decision = AutoPlacePolicy.Evaluate(context);
        Assert.False(decision.Allowed);
        Assert.Equal(AutoPlacePolicy.DownedRefused().ToString(), decision.Reason);
    }

    [Fact]
    public void HoldingAnItemRefusesAutoPlace()
    {
        var context = Context();
        context.HoldingItem = true;
        var decision = AutoPlacePolicy.Evaluate(context);
        Assert.False(decision.Allowed);
        Assert.Equal(AutoPlacePolicy.HoldingItemRefused().ToString(), decision.Reason);
    }

    [Fact]
    public void UnpublishedPlanIsRejectedEvenWithMatchingPlacement()
    {
        var context = Context();
        context.Runner!.Latest!.RequestGeneration++;

        var decision = AutoPlacePolicy.Evaluate(context);

        Assert.False(decision.Allowed);

        // 잠깐 뒤면 저절로 풀리는 거절이다. 내부 용어로 적으면 눌러도 아무 일이 없는 것으로 읽힌다.
        Assert.Contains("잠시 뒤 다시 누르세요", decision.Reason);
    }

    [Fact]
    public void ARealtimeSimulationFailureUsesTheSameReason()
    {
        var context = Context();
        context.RuntimeVerification = PlanVerificationStatus.Failed;
        context.RuntimeVerificationReason = "시뮬레이터 불일치";

        var decision = AutoPlacePolicy.Evaluate(context);

        Assert.False(decision.Allowed);
        Assert.Equal("시뮬레이터 불일치", decision.Reason);
    }

    [Fact]
    public void APlanFromAnotherCatalogGenerationIsDenied()
    {
        var context = Context();
        context.CatalogGeneration = "new-catalog";

        var decision = AutoPlacePolicy.Evaluate(context);

        Assert.False(decision.Allowed);
        Assert.Contains("석판 효과 계산을 검증하지 못해", decision.Reason);
        Assert.Contains("아이템 데이터 다시 읽기", decision.Reason);
    }

    [Fact]
    public void ACoreVerificationFailureKeepsItsExactReason()
    {
        var context = Context();
        context.Runner!.Latest!.Verification = new PlanVerification
        {
            Status = PlanVerificationStatus.Failed,
            Reason = "비활성 행렬 불일치",
        };

        var decision = AutoPlacePolicy.Evaluate(context);

        Assert.False(decision.Allowed);
        Assert.Equal("비활성 행렬 불일치", decision.Reason);
    }

    [Fact]
    public void AMultiplayerSessionIsDeniedUnlessItWasOpenedOnPurpose()
    {
        var context = Context();
        context.IsMultiplayer = true;
        context.SettingsKey = "Ctrl + F3";

        var decision = AutoPlacePolicy.Evaluate(context);

        Assert.False(decision.Allowed);
        Assert.Contains("멀티플레이", decision.Reason);
        Assert.Contains("설정(Ctrl + F3)의 ‘멀티 자동 배치’", decision.Reason);
    }

    /// <summary>
    /// 호스트와 참가자를 가리지 않는다. 이동은 <c>CmdSwap</c>, 회전은 <c>CmdDoClickAction</c> 으로
    /// 게임이 클라이언트에게 열어 둔 길이 있다(docs/RESEARCH.md 의 "멀티플레이"). 한때 여기서
    /// 클라이언트를 막았는데, "호스트에서만 된다"를 정책이 아니라 사실로 잘못 알았기 때문이다.
    /// </summary>
    [Fact]
    public void OpeningMultiplayerAllowsHostAndClientAlike()
    {
        var context = Context();
        context.IsMultiplayer = true;
        context.AllowMultiplayer = true;

        Assert.True(AutoPlacePolicy.Evaluate(context).Allowed);
    }

    /// <summary>세션 자체가 없으면 쓰기가 나갈 곳이 없다.</summary>
    [Fact]
    public void NoNetworkSessionIsDenied()
    {
        var context = Context();
        context.SessionActive = false;

        var decision = AutoPlacePolicy.Evaluate(context);

        Assert.False(decision.Allowed);
        Assert.Contains("네트워크 세션", decision.Reason);
    }

    /// <summary>
    /// 참가자 세션의 적용은 걸음마다 서버 왕복을 기다려 수 초가 걸린다. 그동안 판정이 허용으로
    /// 남으면 안내 줄이 계속 키를 광고하고, 눌러야만 진행 중인 줄 알게 된다.
    /// </summary>
    [Fact]
    public void AnApplyInFlightDeniesTheNextOne()
    {
        var context = Context();
        context.Applying = true;

        var decision = AutoPlacePolicy.Evaluate(context);

        Assert.False(decision.Allowed);
        Assert.Contains("진행 중", decision.Reason);
    }

    /// <summary>
    /// 놓을 자리가 없는 석판이 있으면 계획이 목표를 비운다. 사유를 가르지 않으면 "옮길 것이
    /// 없습니다"가 되어, 같은 화면의 경고("석판 N개는 놓을 자리가 없어…")와 딴소리를 한다.
    /// </summary>
    [Fact]
    public void UnplacedTabletsSayWhatIsActuallyWrong()
    {
        var context = Context();
        context.Runner!.Latest!.Best.UnplacedTablets = 2;

        var decision = AutoPlacePolicy.Evaluate(context);

        Assert.False(decision.Allowed);
        Assert.Contains("석판 2개", decision.Reason);
    }

    /// <summary>
    /// 끝 배치는 재료를 떼어 두지만 옮기는 도중에 맞붙는 계획. 참가자는 걸음마다 서버 왕복을 기다리는 사이 게임이
    /// 합쳐 버리므로 막는다.
    /// </summary>
    [Fact]
    public void MaterialsMeetingOnTheWayAreRefusedToAParticipant()
    {
        var context = Context();
        context.Runner!.Latest!.CombinesInTransit = true;
        context.WritesLandImmediately = false;

        var decision = AutoPlacePolicy.Evaluate(context);

        Assert.False(decision.Allowed);
        Assert.Contains("옮기는 도중", decision.Reason);
    }

    /// <summary>호스트는 한 프레임에 다 옮겨 게임이 중간 배치를 합치지 않는다.</summary>
    [Fact]
    public void MaterialsMeetingOnTheWayAreAppliedByTheHost()
    {
        var context = Context();
        context.Runner!.Latest!.CombinesInTransit = true;
        context.WritesLandImmediately = true;

        Assert.True(AutoPlacePolicy.Evaluate(context).Allowed);
    }

    private static AutoPlaceContext Context()
    {
        var plan = new Plan
        {
            RequestGeneration = 1,
            CatalogGeneration = "catalog",
            PlacementFingerprint = "placement",
            HasPlacementChanges = true,
            Verification = new PlanVerification
            {
                Status = PlanVerificationStatus.Passed,
                Reason = "ok",
            },
            Targets = { new PlanTarget { InstanceId = 1 } },
        };
        return new AutoPlaceContext
        {
            Runner = new PlanRunState
            {
                Latest = plan,
                RequestedGeneration = 1,
                PublishedGeneration = 1,
            },
            CatalogVerified = true,
            CatalogGeneration = "catalog",
            RuntimeVerification = PlanVerificationStatus.Passed,
            CurrentPlacementFingerprint = "placement",
            SessionActive = true,
        };
    }
}
