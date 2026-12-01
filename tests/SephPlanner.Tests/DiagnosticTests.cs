using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using SephPlanner.Core.Extensions;
using SephPlanner.Core.Model;
using SephPlanner.Core.Planning;
using SephPlanner.Core.Runtime;
using SephPlanner.Core.Solver;
using SephPlanner.Core.Tablets;
using SephPlanner.Diagnostics;
using SephPlanner.Plugin;
using SephPlanner.Plugin.Net;

namespace SephPlanner.Tests;

public sealed class DiagnosticTests
{
    [Fact]
    public void AutomaticReportKeepsIncidentLogWhenGameStateCollectionFails()
    {
        using var directory = new DiagnosticTestDirectory();
        var log = new DiagnosticText();
        log.Append(@"오류: C:\Users\Someone\game\file.cs");
        var atFailure = log.Snapshot();
        log.Append("나중에 발생한 로그");
        var capture = new DiagnosticCapture(log, _ => { }, directory.Path);
        capture.Collect("inventory-snapshot.json", () => throw new InvalidOperationException("읽기 실패"));
        capture.Finish("검증용", ReplayPreferences.From(PlanPreferences.None),
            incident: new { Trigger = "automatic", Detail = "계산 실패" }, incidentLog: atFailure);
        using var stream = new MemoryStream(DiagnosticArchive.Create(capture.Files));
        var files = DiagnosticArchive.Read(stream);
        Assert.DoesNotContain("Someone", files["sephplanner.log"]);
        Assert.DoesNotContain("나중에 발생한 로그", files["sephplanner.log"]);
        using var report = JsonDocument.Parse(files["report.json"]);
        Assert.Equal("automatic", report.RootElement.GetProperty("Incident").GetProperty("Trigger").GetString());
        Assert.True(capture.HasFailures);
    }

    [Fact]
    public void AutomaticReportsShareManualThrottleAndDoNotSpendBudgetWhenLimited()
    {
        var now = TimeSpan.Zero;
        var throttle = new DiagnosticUploadThrottle(TimeSpan.FromMinutes(1), () => now);
        var policy = new AutomaticDiagnosticPolicy();
        Assert.True(throttle.TryStart(out _));
        Assert.False(policy.TryAccept("오류", throttle));
        now += TimeSpan.FromMinutes(1);
        Assert.True(policy.TryAccept("오류", throttle));
        Assert.False(throttle.TryStart(out _));
        now += TimeSpan.FromMinutes(1);
        Assert.False(policy.TryAccept("오류", throttle));
        Assert.True(throttle.TryStart(out _));
    }

    /// <summary>
    /// 전송 간격에만 막힌 오류는 나중에 다시 내밀 것으로, 이미 받은 오류는 끝난 것으로 알린다. 매 프레임 나는 예외는
    /// 이것을 보고 다시 내밀지 정한다 - 막힌 한 번으로 끝내면 그 실행 내내 진단이 올라가지 않았다.
    /// </summary>
    [Fact]
    public void AutomaticReportBlockedOnlyByTheIntervalIsRetriedLater()
    {
        var now = TimeSpan.Zero;
        var throttle = new DiagnosticUploadThrottle(TimeSpan.FromMinutes(1), () => now);
        var policy = new AutomaticDiagnosticPolicy();
        Assert.True(throttle.TryStart(out _));
        Assert.False(throttle.Ready);

        Assert.False(policy.TryAccept("오류", throttle, out var later));
        Assert.True(later);

        now += TimeSpan.FromMinutes(1);
        Assert.True(throttle.Ready);
        Assert.True(policy.TryAccept("오류", throttle, out later));
        Assert.False(later);

        now += TimeSpan.FromMinutes(1);
        Assert.False(policy.TryAccept("오류", throttle, out later));
        Assert.False(later);
        Assert.True(throttle.Ready);
    }

    [Fact]
    public void AutomaticReportsHaveABoundedSessionBudget()
    {
        var now = TimeSpan.Zero;
        var throttle = new DiagnosticUploadThrottle(TimeSpan.FromMinutes(1), () => now);
        var policy = new AutomaticDiagnosticPolicy();
        for (var i = 0; i < AutomaticDiagnosticPolicy.SessionLimit; i++)
        {
            now += TimeSpan.FromMinutes(1);
            Assert.True(policy.TryAccept("오류 " + (char)('A' + i), throttle));
        }
        now += TimeSpan.FromMinutes(1);
        Assert.False(policy.TryAccept("다른 오류", throttle));
        Assert.False(policy.TryAccept("오류 A", throttle));
    }

    [Fact]
    public void SameErrorWithDifferentCellsCountsOnce()
    {
        var now = TimeSpan.Zero;
        var throttle = new DiagnosticUploadThrottle(TimeSpan.FromMinutes(1), () => now);
        var policy = new AutomaticDiagnosticPolicy();

        now += TimeSpan.FromMinutes(1);
        Assert.True(policy.TryAccept("칸 (1,1) 레벨 0 != 게임 1", throttle));
        now += TimeSpan.FromMinutes(1);
        Assert.False(policy.TryAccept("칸 (2,0) 레벨 0 != 게임 3", throttle));
        now += TimeSpan.FromMinutes(1);
        Assert.True(policy.TryAccept("칸 (2,0) 배수 0 != 게임 2", throttle));
    }

    /// <summary>
    /// 한 세션의 같은 원인이 칸 수만 달라 세 번 올라갔다(제보 6d50beb6·fa581f2a·990421e4).
    /// </summary>
    [Fact]
    public void TheSameCellListWithADifferentLengthCountsOnce()
    {
        var now = TimeSpan.Zero;
        var throttle = new DiagnosticUploadThrottle(TimeSpan.FromMinutes(1), () => now);
        var policy = new AutomaticDiagnosticPolicy();
        const string stage = "고정 효과 원본 불일치|고정 효과 원본과 게임 행렬에서 되뺀 값이 다릅니다: 원본 없음, 되뺀 값 ";

        now += TimeSpan.FromMinutes(1);
        Assert.True(policy.TryAccept(stage + "(5,3)=레벨 1 (0,6)=레벨 1 (4,6)=레벨 1 (4,13)=레벨 1", throttle));
        now += TimeSpan.FromMinutes(1);
        Assert.False(policy.TryAccept(stage + "(5,3)=레벨 1", throttle));
        now += TimeSpan.FromMinutes(1);
        Assert.False(policy.TryAccept(stage + "(5,3)=레벨 1 (0,6)=레벨 1", throttle));

        now += TimeSpan.FromMinutes(1);
        Assert.True(policy.TryAccept(stage + "(5,3)=레벨 1/배수 2", throttle));
        now += TimeSpan.FromMinutes(1);
        Assert.True(policy.TryAccept(
            "고정 효과 원본 불일치|고정 효과 원본과 게임 행렬에서 되뺀 값이 다릅니다: 원본 (1,1)=레벨 2, 되뺀 값 (5,3)=레벨 1",
            throttle));
    }

    /// <summary>
    /// 새 판에 전 칸 제한 해제가 남은 채, 플레이어가 각인할 때마다 원본이 늘어 같은 원인이 세 번
    /// 올라갔다(제보 8f7c6d82·bbb0ab6a·f52a02e1). 원본에 음수 레벨과 "외 N칸" 이 섞여도 하나다.
    /// </summary>
    [Fact]
    public void AGrowingOriginalWithTheSameLeftoverCountsOnce()
    {
        var now = TimeSpan.Zero;
        var throttle = new DiagnosticUploadThrottle(TimeSpan.FromMinutes(1), () => now);
        var policy = new AutomaticDiagnosticPolicy();
        const string stage = "고정 효과 원본 불일치|";

        static List<FixedEffectCell> Engraved(params (int X, int Y, int Level)[] cells) =>
            cells.Select(c => new FixedEffectCell { Position = new GridPos(c.X, c.Y), Level = c.Level }).ToList();
        static List<FixedEffectCell> WithLeftover(List<FixedEffectCell> original)
        {
            var residual = new List<FixedEffectCell>();
            for (var y = 0; y < 6; y++)
                for (var x = 0; x < 6 && residual.Count < 32; x++)
                {
                    var level = original.FirstOrDefault(c => c.Position == new GridPos(x, y))?.Level ?? 0;
                    residual.Add(new FixedEffectCell { Position = new GridPos(x, y), Level = level, IgnoreCriteria = 1 });
                }
            return residual;
        }

        var none = Engraved();
        var two = Engraved((4, 0, 2), (5, 1, 2));
        var many = Engraved((4, 0, 2), (5, 1, 2), (5, 2, 5), (1, 2, 2), (3, 2, 3), (4, 2, 2), (5, 4, 1), (3, 0, 2),
            (0, 4, 1), (0, 3, 2), (0, 5, -1), (1, 4, 1), (2, 4, 1), (1, 3, 1));

        var first = FixedEffectResidual.SameCause(none, WithLeftover(none));
        Assert.Equal(first, FixedEffectResidual.SameCause(two, WithLeftover(two)));
        Assert.Equal(first, FixedEffectResidual.SameCause(many, WithLeftover(many)));

        now += TimeSpan.FromMinutes(1);
        Assert.True(policy.TryAccept(stage + first, throttle));
        now += TimeSpan.FromMinutes(1);
        Assert.False(policy.TryAccept(stage + FixedEffectResidual.SameCause(many, WithLeftover(many)), throttle));
    }

    [Fact]
    public void GameLogKeepsOnlyWarningsAndErrors()
    {
        var log = new DiagnosticText();
        var at = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        log.Append("우리 줄");
        log.AppendGame(GameLogKind.Log, "Kick 닉네임", "", at);
        log.AppendGame(GameLogKind.Warning, "Buff 12 overwritten", "스택", at);
        log.AppendGame(GameLogKind.Error, "이미 권한이 있음", "GridInventory.GetPermission ()\nGridInventory.LocalAddStorage ()", at);

        var text = log.Snapshot();

        Assert.StartsWith("우리 줄", text);
        Assert.DoesNotContain("Kick", text);
        Assert.Contains("[Warning] Buff 12 overwritten", text);
        Assert.DoesNotContain("스택", text);
        Assert.Contains("[Error] 이미 권한이 있음", text);
        Assert.Contains("    GridInventory.LocalAddStorage ()", text);
    }

    [Fact]
    public void RepeatedGameLogLinesAreCountedOnce()
    {
        var log = new DiagnosticText();
        var at = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 500; i++) log.AppendGame(GameLogKind.Error, "Multiply Level Not Found (1, 2)", "", at.AddSeconds(i));

        var text = log.Snapshot();

        Assert.Single(text.Split('\n'), line => line.Contains("Multiply Level Not Found"));
        Assert.Contains("(500회, 마지막 " + at.AddSeconds(499).ToString("O") + ")", text);
    }

    [Fact]
    public void GameLogStaysWithinItsBudget()
    {
        var log = new DiagnosticText();
        var at = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 5000; i++) log.AppendGame(GameLogKind.Error, "오류 " + i + new string('x', 100), "", at);

        var text = log.Snapshot();

        Assert.True(Encoding.UTF8.GetByteCount(text) < DiagnosticArchive.MaximumGameLogBytes * 2);
        Assert.Contains("오류 4999", text);
        Assert.DoesNotContain("오류 0x", text);
    }

    [Theory]
    [InlineData("Aborting host connect: lobby run already in progress (locked pw='hunter2').", "hunter2")]
    [InlineData("Joined locked lobby. password='abc', saved='def'. Leaving.", "def")]
    [InlineData("Attempted to add a UI element for member Kim Chulsoo, the attempted failed", "Chulsoo")]
    [InlineData("Error joining lobby AB12CD: timeout", "AB12CD")]
    [InlineData("1A2B3C4D : DIFF VERSION LOBBY 1.1.0 != 1.1.1", "1A2B3C4D")]
    [InlineData("e3b0c44298fc1c149afbf4c8996fb924 : DIFF VERSION LOBBY 1.0.33 != 1.1.1", "e3b0c442")]
    [InlineData("[SteamInvitation] Lobby data unavailable: 1A2B3C4D", "1A2B3C4D")]
    [InlineData("[SteamInvitation] Join 1A2B3C4D failed (Join): timeout", "1A2B3C4D")]
    [InlineData("[SteamInvitation] Lobby join timed out: 1A2B3C4D", "1A2B3C4D")]
    [InlineData("Error restoring preserved exp (guid=3f2a9c): boom", "3f2a9c")]
    [InlineData("TryRejoinLastSession: 기존 로비 정리 (id=76561198012345678)", "76561198012345678")]
    [InlineData(@"FileNotFound C:\Users\Someone\AppData\x.json", "Someone")]
    public void GameLogHidesIdentities(string message, string secret)
    {
        var log = new DiagnosticText();
        log.AppendGame(GameLogKind.Warning, message, "", DateTime.UtcNow);
        Assert.DoesNotContain(secret, log.Snapshot());
    }

    [Fact]
    public void LobbyCodeRuleKeepsTheRestOfTheLine()
    {
        var log = new DiagnosticText();
        log.AppendGame(GameLogKind.Warning, "1A2B3C4D : DIFF VERSION LOBBY 1.1.0 != 1.1.1", "", DateTime.UtcNow);
        Assert.Contains("[Warning] <가림> : DIFF VERSION LOBBY 1.1.0 != 1.1.1", log.Snapshot());
    }

    [Fact]
    public void LobbyCodeRuleHidesOnlyTheTokenAfterAColon()
    {
        var log = new DiagnosticText();
        log.AppendGame(GameLogKind.Warning, "lobby:1A2B3C4D : DIFF VERSION LOBBY 1.1.0 != 1.1.1", "", DateTime.UtcNow);
        Assert.Contains("[Warning] lobby:<가림> : DIFF VERSION LOBBY", log.Snapshot());
    }

    /// <summary>로그는 줄을 이어 붙여 가린다. 줄 끝의 열쇠말이 다음 줄의 첫 낱말까지 지우면 진단이 다른 로그나 스택 한 줄을 잃는다.</summary>
    [Theory]
    [InlineData("api_key=\nGameManager started")]
    [InlineData("member \nPlayer joined")]
    [InlineData("guid =\nabc123 next")]
    [InlineData("joining lobby \nNextLine")]
    [InlineData("[SteamInvitation] Join\nNextLine")]
    [InlineData("abc\n: DIFF VERSION LOBBY")]
    public void RulesDoNotReachIntoTheNextLine(string text)
    {
        var next = text.Split('\n')[1];
        Assert.EndsWith(next, new DiagnosticText().Redact(text));
        Assert.EndsWith(next, new DiagnosticText().RedactGame(text));
        Assert.StartsWith(text.Split('\n')[0].Split(' ')[0], new DiagnosticText().RedactGame(text));
    }

    [Fact]
    public void LongTokenDoesNotTimeOutTheGameRules()
    {
        // 게임 문장 상한(8192자)으로는 빠른 기계에서 1초 제한에 안 닿아, 제곱 시간이 확실히 드러나는 길이를 쓴다.
        var token = new string('a', 32768);
        Assert.Equal(token, new DiagnosticText().RedactGame(token));
    }

    [Fact]
    public void OwnLogIsNotRewrittenByGameRules()
    {
        var log = new DiagnosticText();
        log.Append("석판 1234567890123456 의 guid=abc");
        Assert.Equal("석판 1234567890123456 의 guid=abc", log.Snapshot());
    }

    [Fact]
    public void ConsentGivenBeforeTheGameLogDoesNotAuthorizeUploads()
    {
        var endpoint = new Uri(DiagnosticUploadClient.DefaultEndpoint);
        Assert.NotEqual(DiagnosticArchive.SchemaVersion + "|" + endpoint.AbsoluteUri, DiagnosticUploadClient.ConsentKey(endpoint));
    }

    [Fact]
    public void ManualConsentCannotAuthorizeAutomaticReports()
    {
        var endpoint = new Uri(DiagnosticUploadClient.DefaultEndpoint);
        Assert.NotEqual(DiagnosticUploadClient.ConsentKey(endpoint), AutomaticDiagnosticPolicy.ConsentKey(endpoint));
        Assert.NotEqual(AutomaticDiagnosticPolicy.ConsentKey(endpoint),
            AutomaticDiagnosticPolicy.ConsentKey(new Uri("https://example.test/api/v1/reports")));
    }

    [Fact]
    public void UploadThrottleRejectsBurstsWithoutExtendingTheWait()
    {
        var now = TimeSpan.Zero;
        var throttle = new DiagnosticUploadThrottle(TimeSpan.FromMinutes(1), () => now);
        Assert.True(throttle.TryStart(out var firstWait));
        Assert.Equal(TimeSpan.Zero, firstWait);
        for (var second = 1; second < 60; second++)
        {
            now = TimeSpan.FromSeconds(second);
            Assert.False(throttle.TryStart(out var remaining));
            Assert.Equal(TimeSpan.FromSeconds(60 - second), remaining);
        }
        now = TimeSpan.FromMinutes(1);
        Assert.True(throttle.TryStart(out _));
        Assert.False(throttle.TryStart(out var nextWait));
        Assert.Equal(TimeSpan.FromMinutes(1), nextWait);
    }

    [Fact]
    public void UploadThrottleAllowsOnlyOneConcurrentAttempt()
    {
        var throttle = new DiagnosticUploadThrottle(TimeSpan.FromMinutes(1), () => TimeSpan.Zero);
        var accepted = 0;
        Parallel.For(0, 32, _ =>
        {
            if (throttle.TryStart(out var remaining)) Interlocked.Increment(ref accepted);
            else Assert.Equal(TimeSpan.FromMinutes(1), remaining);
        });
        Assert.Equal(1, accepted);
    }

    [Fact]
    public void ArchiveKeepsReplayBytesAndRejectsUnapprovedFiles()
    {
        var files = new Dictionary<string, string> { ["report.json"] = "{}", ["plan.replay"] = "재현 자료\n그대로" };
        using var content = new MemoryStream(DiagnosticArchive.Create(files));
        Assert.Equal(files, DiagnosticArchive.Read(content));
        files["game.dll"] = "제외 대상";
        Assert.Throws<InvalidDataException>(() => DiagnosticArchive.Create(files));
    }

    [Theory]
    [InlineData("../report.json")]
    [InlineData("/report.json")]
    [InlineData("folder/report.json")]
    [InlineData("report.json")]
    public void ArchiveRejectsTraversalAndDuplicateEntries(string secondName)
    {
        using var content = new MemoryStream();
        using (var zip = new ZipArchive(content, ZipArchiveMode.Create, true))
        {
            using (var writer = new StreamWriter(zip.CreateEntry("report.json").Open())) writer.Write("{}");
            using (var writer = new StreamWriter(zip.CreateEntry(secondName).Open())) writer.Write("{}");
        }
        content.Position = 0;
        Assert.Throws<InvalidDataException>(() => DiagnosticArchive.Read(content));
    }

    [Fact]
    public void ArchiveRejectsExpandedSizeEvenWhenCompressedFileIsSmall()
    {
        using var content = new MemoryStream();
        using (var zip = new ZipArchive(content, ZipArchiveMode.Create, true))
        {
            using var writer = new StreamWriter(zip.CreateEntry("report.json").Open());
            writer.Write(new string('x', DiagnosticArchive.MaximumExpandedBytes + 1));
        }
        Assert.True(content.Length < DiagnosticArchive.MaximumArchiveBytes);
        content.Position = 0;
        Assert.Throws<InvalidDataException>(() => DiagnosticArchive.Read(content));
    }

    [Fact]
    public void ArchiveRejectsANegativeLengthInTheZip64Header()
    {
        var report = Encoding.UTF8.GetBytes("{}");
        var extra = new MemoryStream();
        using (var writer = new BinaryWriter(extra))
        {
            writer.Write((ushort)1);
            writer.Write((ushort)16);
            writer.Write(-5L);
            writer.Write((long)report.Length);
        }
        var zip = HandMadeZip(new HandMadeEntry("report.json", report, report, Zip64Extra: extra.ToArray()));
        Assert.Throws<InvalidDataException>(() => DiagnosticArchive.ReadEntries(new MemoryStream(zip)));
    }

    /// <summary>머리글이 큰 길이를 적어도 그만큼 미리 잡지 않는다. 믿으면 작은 업로드 하나가 항목마다 16MB 를 잡는다.</summary>
    [Fact]
    public void ArchiveDoesNotReserveTheLengthTheHeaderClaims()
    {
        var report = Encoding.UTF8.GetBytes("{}");
        var zip = HandMadeZip(new HandMadeEntry("report.json", Deflate(report), report, Method: 8,
            CentralUncompressed: DiagnosticArchive.MaximumExpandedBytes - 1));
        var before = GC.GetAllocatedBytesForCurrentThread();
        try { DiagnosticArchive.ReadEntries(new MemoryStream(zip)); }
        catch (InvalidDataException) { }
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 1024 * 1024);
    }

    /// <summary>
    /// 머리글이 줄여 적은 폭탄. 지금 .NET 은 머리글 길이에서 풀기를 끊지만, 그것에 기대지 않고 센 바이트로도 한도를 지킨다.
    /// 어느 쪽이든 한도보다 많이 풀어 들고 오면 안 된다.
    /// </summary>
    [Fact]
    public void ArchiveNeverExpandsPastTheLimitWhenTheHeaderUnderstatesTheSize()
    {
        var report = Encoding.UTF8.GetBytes("{}");
        var bomb = new byte[DiagnosticArchive.MaximumExpandedBytes + 1024 * 1024];
        var zip = HandMadeZip(
            new HandMadeEntry("report.json", report, report),
            new HandMadeEntry("sephplanner.log", Deflate(bomb), bomb, Method: 8, CentralUncompressed: 10, LocalUncompressed: 10));
        Dictionary<string, byte[]> files;
        try { files = DiagnosticArchive.ReadEntries(new MemoryStream(zip)); }
        catch (InvalidDataException) { return; }
        Assert.True(files.Values.Sum(content => (long)content.Length) <= DiagnosticArchive.MaximumExpandedBytes);
    }

    private sealed record HandMadeEntry(string Name, byte[] Stored, byte[] Plain, ushort Method = 0,
        uint? CentralUncompressed = null, uint? LocalUncompressed = null, byte[]? Zip64Extra = null);

    private static byte[] Deflate(byte[] plain)
    {
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, true)) deflate.Write(plain);
        return output.ToArray();
    }

    /// <summary><see cref="ZipArchive"/> 는 머리글과 내용이 어긋난 파일을 만들지 못해 바이트를 손으로 쓴다.</summary>
    private static byte[] HandMadeZip(params HandMadeEntry[] entries)
    {
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        var offsets = new List<uint>();
        foreach (var entry in entries)
        {
            offsets.Add((uint)output.Position);
            var name = Encoding.UTF8.GetBytes(entry.Name);
            writer.Write(0x04034b50u);
            writer.Write((ushort)20);
            writer.Write((ushort)0);
            writer.Write(entry.Method);
            writer.Write(0u);
            writer.Write(Crc32(entry.Plain));
            writer.Write((uint)entry.Stored.Length);
            writer.Write(entry.LocalUncompressed ?? (uint)entry.Plain.Length);
            writer.Write((ushort)name.Length);
            writer.Write((ushort)0);
            writer.Write(name);
            writer.Write(entry.Stored);
        }
        var directoryStart = (uint)output.Position;
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            var name = Encoding.UTF8.GetBytes(entry.Name);
            var extra = entry.Zip64Extra ?? [];
            writer.Write(0x02014b50u);
            writer.Write((ushort)20);
            writer.Write((ushort)20);
            writer.Write((ushort)0);
            writer.Write(entry.Method);
            writer.Write(0u);
            writer.Write(Crc32(entry.Plain));
            writer.Write(entry.Zip64Extra is null ? (uint)entry.Stored.Length : uint.MaxValue);
            writer.Write(entry.Zip64Extra is null ? entry.CentralUncompressed ?? (uint)entry.Plain.Length : uint.MaxValue);
            writer.Write((ushort)name.Length);
            writer.Write((ushort)extra.Length);
            writer.Write((ushort)0);
            writer.Write((ushort)0);
            writer.Write((ushort)0);
            writer.Write(0u);
            writer.Write(offsets[i]);
            writer.Write(name);
            writer.Write(extra);
        }
        var directorySize = (uint)output.Position - directoryStart;
        writer.Write(0x06054b50u);
        writer.Write(0u);
        writer.Write((ushort)entries.Length);
        writer.Write((ushort)entries.Length);
        writer.Write(directorySize);
        writer.Write(directoryStart);
        writer.Write((ushort)0);
        writer.Flush();
        return output.ToArray();
    }

    private static uint Crc32(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }

    [Fact]
    public void TextRedactionRemovesPrivateRootsAndCredentialsWithoutEditingSource()
    {
        const string original = "C:\\Users\\Someone\\게임\\file.cs\n/home/someone/log\nAuthorization: Bearer private-token\napi_key=private-key\n보석 갑옷 level=-1";
        var log = new DiagnosticText();
        log.Append(original);
        var scrubbed = log.Snapshot();
        Assert.DoesNotContain("Someone", scrubbed, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("someone", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("private-token", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("private-key", scrubbed, StringComparison.Ordinal);
        Assert.Contains("보석 갑옷 level=-1", scrubbed, StringComparison.Ordinal);
        Assert.Contains("private-token", original, StringComparison.Ordinal);
        for (var i = 0; i < 100; i++) log.Append(new string('가', 5000));
        Assert.True(Encoding.UTF8.GetByteCount(log.Snapshot()) <= DiagnosticArchive.MaximumLogBytes);
    }

    [Fact]
    public void FailedCaptureNeverUsesAnOlderSnapshotAndKeepsSuccessfulParts()
    {
        using var directory = new DiagnosticTestDirectory();
        File.WriteAllText(Path.Combine(directory.Path, "inventory-snapshot.json"), "old snapshot");
        var errors = new List<object>();
        var capture = new DiagnosticCapture(new DiagnosticText(), errors.Add, directory.Path);
        capture.Collect("inventory-snapshot.json", () => throw new IOException("이번 저장 실패"), legacy: true);
        capture.Collect("plan.replay", () => null!);
        capture.Collect("inventory-dump.txt", () =>
        {
            var path = Path.Combine(capture.DirectoryPath, "inventory-dump.txt");
            File.WriteAllText(path, "새 진단");
            return path;
        }, legacy: true);
        capture.Finish("검증용", ReplayPreferences.From(new PlanPreferences()));
        Assert.DoesNotContain("inventory-snapshot.json", capture.Files.Keys);
        Assert.DoesNotContain("plan.replay", capture.Files.Keys);
        Assert.Equal("새 진단", capture.Files["inventory-dump.txt"]);
        Assert.Single(errors);
        Assert.True(capture.HasFailures);
        using var metadata = JsonDocument.Parse(capture.Files["report.json"]);
        Assert.Contains("저장 실패", metadata.RootElement.GetProperty("Collection").GetProperty("inventory-snapshot.json").GetString(), StringComparison.Ordinal);
        Assert.Equal("old snapshot", File.ReadAllText(Path.Combine(directory.Path, "inventory-snapshot.json")));
        var next = new DiagnosticCapture(new DiagnosticText(), errors.Add, directory.Path);
        Assert.NotEqual(capture.DirectoryPath, next.DirectoryPath);
        Assert.Empty(next.Files);
    }

    [Fact]
    public void UserNoteIsWrittenIntoTheReportAndOmittedWhenEmpty()
    {
        using var directory = new DiagnosticTestDirectory();
        var preferences = ReplayPreferences.From(new PlanPreferences());

        var withNote = new DiagnosticCapture(new DiagnosticText(), _ => { }, directory.Path);
        withNote.Finish("검증용", preferences, DiagnosticNote.Create("score", "점수가 0으로 나옵니다"));
        using (var metadata = JsonDocument.Parse(withNote.Files["report.json"]))
        {
            var note = metadata.RootElement.GetProperty("Note");
            Assert.Equal("score", note.GetProperty("Category").GetString());
            Assert.Equal("점수·추천이 이상함", note.GetProperty("CategoryLabel").GetString());
            Assert.Equal("점수가 0으로 나옵니다", note.GetProperty("Text").GetString());
        }

        // 메모를 적지 않았는데 빈 메모가 실리면, 읽는 쪽이 사용자가 무언가 말했다고 읽는다.
        var without = new DiagnosticCapture(new DiagnosticText(), _ => { }, directory.Path);
        without.Finish("검증용", preferences);
        using (var metadata = JsonDocument.Parse(without.Files["report.json"]))
            Assert.Equal(JsonValueKind.Null, metadata.RootElement.GetProperty("Note").ValueKind);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0|https://sephplanner.nyabi.me/api/v1/reports")]
    [InlineData("1|https://another.example/api/v1/reports")]
    public async Task MissingOrDifferentConsentMakesNoRequest(string consent)
    {
        var handler = new DiagnosticHandler((_, _) => throw new InvalidOperationException("요청이 발생하면 안 됩니다."));
        using var client = new DiagnosticUploadClient(handler);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SendAsync(new Uri(DiagnosticUploadClient.DefaultEndpoint), consent,
            Guid.NewGuid(), [1], CancellationToken.None));
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData("http://sephplanner.nyabi.me/api/v1/reports")]
    [InlineData("https://user:secret@sephplanner.nyabi.me/api/v1/reports")]
    [InlineData("https://sephplanner.nyabi.me/api/v1/reports?token=value")]
    public async Task UploadRejectsUnprotectedOrCredentialBearingDestinations(string address)
    {
        var handler = new DiagnosticHandler((_, _) => throw new InvalidOperationException("요청이 발생하면 안 됩니다."));
        using var client = new DiagnosticUploadClient(handler);
        var endpoint = new Uri(address);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SendAsync(endpoint, DiagnosticUploadClient.ConsentKey(endpoint),
            Guid.NewGuid(), [1], CancellationToken.None));
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.Created, true)]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.Created, false)]
    [InlineData(HttpStatusCode.Redirect, true)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    public async Task UploadRequiresAnAcceptedStatusAndMatchingReceipt(HttpStatusCode status, bool correctId)
    {
        var id = Guid.NewGuid();
        var archive = DiagnosticArchive.Create(new Dictionary<string, string> { ["report.json"] = "{}" });
        var handler = new DiagnosticHandler(async (request, token) =>
        {
            Assert.Equal(id.ToString("N"), Assert.Single(request.Headers.GetValues("X-SephPlanner-Report-Id")));
            Assert.Equal(DiagnosticArchive.Hash(archive), Assert.Single(request.Headers.GetValues("X-SephPlanner-SHA256")));
            Assert.Equal(archive, await request.Content!.ReadAsByteArrayAsync(token));
            return new HttpResponseMessage(status) { Content = new StringContent((correctId ? id : Guid.NewGuid()).ToString("N")) };
        });
        using var client = new DiagnosticUploadClient(handler);
        var endpoint = new Uri(DiagnosticUploadClient.DefaultEndpoint);
        var send = client.SendAsync(endpoint, DiagnosticUploadClient.ConsentKey(endpoint), id, archive, CancellationToken.None);
        if (status is not (HttpStatusCode.Created or HttpStatusCode.OK)) await Assert.ThrowsAsync<HttpRequestException>(() => send);
        else if (!correctId) await Assert.ThrowsAsync<InvalidDataException>(() => send);
        else Assert.Equal(id.ToString("N"), await send);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task CancellationStopsAnUploadWaitingForTheServer()
    {
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DiagnosticHandler(async (_, token) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("취소를 지나면 안 됩니다.");
        });
        using var client = new DiagnosticUploadClient(handler);
        var endpoint = new Uri(DiagnosticUploadClient.DefaultEndpoint);
        var send = client.SendAsync(endpoint, DiagnosticUploadClient.ConsentKey(endpoint), Guid.NewGuid(), [1], cancellation.Token);
        await entered.Task;
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);
    }

    // 게임 1.1.4 의 실제 카탈로그 세대(카탈로그 29, 2026-11-20 macOS)의 charms·tablets·combos.json 크기 합. 정의 수는 314·70·20 이다.
    private const int RealCatalogBytes = 548_438 + 18_332 + 12_277;

    [Fact]
    public async Task AutomaticDiagnosticWithARealSizedCatalogReachesTheServer()
    {
        var catalog = new Catalog(
            Enumerable.Range(0, 70).Select(i => new TabletDefinition { Id = "Tablet" + i, EntityId = 5000 + i }),
            Enumerable.Range(0, 314).Select(i => new CharmDefinition
            {
                Id = "Charm" + i,
                EntityId = 1000 + i,
                EffectLines = Enumerable.Range(0, 3).Select(line => $"효과 {line}: " + new string('가', 300)).ToList(),
            }),
            Enumerable.Range(0, 20).Select(i => new ComboDefinition { Id = "Combo" + i }));
        var failure = new PlanFailure
        {
            Stage = "placement",
            Snapshot = new GameSnapshot(),
            Preferences = ReplayPreferences.From(PlanPreferences.None),
            CatalogGeneration = "test",
            Catalog = catalog,
        };
        // Plugin.Diagnostics 의 TryQueueAutomaticDiagnostic 이 짓는 것과 같은 모양이다. 0.6.7 도 같은 모양을 보낸다.
        var incident = new
        {
            Trigger = "automatic",
            failure.Stage,
            failure.OccurredUtc,
            Detail = "계산 실패",
            FailedInput = new
            {
                failure.Snapshot,
                failure.Preferences,
                failure.CatalogGeneration,
                Catalog = catalog.Export(),
                failure.PreviousTargets,
            },
        };

        using var directory = new DiagnosticTestDirectory();
        var capture = new DiagnosticCapture(new DiagnosticText(), _ => { }, directory.Path);
        capture.Finish("test", failure.Preferences, incident: incident);
        Assert.True(Encoding.UTF8.GetByteCount(capture.Files["report.json"]) >= RealCatalogBytes);

        var archive = DiagnosticArchive.Create(capture.Files);
        using var storage = new DiagnosticTestDirectory();
        using var store = new DiagnosticStore(new DiagnosticServerOptions { StorageDirectory = storage.Path });
        using (var input = new MemoryStream(archive))
            Assert.Equal(DiagnosticSaveResult.Created,
                await store.SaveAsync(capture.Id, DiagnosticArchive.Hash(archive), input, "127.0.0.1", CancellationToken.None));
        Assert.Equal(capture.Id.ToString("N"), Assert.Single(await store.ListAsync(0, CancellationToken.None)).ReportId);
    }

    [Fact]
    public void DiagnosticTextRedactsQueryTokensAndMacUsersWithSpaces()
    {
        var text = new DiagnosticText();
        var redacted = text.Redact("GET https://example.test/api?token=secret123&x=1 /Users/Jane Doe/Library/Logs/Player.log");
        Assert.DoesNotContain("secret123", redacted);
        Assert.DoesNotContain("Doe", redacted);
        Assert.Contains("?token=<가림>", redacted);
        Assert.Contains("<사용자 폴더>", redacted);
    }

    /// <summary>정규식이 알아보지 못하는 게임·홈 폴더도 넘겨받은 뿌리로 가린다. 역슬래시, 슬래시, JSON 이스케이프 셋 다.</summary>
    [Fact]
    public void DiagnosticTextReplacesPrivateRootsThatNoPatternRecognizes()
    {
        const string root = @"D:\SteamLibrary\steamapps\common\Sephiria";
        var redacted = new DiagnosticText(root).Redact(
            root + @"\Sephiria_Data\a.dll | D:/SteamLibrary/steamapps/common/Sephiria/b | D:\\SteamLibrary\\steamapps\\common\\Sephiria\\c");
        Assert.DoesNotContain("SteamLibrary", redacted);
        Assert.Equal(@"<로컬 경로>\Sephiria_Data\a.dll | <로컬 경로>/b | <로컬 경로>\\c", redacted);
    }

    /// <summary>가림이 시간을 넘기면 원문이 아니라 가린 표시를 보낸다. 여러 줄이면 넘긴 줄만 가린다.</summary>
    [Fact]
    public void RedactionThatTimesOutSendsAPlaceholderInsteadOfTheText()
    {
        var slow = new System.Text.RegularExpressions.Regex(@"(a+)+$|c", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromMilliseconds(1));
        var stuck = new string('a', 40) + "!";
        Assert.Equal("<시간 초과로 가림>", DiagnosticText.SafeReplace(slow, stuck, "x"));
        Assert.Equal("x\n<시간 초과로 가림>", DiagnosticText.SafeReplace(slow, "c\n" + stuck, "x"));
    }

    /// <summary>줄마다 시간을 넘기는 글은 줄 수만큼 기다리지 않는다. 넘긴 뒤의 줄은 원문 없이 가린 표시만 간다.</summary>
    [Fact]
    public void LineByLineRedactionStopsWaitingAfterOneTimeoutsWorth()
    {
        var slow = new System.Text.RegularExpressions.Regex(@"(a+)+$|c", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromMilliseconds(50));
        var stuck = new string('a', 40) + "!";
        var text = string.Join("\n", Enumerable.Repeat(stuck, 200)) + "\nc";

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var redacted = DiagnosticText.SafeReplace(slow, text, "x");

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), watch.Elapsed.ToString());
        Assert.All(redacted.Split('\n'), line => Assert.Equal("<시간 초과로 가림>", line));
    }

    [Fact]
    public void DiagnosticTextDoesNotOverRedactPlainProseOrLowercaseRoutes()
    {
        var text = new DiagnosticText();
        Assert.Equal("<사용자 폴더> failed to load", text.Redact("/Users/alice failed to load"));
        Assert.Equal("GET /users/profile failed", text.Redact("GET /users/profile failed"));
    }

    [Fact]
    public void DiagnosticCaptureRedactsReplayFreeTextBeforeHashingAndExtensions()
    {
        using var directory = new DiagnosticTestDirectory();
        var log = new DiagnosticText();
        var capture = new DiagnosticCapture(log, _ => { }, directory.Path);
        List<ExtensionStamp> Stamps() => new()
        {
            new()
            {
                Id = "ext",
                Version = "1.0",
                Notes = new ExtensionNotes
                {
                    Lines = { @"C:\Users\SecretUser\note", "api_key=abc123" },
                    Candidates = { [1] = new CandidateNote { Tag = "tag", Description = "https://x.test?token=tok888" } },
                },
            },
        };
        // 게임 자료의 글은 가림 규칙에 걸리더라도 그대로 가야 한다 - 재현 입력이 바뀌면 지문 검증이 깨진다.
        var replay = new PlanReplay
        {
            LatestError = "failed at /home/hong/x",
            Extensions = Stamps(),
            Catalog = new ReplayCatalog { Charms = new List<CharmDefinition> { new() { EffectLines = { "see /home/user" } } } },
            Preferences = new ReplayPreferences
            {
                CharmValues = new CharmValueFile
                {
                    Charms =
                    {
                        new() { Id = "Charm", Tier = 3, Note = "password: hunter2", Sources = { "https://x.test?token=tok777" }, Tags = { "/Users/SecretUser/t" } },
                    },
                },
            },
        };
        var original = Path.Combine(directory.Path, "original.replay");
        PlanReplayFile.Write(original, Newtonsoft.Json.JsonConvert.SerializeObject(replay, Newtonsoft.Json.Formatting.Indented));
        capture.Collect("plan.replay", () => capture.WriteReplayCopy(replay, original));
        capture.Finish("test", ReplayPreferences.From(PlanPreferences.None), extensions: Stamps());

        var sent = Path.Combine(directory.Path, "sent.replay");
        File.WriteAllText(sent, capture.Files["plan.replay"]);
        var body = PlanReplayFile.Read(sent);
        Assert.DoesNotContain("hong", body);
        Assert.DoesNotContain("SecretUser", body);
        Assert.DoesNotContain("abc123", body);
        Assert.DoesNotContain("tok888", body);
        Assert.DoesNotContain("hunter2", body);
        Assert.DoesNotContain("tok777", body);
        Assert.Contains("see /home/user", body);
        Assert.DoesNotContain("SecretUser", capture.Files["report.json"]);
        Assert.DoesNotContain("tok888", capture.Files["report.json"]);
    }

    [Fact]
    public void DiagnosticCaptureRedactsValueTextWithoutTouchingTheLiveBook()
    {
        using var directory = new DiagnosticTestDirectory();
        var capture = new DiagnosticCapture(new DiagnosticText(), _ => { }, directory.Path);
        var entry = new CharmValueEntry
        {
            Id = "Charm",
            Tier = 3,
            Note = @"C:\Users\SecretUser\notes",
            Tags = { "/Users/SecretUser/t" },
            Sources = { "https://x.test?token=tok777" },
        };
        var preferences = new PlanPreferences { CharmValues = new CharmValueBook(new CharmValueFile { Charms = { entry } }) };
        var replay = new PlanReplay { Preferences = ReplayPreferences.From(preferences) };
        var original = Path.Combine(directory.Path, "original.replay");
        PlanReplayFile.Write(original, Newtonsoft.Json.JsonConvert.SerializeObject(replay, Newtonsoft.Json.Formatting.Indented));

        capture.Collect("plan.replay", () => capture.WriteReplayCopy(replay, original));
        capture.Finish("test", ReplayPreferences.From(preferences));

        Assert.DoesNotContain("SecretUser", capture.Files["plan.replay"]);
        Assert.DoesNotContain("SecretUser", capture.Files["report.json"]);
        Assert.DoesNotContain("tok777", capture.Files["report.json"]);
        Assert.Equal(@"C:\Users\SecretUser\notes", entry.Note);
        Assert.Equal("/Users/SecretUser/t", Assert.Single(entry.Tags));
        Assert.Equal("https://x.test?token=tok777", Assert.Single(entry.Sources));
    }

    [Fact]
    public void DiagnosticCaptureCopiesAReplayWithNothingToRedact()
    {
        using var directory = new DiagnosticTestDirectory();
        var capture = new DiagnosticCapture(new DiagnosticText(), _ => { }, directory.Path);
        var original = Path.Combine(directory.Path, "original.replay");
        var replay = new PlanReplay { LatestError = "계산 실패" };
        PlanReplayFile.Write(original, Newtonsoft.Json.JsonConvert.SerializeObject(replay, Newtonsoft.Json.Formatting.Indented));
        capture.Collect("plan.replay", () => capture.WriteReplayCopy(replay, original));
        Assert.Equal(File.ReadAllText(original), capture.Files["plan.replay"]);
    }

    [Fact]
    public async Task AutomaticUploadClientValidatesAutomaticConsentKeyDirectly()
    {
        using var client = new DiagnosticUploadClient(new StubHandler());
        var id = Guid.NewGuid();
        var archive = DiagnosticArchive.Create(new Dictionary<string, string> { ["report.json"] = "{}" });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.SendAutomaticAsync(DiagnosticUploadClient.DefaultEndpointUri, DiagnosticUploadClient.DefaultConsentKey, id, archive, CancellationToken.None));

        var receipt = await client.SendAutomaticAsync(
            DiagnosticUploadClient.DefaultEndpointUri, AutomaticDiagnosticPolicy.DefaultConsentKey, id, archive, CancellationToken.None);
        Assert.Equal(id.ToString("N"), receipt);
    }

    [Fact]
    public void AutomaticPolicyCanAcceptDoesNotConsumeThrottleOrSessionBudget()
    {
        var now = TimeSpan.Zero;
        var throttle = new DiagnosticUploadThrottle(TimeSpan.FromMinutes(1), () => now);
        var policy = new AutomaticDiagnosticPolicy();

        Assert.True(policy.CanAccept("stage|error", throttle, out var later));
        Assert.False(later);
        Assert.True(throttle.Ready);
        Assert.True(policy.TryAccept("stage|error", throttle, out _));
        Assert.False(throttle.Ready);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var id = request.Headers.GetValues("X-SephPlanner-Report-Id").Single();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent(id, Encoding.ASCII, "text/plain"),
            });
        }
    }
}

internal sealed class DiagnosticHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response) : HttpMessageHandler
{
    internal int Calls { get; private set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        return response(request, cancellationToken);
    }
}

internal sealed class DiagnosticTestDirectory : IDisposable
{
    private static readonly string Parent = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "SephPlannerDiagnosticTests");
    internal string Path { get; } = System.IO.Path.Combine(Parent, Guid.NewGuid().ToString("N"));
    internal DiagnosticTestDirectory() { Directory.CreateDirectory(Path); }
    public void Dispose()
    {
        if (!System.IO.Path.GetFullPath(Path).StartsWith(Parent + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            Directory.EnumerateFileSystemEntries(Path, "*", SearchOption.AllDirectories).Any(entry => (File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0))
            throw new InvalidOperationException("검증한 테스트 폴더만 정리할 수 있습니다.");
        Directory.Delete(Path, true);
    }
}
