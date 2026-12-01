using SephPlanner.Core.Model;
using SephPlanner.Core.Tablets;
using SephPlanner.Core.Text;

namespace SephPlanner.Tests;

/// <summary>
/// 되뺀 층은 정의상 행렬과 맞으므로, 채택 여부는 "아이템을 옮겨도 그대로인가"로 가른다.
/// </summary>
public class FixedEffectTrackerTests
{
    private static FixedEffectResidualResult Extracted(params (int X, int Y, int Level)[] cells)
    {
        var result = new FixedEffectResidualResult { Status = FixedEffectResidualStatus.Extracted };
        foreach (var cell in cells)
            result.Cells.Add(new FixedEffectCell { Position = new GridPos(cell.X, cell.Y), Level = cell.Level });
        return result;
    }

    [Fact]
    public void TheFirstReadingIsAdopted()
    {
        var tracker = new FixedEffectTracker();

        tracker.Observe(Extracted((0, 0, 1)), sources: "t@0,0", arrangement: "a");

        Assert.True(tracker.Trustworthy);
        Assert.Null(tracker.Reason);
        Assert.Single(tracker.Layer);
    }

    [Fact]
    public void StayingTheSameAcrossArrangementsConfirmsIt()
    {
        var tracker = new FixedEffectTracker();

        tracker.Observe(Extracted((0, 0, 1)), "t@0,0", "a");
        tracker.Observe(Extracted((0, 0, 1)), "t@0,0", "b");

        Assert.True(tracker.ConfirmedAcrossArrangements);
        Assert.True(tracker.Trustworthy);
        Assert.False(tracker.Contradicted);
    }

    [Fact]
    public void ChangingWithTheArrangementIsReportedAsOurError()
    {
        var tracker = new FixedEffectTracker();

        tracker.Observe(Extracted((0, 0, 1)), "t@0,0", "a");
        tracker.Observe(Extracted((0, 0, 2)), "t@0,0", "b");
        Assert.False(tracker.Contradicted);

        tracker.Observe(Extracted((0, 0, 3)), "t@0,0", "c");

        Assert.True(tracker.Contradicted);
        Assert.False(tracker.Trustworthy);
        Assert.Contains("배치", tracker.Reason!.Korean);
    }

    /// <summary>
    /// 한 번 튄 뒤 확정된 층으로 돌아오는 것은 두 번째 어긋남이 아니다. 예전에는 튄 값을 기준으로
    /// 삼아 돌아오는 것까지 세었다(제보 5642c7be).
    /// </summary>
    [Fact]
    public void OneGlitchThatComesBackIsNotAContradiction()
    {
        var tracker = new FixedEffectTracker();

        tracker.Observe(Extracted((1, 4, 2)), "t@0,0", "a");
        tracker.Observe(Extracted((1, 4, 1)), "t@0,0", "b");
        Assert.Contains("1/2", tracker.Note);
        tracker.Observe(Extracted((1, 4, 2)), "t@0,0", "c");

        Assert.False(tracker.Contradicted);
        Assert.True(tracker.Trustworthy);
        Assert.Contains("돌아왔", tracker.Note);
        Assert.Equal(2, Assert.Single(tracker.Layer).Level);

        // 돌아온 뒤에는 셈이 처음부터다.
        tracker.Observe(Extracted((1, 4, 1)), "t@0,0", "d");
        Assert.False(tracker.Contradicted);
    }

    /// <summary>
    /// 벗어난 값이 아이템을 옮긴 뒤에도 그대로면 새 고정 효과다. 보상 석판을 바로 각인한 것이
    /// 아이템 이동과 겹치면 이렇게 보인다.
    /// </summary>
    [Fact]
    public void ANewLayerThatHoldsAcrossAMoveIsConfirmed()
    {
        var tracker = new FixedEffectTracker();

        tracker.Observe(Extracted((0, 0, 1)), "t@0,0", "a");
        tracker.Observe(Extracted((0, 0, 1), (1, 4, 2)), "t@0,0", "b");
        tracker.Observe(Extracted((0, 0, 1), (1, 4, 2)), "t@0,0", "c");

        Assert.False(tracker.Contradicted);
        Assert.True(tracker.ConfirmedAcrossArrangements);
        Assert.Contains("확정", tracker.Note);

        // 확정된 새 층에서 한 번 벗어나는 것은 다시 첫 번째다.
        tracker.Observe(Extracted((0, 0, 1)), "t@0,0", "d");
        Assert.False(tracker.Contradicted);
    }

    [Fact]
    public void AContradictionIsNotClearedByComingBack()
    {
        var tracker = new FixedEffectTracker();

        tracker.Observe(Extracted((0, 0, 1)), "t@0,0", "a");
        tracker.Observe(Extracted((0, 0, 2)), "t@0,0", "b");
        tracker.Observe(Extracted((0, 0, 3)), "t@0,0", "c");
        Assert.True(tracker.Contradicted);

        tracker.Observe(Extracted((0, 0, 1)), "t@0,0", "d");

        Assert.True(tracker.Contradicted);
        Assert.False(tracker.Trustworthy);
    }

    /// <summary>
    /// 모순을 알린 다음 폴링은 배치도 값도 그대로다. 그 관측이 모순을 풀면 막힘이 0.25초 만에 사라지고
    /// F8 이 열렸다.
    /// </summary>
    [Fact]
    public void TheNextUnchangedReadingKeepsTheContradiction()
    {
        var tracker = new FixedEffectTracker();

        tracker.Observe(Extracted((0, 0, 1)), "t@0,0", "a");
        tracker.Observe(Extracted((0, 0, 2)), "t@0,0", "b");
        tracker.Observe(Extracted((0, 0, 3)), "t@0,0", "c");
        tracker.Observe(Extracted((0, 0, 3)), "t@0,0", "c");

        Assert.True(tracker.Contradicted);
        Assert.False(tracker.Trustworthy);
        Assert.Contains("배치", tracker.Reason!.Korean);
    }

    [Fact]
    public void TheNextUnchangedReadingKeepsAnOverproduction()
    {
        var tracker = new FixedEffectTracker();
        tracker.Observe(Extracted((0, 0, 1)), "t@0,0", "a");
        tracker.Observe(
            new FixedEffectResidualResult { Status = FixedEffectResidualStatus.Overproduced, Reason = Phrase.Verbatim("칸 (0, 0)") },
            "t@0,0", "a");

        tracker.Observe(Extracted((0, 0, 1)), "t@0,0", "a");

        Assert.True(tracker.Contradicted);
        Assert.False(tracker.Trustworthy);
        Assert.Equal("칸 (0, 0)", tracker.Reason!.Korean);
    }

    [Fact]
    public void AContradictionClearsWhenTheLayerHoldsAcrossAMove()
    {
        var tracker = new FixedEffectTracker();
        tracker.Observe(Extracted((0, 0, 1)), "t@0,0", "a");
        tracker.Observe(Extracted((0, 0, 2)), "t@0,0", "b");
        tracker.Observe(Extracted((0, 0, 3)), "t@0,0", "c");

        tracker.Observe(Extracted((0, 0, 3)), "t@0,0", "d");

        Assert.False(tracker.Contradicted);
        Assert.True(tracker.Trustworthy);
        Assert.Null(tracker.Reason);
    }

    [Fact]
    public void AnEngravedTabletChangesTheLayerWithoutBlame()
    {
        var tracker = new FixedEffectTracker();

        tracker.Observe(Extracted((0, 0, 1)), "t@0,0", "a");
        tracker.Observe(Extracted((0, 0, 1), (1, 0, 2)), sources: "", arrangement: "b");
        tracker.Observe(Extracted((0, 0, 1), (1, 0, 2)), sources: "", arrangement: "c");

        Assert.False(tracker.Contradicted);
        Assert.True(tracker.Trustworthy);
        Assert.Equal(2, tracker.Layer.Count);
    }

    [Fact]
    public void AMidTransactionReadingKeepsTheLayer()
    {
        var tracker = new FixedEffectTracker();
        tracker.Observe(Extracted((0, 0, 1)), "t@0,0", "a");

        tracker.Observe(
            new FixedEffectResidualResult { Status = FixedEffectResidualStatus.Unsettled, Reason = Phrase.Verbatim("정리 중") },
            "t@0,0", "b");

        Assert.True(tracker.Trustworthy);
        Assert.Single(tracker.Layer);
        Assert.Equal("정리 중", tracker.Reason!.Korean);
    }

    [Fact]
    public void OverproductionIsNeverAbsorbed()
    {
        var tracker = new FixedEffectTracker();
        tracker.Observe(Extracted((0, 0, 1)), "t@0,0", "a");

        tracker.Observe(
            new FixedEffectResidualResult { Status = FixedEffectResidualStatus.Overproduced, Reason = Phrase.Verbatim("칸 (0, 0)") },
            "t@0,0", "b");

        Assert.True(tracker.Contradicted);
        Assert.False(tracker.Trustworthy);
    }

    /// <summary>
    /// 친타마니는 발동하며 가방에서 사라지고 칸에 +3 을 남긴다. 그 몫을 되뺀 값에 두면 아이템이 빠지는
    /// 것과 층이 바뀌는 것이 함께 보여 두 번 만에 모순이 됐다(제보 9fac8a07, 참가자). 표는 참가자도
    /// 읽으므로 되빼기 전에 뺀다.
    /// </summary>
    [Fact]
    public void ChintamaniBonusesSubtractedBeforeTrackingDoNotLookLikeTheArrangement()
    {
        var first = new[] { new FixedEffectCell { Position = new GridPos(5, 3), Level = 3 } };
        var both = new[]
        {
            new FixedEffectCell { Position = new GridPos(5, 3), Level = 3 },
            new FixedEffectCell { Position = new GridPos(5, 4), Level = 3 },
        };
        var none = Array.Empty<FixedEffectCell>();

        var raw = new FixedEffectTracker();
        raw.Observe(Extracted(), "t@0,0", "a");
        raw.Observe(Extracted((5, 3, 3)), "t@0,0", "b");
        raw.Observe(Extracted((5, 3, 3), (5, 4, 3)), "t@0,0", "c");
        Assert.True(raw.Contradicted);

        var known = new FixedEffectTracker();
        known.Observe(ComboEngravings.Without(Extracted(), none), "t@0,0", "a");
        known.Observe(ComboEngravings.Without(Extracted((5, 3, 3)), first), "t@0,0", "b");
        known.Observe(ComboEngravings.Without(Extracted((5, 3, 3), (5, 4, 3)), both), "t@0,0", "c");
        Assert.False(known.Contradicted);
        Assert.True(known.Trustworthy);
        Assert.Empty(known.Layer);
    }

    [Fact]
    public void ANewRunStartsFromNothing()
    {
        var tracker = new FixedEffectTracker();
        tracker.Observe(Extracted((0, 0, 1)), "t@0,0", "a");

        tracker.Reset();

        Assert.Empty(tracker.Layer);
        Assert.False(tracker.Trustworthy);
    }
}
