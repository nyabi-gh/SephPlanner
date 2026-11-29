using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using SephPlanner.Core.Extensions;
using SephPlanner.Core.Model;
using SephPlanner.Core.Planning;
using SephPlanner.Core.Runtime;
using SephPlanner.Core.Solver;
using SephPlanner.Core.Text;
using SephPlanner.Plugin;
using SephPlanner.Plugin.Net;

namespace SephPlanner.Tests;

public sealed class SecurityAndQualityRegressionTests
{
    [Fact]
    public void DiagnosticArchiveRejectsOversizedReportJson()
    {
        var oversized = new string('x', DiagnosticArchive.MaximumReportBytes + 1);
        Assert.Throws<InvalidDataException>(() =>
            DiagnosticArchive.Create(new Dictionary<string, string> { ["report.json"] = oversized }));

        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
        using (var entry = zip.CreateEntry("report.json", CompressionLevel.Optimal).Open())
        {
            var bytes = Encoding.UTF8.GetBytes(oversized);
            entry.Write(bytes, 0, bytes.Length);
        }
        stream.Position = 0;
        Assert.Throws<InvalidDataException>(() => DiagnosticArchive.ReadEntries(stream));
        stream.Position = 0;
        Assert.Throws<InvalidDataException>(() => DiagnosticArchive.ReadReport(stream));
    }

    [Fact]
    public void DiagnosticTextRedactsQueryTokensAndMacUsersWithSpaces()
    {
        var text = new DiagnosticText();
        var redacted = text.Redact("GET https://example.test/api?token=secret123&x=1 /Users/Jane Doe/Library/Logs/Player.log");
        Assert.DoesNotContain("secret123", redacted);
        Assert.DoesNotContain("Jane Doe", redacted);
        Assert.Contains("?token=<가림>", redacted);
        Assert.Contains("<사용자 폴더>", redacted);
    }

    [Fact]
    public void DiagnosticTextDoesNotOverRedactPlainProseOrLowercaseRoutes()
    {
        var text = new DiagnosticText();
        Assert.Equal("<사용자 폴더> failed to load", text.Redact("/Users/alice failed to load"));
        Assert.Equal("GET /users/profile failed", text.Redact("GET /users/profile failed"));
    }

    [Fact]
    public void DiagnosticTextRedactJsonPreservesJsonSyntax()
    {
        var text = new DiagnosticText(@"C:\Users\SecretUser");
        var raw = "{\"note\":\"password: secret123\",\"path\":\"C:\\\\Users\\\\SecretUser\\\\file\",\"next\":1}";
        var redacted = text.RedactJson(raw);

        Assert.DoesNotContain("secret123", redacted);
        Assert.DoesNotContain("SecretUser", redacted);
        using var doc = JsonDocument.Parse(redacted);
        Assert.Equal(1, doc.RootElement.GetProperty("next").GetInt32());
    }

    [Theory]
    [InlineData("secret=abc\"def")]
    [InlineData("password: abc\\\"x\\")]
    [InlineData("GET /x?token=abc\"def")]
    public void DiagnosticTextRedactJsonKeepsEscapedQuotesInsideTheString(string note)
    {
        var raw = Newtonsoft.Json.JsonConvert.SerializeObject(new { note, next = 1 });
        var redacted = new DiagnosticText().RedactJson(raw);

        using var doc = JsonDocument.Parse(redacted);
        Assert.Contains("<가림>", doc.RootElement.GetProperty("note").GetString());
        Assert.DoesNotContain("abc", doc.RootElement.GetProperty("note").GetString());
        Assert.Equal(1, doc.RootElement.GetProperty("next").GetInt32());
    }

    [Fact]
    public void DiagnosticCaptureRedactsSnapshotReplayAndExtensions()
    {
        using var directory = new DiagnosticTestDirectory();
        var log = new DiagnosticText();
        var capture = new DiagnosticCapture(log, _ => { }, directory.Path);
        capture.Collect("inventory-snapshot.json", () =>
        {
            var path = Path.Combine(capture.DirectoryPath, "inventory-snapshot.json");
            File.WriteAllText(path, "{\"path\":\"C:\\\\Users\\\\SecretUser\\\\file\"}");
            return path;
        });
        capture.Collect("plan.replay", () =>
        {
            var path = Path.Combine(capture.DirectoryPath, "plan.replay");
            File.WriteAllText(path, "{\"url\":\"https://x.test?token=tok999\"}");
            return path;
        });
        var stamps = new List<ExtensionStamp>
        {
            new()
            {
                Id = "ext",
                Version = "1.0",
                Notes = new ExtensionNotes
                {
                    Lines = { @"C:\Users\SecretUser\note" },
                    Candidates = { [1] = new CandidateNote { Tag = "tag", Description = "https://x.test?token=tok888" } },
                },
            },
        };
        capture.Finish("test", ReplayPreferences.From(PlanPreferences.None), extensions: stamps);

        Assert.DoesNotContain("SecretUser", capture.Files["inventory-snapshot.json"]);
        Assert.DoesNotContain("tok999", capture.Files["plan.replay"]);
        Assert.DoesNotContain("SecretUser", capture.Files["report.json"]);
        Assert.DoesNotContain("tok888", capture.Files["report.json"]);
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

    [Fact]
    public void HungarianAssignmentRejectsNaNAndInfinityInsteadOfLoopingForever()
    {
        var nan = new double[,] { { double.NaN, 1.0 }, { 2.0, 3.0 } };
        Assert.Throws<InvalidOperationException>(() => HungarianAssignment.Solve(nan, out _));

        var posInf = new double[,] { { double.PositiveInfinity, 1.0 }, { 2.0, 3.0 } };
        Assert.Throws<InvalidOperationException>(() => HungarianAssignment.Solve(posInf, out _));

        var negInf = new double[,] { { double.NegativeInfinity, 1.0 }, { 2.0, 3.0 } };
        Assert.Throws<InvalidOperationException>(() => HungarianAssignment.Solve(negInf, out _));
    }

    [Fact]
    public void PlacementQualityHandlesExtremeDoublesWithoutOverflow()
    {
        var low = new PlacementQuality(0, 0, 0, 0, double.MinValue, 0, 0, 0, 0, 0, 0);
        var mid = new PlacementQuality(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        var high = new PlacementQuality(0, 0, 0, 0, double.MaxValue, 0, 0, 0, 0, 0, 0);

        Assert.True(low.CompareTo(mid) < 0);
        Assert.True(mid.CompareTo(high) < 0);
        Assert.True(low.CompareTo(high) < 0);
        Assert.True(high.CompareTo(low) > 0);
        Assert.Equal(0, high.CompareTo(high));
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

    [Fact]
    public async Task LocalizationScopeIsolatesConcurrentTasks()
    {
        using var outer = Localization.Scope(Language.Korean);
        var tasks = new[]
        {
            Task.Run(async () =>
            {
                using var _ = Localization.Scope(Language.English);
                await Task.Delay(10);
                Assert.Equal(Language.English, Localization.Current);
                Assert.Equal("Auto-place", Localization.Tr("자동 배치"));
            }),
            Task.Run(async () =>
            {
                using var _ = Localization.Scope(Language.Japanese);
                await Task.Delay(10);
                Assert.Equal(Language.Japanese, Localization.Current);
                Assert.Equal("自動配置", Localization.Tr("자동 배치"));
            }),
        };
        await Task.WhenAll(tasks);
        Assert.Equal(Language.Korean, Localization.Current);
    }

    [Fact]
    public void LocalizationUseRespectsActiveScope()
    {
        using var outer = Localization.Scope(Language.English);
        Assert.Equal(Language.English, Localization.Current);
        using (Localization.Use(Language.Japanese))
        {
            Assert.Equal(Language.Japanese, Localization.Current);
        }
        Assert.Equal(Language.English, Localization.Current);
    }

    [Fact]
    public void PlanExtensionsIsolateSnapshotMutationsAndClampNoteLengths()
    {
        var registry = new ExtensionRegistry();
        var mutator = new MutatingExtension();
        registry.Register(mutator);

        var snapshot = new GameSnapshot { Inventory = new InventoryState { Width = 4, Height = 4, Storage = 16 } };
        snapshot.Inventory.Items.Add(new PlacedItem { DefinitionId = 1, InstanceId = 1 });

        registry.Overlay(snapshot, CharmValueBook.Empty, _ => { });
        Assert.Single(snapshot.Inventory.Items);

        var notes = registry.Notes(snapshot, new ExtensionNoteContext(false, Array.Empty<string>()), _ => { });
        Assert.Single(notes.Lines);
        Assert.True(notes.Lines[0].Length <= ExtensionRegistry.MaxLineLength);
        var candidate = notes.Candidate(1);
        Assert.NotNull(candidate);
        Assert.True(candidate!.Description.Length <= ExtensionRegistry.MaxDescriptionLength);
    }

    [Fact]
    public void ApplyPlanValidatorRejectsMovingImmovableItems()
    {
        var command = new ApplyPlanCommand
        {
            ExpectedWidth = 3,
            ExpectedHeight = 3,
            ExpectedStorage = 9,
            Targets =
            {
                new PlanTarget
                {
                    InstanceId = -1,
                    From = new GridPos(0, 0),
                    To = new GridPos(1, 0),
                    Immovable = true,
                },
            },
        };
        var live = new[]
        {
            new LivePlanItem { InstanceId = -1, Position = new GridPos(0, 0) },
        };
        var error = ApplyPlanValidator.Validate(command, live, 3, 3, 9);
        Assert.NotNull(error);
    }

    [Fact]
    public void CatalogBundleStoreWriteAtomicHandlesRelativeFilePath()
    {
        var relative = "sephplanner-atomic-" + Guid.NewGuid().ToString("N") + ".tmp";
        var fullPath = Path.GetFullPath(relative);
        try
        {
            CatalogBundleStore.WriteAtomic(relative, "ok");
            Assert.Equal("ok", File.ReadAllText(fullPath));
        }
        finally
        {
            if (File.Exists(fullPath)) File.Delete(fullPath);
        }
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

    private sealed class MutatingExtension : IPlanExtension, IPlanExtensionNotes
    {
        public string Id => "mutator";

        public CharmValueFile? Values(GameSnapshot snapshot)
        {
            snapshot.Inventory?.Items.Clear();
            return null;
        }

        public ExtensionNotes? Notes(GameSnapshot snapshot, ExtensionNoteContext context)
        {
            snapshot.Inventory?.Items.Clear();
            return new ExtensionNotes
            {
                Lines = { new string('a', ExtensionRegistry.MaxLineLength + 50) },
                Candidates =
                {
                    [1] = new CandidateNote
                    {
                        Tag = "tag",
                        Description = new string('b', ExtensionRegistry.MaxDescriptionLength + 50),
                    },
                },
            };
        }
    }
}
