using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using Mirror;
using SephPlanner.Core.Extensions;
using SephPlanner.Core.Planning;
using SephPlanner.Core.Runtime;
using SephPlanner.Core.Solver;
using SephPlanner.Plugin.Host;
using SephPlanner.Plugin.Ui;
using UnityEngine;
using UnityEngine.InputSystem;
using static SephPlanner.Core.Text.Localization;
using Localization = SephPlanner.Core.Text.Localization;
using Phrase = SephPlanner.Core.Text.Phrase;

namespace SephPlanner.Plugin
{
    /// <summary>
    /// 세피리아 상태를 읽어 게임 HUD에 배치와 추천을 표시하고, 싱글플레이에서는 제안된 배치를
    /// 게임 자체의 이동 경로로 적용한다. 멀티 세션에서는 읽기만 한다.
    ///
    /// 게임의 창작마당 모드 로더가 부르는 진입점(<c>WorkshopHost/WorkshopEntry</c>)이 <see cref="PluginHost"/> 를 채운 뒤
    /// 이 컴포넌트를 붙인다.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "Unity의 OnDestroy에서 계산 작업을 정리합니다.")]
    internal sealed partial class SephPlannerPlugin : MonoBehaviour
    {
        private PluginSettings _settings;
        private Harmony _harmony;
        private float _nextPoll;
        private bool _catalogRetryArmed;
        private bool _inRun;
        private PlanVerificationStatus _simulationVerification;
        private string _simulationReason = "";
        private string _simulationReasonKorean = "";
        private string _lastSephiriteReport;
        private int _verifiedTablets;
        private int _verifiedFixedCells;
        private int _unexplainedFixedCells;
        private string _reportedFixedEffectMismatch = "";

        private readonly NativeHud _hud = new NativeHud();
        private readonly PadInput _pad = new PadInput();
        private SettingsWindow _window;
        private BuildWindow _build;
        private PluginPreferences _prefs;
        private bool _newRunPending;

        // 확장이 덮은 값어치 표. 계획·화면·진단이 같은 표를 보도록 폴링마다 한 번 짓고 함께 쓴다.
        private CharmValueBook _charmValues;

        // 확장이 HUD 에 얹는 글자. 값어치 표와 같은 때 받아 두고 화면은 이것을 그린다.
        private PlanNotes _extensionNotes = PlanNotes.Empty;
        private ExtensionNoteContext _noteContext;
        private int _noteContextRevision = -1;
        private PlanRunner _runner;
        private readonly PlanRunState _runState = new PlanRunState();
        private readonly HudFrame _hudFrame = new HudFrame();
        private GameSnapshot _lastSnapshot;
        private int _pollRevision;
        private bool _cachedAutoPlaceAllowed;
        private int _cachedAutoPlacePoll = -1;
        private GameSnapshot _cachedAutoPlaceSnapshot;
        private Plan _cachedAutoPlaceLatest;
        private string _cachedAutoPlaceError;
        private long _cachedAutoPlaceRequested = -1;
        private long _cachedAutoPlacePublished = -1;
        private bool _cachedAutoPlaceMultiplayer;
        private bool _cachedAutoPlaceInProgress;
        private bool _cachedAutoPlaceRecovery;
        private string _cachedAutoPlacePreview;
        private string _cachedAutoPlaceFingerprint;
        private string _cachedAutoPlaceCatalogGen;
        private PlanVerificationStatus _cachedAutoPlaceVerification;
        private bool _cachedAutoPlaceQueryVerified;
        private bool _cachedAutoPlaceNetServer;
        private bool _cachedAutoPlaceNetClient;
        private bool _cachedAutoPlaceDowned;
        private bool _cachedAutoPlaceHolding;
        private Vector2 _moveSavedMargin;
        private float _hideToastUntil;
        private DiagnosticCapture _pendingDiagnostic;
        private DiagnosticText _diagnosticLog;
        private string _diagnosticNotice;
        private float _diagnosticNoticeUntil;
        private string _lastPanelOrigin;
        private string _lastPanelBlocker;
        private readonly Dictionary<string, string> _lastErrors = new Dictionary<string, string>();
        private readonly HashSet<string> _owedDiagnostics = new HashSet<string>();

        // Guarded 에 메서드를 그대로 넘기면 부를 때마다 대리자를 새로 짓는다. 매 프레임 도는 것만 담아 둔다.
        private Action _capturePad, _handleInput, _takePlanFailure, _dropStaleWindows, _updateNativePanel;

        private string _lastWindowOrigin;
        private string _lastCatalogError = "";
        private string _lastWindowBlocker;
        private PanelLayout _builtLayout;
        private float _appliedOpacity = -1f;
        private bool _expanded;
        private bool _hidden;
        private readonly AdvicePanelExpansion _adviceExpansion = new AdvicePanelExpansion();
        private bool _moving;
        private bool _panelEnabledLastFrame;
        private bool _panelAwaitingRefresh;

        /// <summary>지금 미리보고 있는 후보. 빈 문자열이면 미리보기가 꺼져 있다.</summary>
        private string _previewKey = "";

        private string _currentPlacementFingerprint = "";
        private string _currentCatalogGeneration = "";
        private string _autoPlaceResult = "";
        private float _autoPlaceShownUntil;

        /// <summary>
        /// 코어의 절반, 많아야 여덟. 측정에서 여덟을 넘기면 더 빨라지지 않았고, 나머지는 게임 몫으로 남긴다.
        /// </summary>
        private void ApplyHighPerformance() =>
            SolverOptions.DefaultParallelism = _settings.HighPerformance.Value
                ? Math.Min(8, Math.Max(1, Environment.ProcessorCount / 2))
                : 1;

        private void Awake()
        {
            _settings = new PluginSettings(PluginHost.Settings, Log.Info);
            ApplyHighPerformance();
            _settings.HighPerformance.SettingChanged += (_, _) => ApplyHighPerformance();
            _prefs = PluginPreferences.Load(Log.Warning);
            _window = new SettingsWindow(_settings.Rows, ExtensionRows, WindowActions);
            _build = new BuildWindow(_prefs, CurrentBuild);
            _diagnosticLog = new DiagnosticText(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), PluginHost.GameFolder);
            Log.Written += CaptureOwnLog;
            GameBinding.LogTo(Log.Warning);
            _harmony = new Harmony(PluginIdentity.Guid);
            TabletRotationTooltipGuard.Install(_harmony, Log.Warning);
            MovePauseGuard.Install(_harmony, Log.Warning);
            CatalogSource.Install(_harmony, Log.Warning);
            FixedEffectLayer.Log = Log.Info;
            HorayModAPI.OnStartSessionClientside += StartSession;
            HorayModAPI.OnAllDatabasesReady += DatabasesReady;

            // 실행기는 카탈로그가 준비된 뒤에 생기고 F9 뒤에는 새로 지어진다. 지금 것을 그때그때
            // 묻게 해 두면 계측 쪽이 그 수명을 몰라도 된다.
            FrameCost.PlanStats = () => _runner?.Stats;
            Log.Info(PluginIdentity.Describe());

            StartDiagnostics();
            Application.logMessageReceivedThreaded += CaptureGameLog;
            Guarded(StartLanguage, "화면 언어");
        }

        private void StartLanguage()
        {
            _settings.Language.SettingChanged += (_, _) => ApplyLanguage();
            PlannerWindow.Scale = _settings.Scale.Value;
            _settings.Scale.SettingChanged += (_, _) => ApplyWindowScale();
            LocalizationManager.Instance.OnLanguageChanged += GameLanguageChanged;
            ApplyLanguage();
        }

        private void OnEnable() => InputSystem.onBeforeUpdate += CapturePadContext;

        private void OnDisable()
        {
            InputSystem.onBeforeUpdate -= CapturePadContext;
            _pad.Clear();
        }

        private void CapturePadContext() => Guarded(_capturePad ??= _pad.Capture, "패드 입력 준비");

        private void Update()
        {
            var panelEnabled = _settings.Panel.Value;
            if (panelEnabled && !_panelEnabledLastFrame) _panelAwaitingRefresh = true;
            _panelEnabledLastFrame = panelEnabled;

            FrameCost.CountFrame();

            // 단축키·화면 쪽에서 난 예외가 폴링까지 굶기면 안 된다. Update 안의 예외는 유니티가
            // Player.log 에만 쌓고 우리 로그는 조용하므로, 여기서 잡아 같은 것 한 번씩 남긴다.
            // 창을 여는 일(단축키, 진단 안내)보다 먼저 낡은 창을 버린다. 뒤에 두면 크기·언어를 바꾼 직후 한 프레임
            // 동안 옛 창이 열려 그대로 남는다. 바꾸는 쪽은 설정 창의 버튼이라 우리 Update 밖에서 온다.
            Guarded(_dropStaleWindows ??= DropStaleWindows, "낡은 창 정리");
            Guarded(_handleInput ??= HandleInput, "입력 처리");
            Guarded(_takePlanFailure ??= TakePlanFailure, "자동 진단 처리");
            PollDiagnostics();

            var panelStarted = FrameCost.Now;
            Guarded(_updateNativePanel ??= UpdateNativePanel, "화면 갱신");
            FrameCost.Panel.Add(panelStarted);

            ReportFrameCost();

            if (Time.unscaledTime < _nextPoll) return;
            // 하한은 설정의 범위가 지킨다. 여기서 다시 자르면 그 범위가 무슨 값인지 두 군데에 적힌다.
            _nextPoll = Time.unscaledTime + _settings.PollInterval.Value;

            // 적용 중에는 격자가 걸음마다 바뀐다. 그때마다 다시 풀면 돌고 있던 빔 서치를 취소하고
            // 새로 시작하는 일을 초당 몇 번씩 하게 된다 - 하필 서버 왕복을 기다리는 동안이다.
            // 끝나면 AutoPlaceFinished 가 _nextPoll 을 0 으로 두어 곧바로 다시 읽는다.
            if (PlanApplier.InProgress) return;
            PollGameState();
        }

        private float _nextCostReport;

        /// <summary>
        /// 메인 스레드 부담을 이따금 로그에 남긴다. F10 을 누르지 않아도 숫자가 남아야, 끊긴다는
        /// 제보를 받았을 때 추측 대신 로그로 답할 수 있다.
        /// </summary>
        private void ReportFrameCost()
        {
            if (Time.unscaledTime < _nextCostReport) return;

            // 첫 보고는 한 바퀴 돌고 나서 한다. 부팅 직후의 몇 프레임은 대표값이 아니다.
            var first = _nextCostReport == 0f;
            _nextCostReport = Time.unscaledTime + 300f;
            if (first || FrameCost.Poll.Count == 0) return;

            Log.Info(FrameCost.Summary());
        }

        /// <summary>
        /// 이 자리에서 처음 보는 오류인가. 매 프레임 도는 자리들이라 같은 것을 되풀이해 남기면
        /// 로그가 못 쓰게 된다.
        ///
        /// <b>자리마다 따로 센다.</b> 예전에는 입력·화면 갱신·그리기가 마지막 오류 하나를 함께
        /// 썼는데, 서로 다른 둘이 번갈아 나면 억제가 아예 듣지 않아 프레임마다 두 줄씩 쌓였다.
        /// </summary>
        private bool NewError(string label, string message)
        {
            if (_lastErrors.TryGetValue(label, out var previous) && previous == message) return false;

            _lastErrors[label] = message;
            return true;
        }

        private void Guarded(Action step, string label)
        {
            try
            {
                step();
            }
            catch (Exception ex)
            {
                RepeatingError(label, label, ex, label != "진단 전송 상태" && label != "자동 진단 처리");
            }
        }

        /// <summary>
        /// 매 프레임 날 수 있는 예외를 로그와 자동 진단 큐에 넘긴다. 같은 예외는 로그에 한 번만 남기고, 큐에도 받거나
        /// 거절할 때까지만 내민다 - 큐는 가림 정규식과 모양 비교를 돌므로 프레임마다 부르면 그 값이 매 프레임 든다.
        /// 큐가 잠시 막혀 있던(동의 전, 다른 진단 처리 중, 전송 간격) 예외는 되풀이될 때 다시 내민다. 처음 한 번만
        /// 내밀면 막힌 그 한 번으로 그 실행 내내 진단이 올라가지 않는다.
        /// </summary>
        private void RepeatingError(string label, string stage, Exception ex, bool diagnose)
        {
            if (NewError(label, ex.GetType().Name + ": " + ex.Message))
            {
                Log.Error(label + " 실패 - " + ex);
                if (diagnose) _owedDiagnostics.Add(label);
            }
            // 막힌 동안 묻지 않는다. 자동 진단을 거절한 실행에서는 늘 막혀 있어, 그러지 않으면 스택 문자열을 매 프레임 짓는다.
            if (_owedDiagnostics.Contains(label) && !AutomaticQueueBlocked() && !QueueAutomaticDiagnostic(stage, ex.ToString()))
                _owedDiagnostics.Remove(label);
        }

        private void HandleInput()
        {
            if (_window.PollShortcutCapture()) return;
            if (_settings.DumpKey.Value.IsDown()) StartDump();
            if (_settings.InventoryDumpKey.Value.IsDown()) DumpInventory();
            // 화면 스위치 밖이어야 한다. 화면을 끈 뒤 이 키까지 죽으면 되켤 길이 없다.
            if (_settings.SettingsKey.Value.IsDown()) ToggleWindow(_window, _settings.SettingsKey, "설정 창");
            if (_settings.BuildKey.Value.IsDown()) ToggleWindow(_build, _settings.BuildKey, "빌드 창");
            if (_build.IsOpen && !_window.IsOpen)
            {
                if (RightClicked()) _build.RightClick(Cursor());
                _build.PollPaging();
            }
            HandlePadInput();
            if (_settings.Panel.Value)
            {
                if (_settings.PreviewKey.Value.IsDown()) CyclePreview();
                if (_settings.HideKey.Value.IsDown()) ToggleHidden();
                if (_settings.ExpandKey.Value.IsDown()) ToggleExpand();
                if (_settings.AutoPlaceKey.Value.IsDown()) AutoPlace();
                if (_settings.PinUpKey.Value.IsDown()) StepSelectedPin(1);
                if (_settings.PinDownKey.Value.IsDown()) StepSelectedPin(-1);
                if (_settings.OpacityKey.Value.IsDown()) _settings.CycleOpacity();
                if (_settings.MoveKey.Value.IsDown()) ToggleMove();
                if (_moving)
                {
                    if (AnyWindowOpen()) CancelMove(silent: true);
                    else if (RightClicked() ||
                             (UnityEngine.InputSystem.Keyboard.current != null &&
                              UnityEngine.InputSystem.Keyboard.current.escapeKey.wasPressedThisFrame))
                        CancelMove(silent: false);
                    else _hud.DragTo(Cursor());
                }

                // 커서를 읽기만 한다. 그려 둔 사각형과 겹치는지 우리가 세므로 raycastTarget 을
                // 켤 필요가 없고, HUD 가 게임 입력을 가져가지 않는다는 보장이 그대로 남는다.
                _hud.UpdateHover(Cursor(), !_hidden && !_moving && !AnyWindowOpen());
            }

            if (_catalogRetryArmed && !_dumping)
            {
                _catalogRetryArmed = false;
                if (!CatalogDump.HasCatalog()) StartDump();
            }
        }

        /// <summary>
        /// 카탈로그가 없는 채로 남았으면 다음 런 시작에 한 번 더 시도한다. 데이터베이스 준비
        /// 신호는 한 번뿐이라, 그때 실패하면 F9 를 누르기 전까지 아무것도 되지 않는다.
        /// </summary>
        private void ArmCatalogRetry(GameSnapshot snapshot)
        {
            var inRun = snapshot?.Inventory != null;
            if (inRun && !_inRun) _catalogRetryArmed = true;
            _inRun = inRun;
        }

        private void DatabasesReady()
        {
            CatalogSource.MarkDatabasesReady();
            _catalogRetryArmed = true;
        }

        private bool _dumping;

        /// <summary>
        /// 질의 전수 검증이 무거워, 한 프레임에 다 하면 게임이 수 초 멈춘다.
        /// 코루틴으로 프레임에 나눠 돌린다.
        /// </summary>
        private void StartDump()
        {
            if (_dumping)
            {
                Log.Info("데이터 덤프가 이미 진행 중입니다.");
                return;
            }
            StartCoroutine(DumpRoutine());
        }

        private System.Collections.IEnumerator DumpRoutine()
        {
            _dumping = true;

            // 모드 아이템이 데이터베이스에 등록된 뒤에 읽어야 한다. 타이틀에서 누르면 세이브에 들어갈 때까지 미룬다.
            if (!CatalogSource.DatabasesReady)
            {
                Log.Info("데이터 덤프 대기 - 세이브에 들어가 게임 데이터가 준비되면 진행합니다.");
                while (!CatalogSource.DatabasesReady) yield return new WaitForSecondsRealtime(0.5f);
            }

            string generation;
            try
            {
                generation = CatalogDump.BeginRefresh();
            }
            catch (Exception ex)
            {
                Log.Error("데이터 덤프를 시작하지 못했습니다: " + ex);
                QueueAutomaticDiagnostic("데이터 덤프를 시작하지 못했습니다: ", ex.ToString());
                _dumping = false;
                yield break;
            }

            // 정의가 바뀌었을 수 있으므로 인게임 풀이가 쓰던 카탈로그를 버리고 다시 짓게 한다.
            CatalogSource.Invalidate();
            _runner?.Dispose();
            _runner = null;

            var readyDeadline = Time.realtimeSinceStartup + 30f;
            while (CatalogSource.Get() == null)
            {
                if (Time.realtimeSinceStartup >= readyDeadline)
                {
                    Log.Error("데이터 덤프 보류 - 카탈로그 준비 실패: " + CatalogSource.LastError +
                                    ". 게임 화면이 열린 뒤 F9로 다시 시도하세요.");
                    FailDump(generation, "카탈로그 준비 실패: " + CatalogSource.LastError);
                    _dumping = false;
                    yield break;
                }
                yield return new WaitForSecondsRealtime(0.5f);
            }

            // 이터레이터 안에서 던진 예외를 그대로 두면 코루틴이 죽으면서 _dumping 이 영영 참으로
            // 남는다. 한 걸음씩 감싸서 실패해도 플래그를 되돌린다.
            var steps = CatalogDump.WriteRoutine(Log.Info, generation);
            var completed = false;
            while (true)
            {
                try
                {
                    if (!steps.MoveNext())
                    {
                        completed = true;
                        break;
                    }
                }
                catch (Exception ex)
                {
                    Log.Error("데이터 덤프 실패: " + ex);
                    QueueAutomaticDiagnostic("데이터 덤프 실패: ", ex.ToString());
                    FailDump(generation, ex.Message);
                    break;
                }
                yield return steps.Current;
            }
            if (completed) CatalogSource.Invalidate();
            _dumping = false;
        }

        private static void FailDump(string generation, string reason)
        {
            try
            {
                CatalogDump.FailRefresh(generation, reason);
            }
            catch (Exception ex)
            {
                Log.Error("카탈로그 실패 상태도 기록하지 못했습니다: " + ex);
            }
        }

        private void DumpInventory()
        {
            if (DiagnosticBusy())
            {
                Report(Tr("진단을 처리 중입니다. 전송 또는 선택이 끝난 뒤 다시 눌러 주세요."));
                return;
            }
            try
            {
                var capture = CollectDiagnostic();
                _pendingDiagnostic = capture;
                if (!AskToSend(capture)) FinishDiagnostic(DiagnosticNote.None);
            }
            catch (Exception ex)
            {
                Log.Error("인벤토리 덤프 실패: " + ex);
                ReportDiagnostic(Tr("진단 또는 재현 자료 저장에 실패했습니다. 로그 파일({0})을 확인하세요.", PluginHost.LogFile));
            }
        }

        private DiagnosticCapture CollectDiagnostic()
        {
            var capture = new DiagnosticCapture(_diagnosticLog, Log.Warning);

            // 구역 하나가 터져도 파일은 남지만, 그 사실이 로그와 보고서 요약에도 있어야 한다.
            void DumpSectionFailed(object message)
            {
                Log.Warning(message);
                capture.Warn("inventory-dump.txt", message?.ToString() ?? "");
            }

            capture.Collect("inventory-dump.txt", () =>
            {
                var avatar = GameReader.FindLocalPlayer();
                return avatar?.Inventory == null ? null : InventoryDiagnostics.Write(
                    avatar.Inventory, avatar, _settings.OfferRadius.Value, capture.DirectoryPath, DumpSectionFailed);
            }, legacy: true);
            capture.Collect("inventory-snapshot.json", () => GameReader.FindLocalPlayer()?.Inventory == null ? null :
                InventoryDiagnostics.WriteSnapshot(GameReader.Read(_settings.OfferRadius.Value), capture.DirectoryPath), legacy: true);
            capture.Collect("plan.replay", () =>
            {
                var replay = _runner?.CaptureReplay();
                if (replay == null) return null;
                replay.Producer = PluginIdentity.Describe();
                var extensions = PlanExtensions.Shared.Stamps();
                if (extensions.Count > 0) replay.Extensions = extensions;
                var directory = Path.Combine(PlannerData.DataDirectory, "reproductions");
                Directory.CreateDirectory(directory);
                var original = Path.Combine(directory, CatalogBundleStore.NewGeneration() + ".replay");
                PlanReplayFile.Write(original, Newtonsoft.Json.JsonConvert.SerializeObject(replay, Newtonsoft.Json.Formatting.Indented));
                return capture.WriteReplayCopy(replay, original);
            });
            return capture;
        }

        private void GameLanguageChanged(string code) => ApplyLanguage();

        /// <summary>
        /// 화면 언어를 정하고, 바뀌었으면 지은 화면을 버린다. 계획은 다음 폴링에서 지문이 바뀌어 새 언어로 다시 풀린다.
        /// 열린 창은 닫힐 때 버린다 - 열린 채로 부수면 게임의 창 스택이 죽은 창을 쥔다. 언어를 고른 설정 창만은 게임의
        /// 길로 닫았다가 새 언어로 다시 연다. 닫힐 때까지 미루면 방금 고른 언어가 그 창에 안 보여 안 먹은 것처럼 보였다.
        /// </summary>
        private void ApplyLanguage()
        {
            var gameLanguage = LocalizationManager.Instance.CurrentLanguage;
            var fixedLanguage = Localization.TryParse(_settings.Language.Value, out var chosen);
            // 플러그인이 게임보다 먼저 뜨면 게임 언어가 아직 비어 있다. 게임이 언어를 읽으면 이벤트로 다시 온다.
            if (!fixedLanguage && string.IsNullOrEmpty(gameLanguage)) return;
            var language = fixedLanguage ? chosen : Localization.FromGame(gameLanguage);
            if (language == Localization.Current && _languageApplied) return;
            _languageApplied = true;
            Localization.Current = language;
            _settings.ForgetRows();
            _hud.Destroy();
            RebuildWindows();
            Log.Info("화면 언어: " + Localization.Code(language));
        }

        private void ApplyWindowScale()
        {
            PlannerWindow.Scale = _settings.Scale.Value;
            RebuildWindows();
        }

        private void RebuildWindows()
        {
            _windowsStale = true;
            if (_window != null && _window.IsOpen)
            {
                _reopenSettings = true;
                _window.Close();
            }
        }

        private bool _languageApplied;
        private bool _windowsStale;
        private bool _reopenSettings;

        private void DropStaleWindows()
        {
            if (!_windowsStale) return;
            var open = false;
            foreach (var window in OwnWindows())
            {
                if (window == null) continue;
                if (window.IsOpen) open = true;
                else window.Destroy();
            }
            _windowsStale = open;
            if (!_reopenSettings || _window.IsOpen) return;
            _reopenSettings = false;
            ToggleWindow(_window, _settings.SettingsKey, "설정 창");
        }

        private IEnumerable<PlannerWindow> OwnWindows()
        {
            yield return _window;
            yield return _build;
            var more = new List<PlannerWindow>();
            AddDiagnosticWindows(more);
            foreach (var window in more) yield return window;
        }

        private void CaptureOwnLog(LogLevel level, string message) =>
            _diagnosticLog.Append(DateTime.UtcNow.ToString("O") + " [" + level + "] " + message);

        // 게임이 Debug.LogError 로만 남기는 단서가 있다(권한 중첩, 고정 각인 칸 누락, 판 재시작 예외).
        // 사용자가 Player.log 를 찾아 보내지 않아도 진단에 실리게 한다. 우리 로그가 유니티 로그로 가는 판(창작마당)
        // 에서는 우리 줄이 여기로도 돌아오는데, 그것은 CaptureOwnLog 가 이미 담았다.
        private void CaptureGameLog(string message, string stackTrace, LogType type)
        {
            if (PluginHost.IsOwnGameLogLine(message)) return;
            _diagnosticLog.AppendGame((GameLogKind)(int)type, message, stackTrace, DateTime.UtcNow);
        }

        /// <summary>설명 파일을 쓴다. 실패하면 화면에 알리고 거짓을 돌려준다.</summary>
        private bool WriteDiagnostic(DiagnosticCapture capture, DiagnosticNote note)
        {
            try
            {
                capture.Finish(PluginIdentity.Describe(),
                    ReplayPreferences.From(Preferences()), note,
                    extensions: PlanExtensions.Shared.Stamps());
                Log.Info("이번 진단 보관 위치: " + capture.DirectoryPath);
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("진단 설명 저장 실패: " + ex);
                ReportDiagnostic(Tr("진단 설명을 저장하지 못했습니다. 로그 파일({0})을 확인하세요.", PluginHost.LogFile));
                return false;
            }
        }

        /// <summary>메모가 정해진 뒤에 설명 파일을 쓰고 전송 또는 로컬 보관으로 넘긴다.</summary>
        private void FinishDiagnostic(DiagnosticNote note)
        {
            var capture = _pendingDiagnostic;
            _pendingDiagnostic = null;
            if (capture == null || !WriteDiagnostic(capture, note)) return;
            Deliver(capture);
        }

        private bool QueueAutomaticDiagnostic(string stage, string detail) => QueueAutomaticDiagnostic(stage, detail, null);

        /// <summary>물음에 답해야 닫히는 창(진단 동의)이 떠 있는가.</summary>
        private bool AnsweringWindowOpen() => DiagnosticWindowOpen();

        private void TakePlanFailure()
        {
            var failure = _runner?.TakeFailure();
            if (failure == null) return;
            if (NewError(failure.Stage, failure.Detail)) Log.Error(failure.Stage + " 실패: " + failure.Detail);
            QueueAutomaticDiagnostic(failure.Stage, failure.Detail, failure);
        }

        private void ReportDiagnostic(string message)
        {
            _diagnosticNotice = message;
            _diagnosticNoticeUntil = Time.unscaledTime + AutoPlaceNoticeSeconds;
        }

        private bool AnyWindowOpen() => _window.IsOpen || _build.IsOpen || AnsweringWindowOpen();

        private void PollGameState()
        {
            var started = FrameCost.BeginPoll();
            try
            {
                var step = FrameCost.Now;
                var snapshot = GameReader.Read(_settings.OfferRadius.Value, _settings.Recommendations.Value);
                FrameCost.Read.Add(step);
                _pollRevision++;
                if (snapshot.Inventory == null) NetworkRegistry.ClearAll();

                step = FrameCost.Now;
                var simulation = GameReader.CheckSimulation();
                FrameCost.Simulation.Add(step);
                VerifySimulation(simulation);

                ReportSephirites(snapshot);
                ArmCatalogRetry(snapshot);
                ForgetLastRun(snapshot);

                step = FrameCost.Now;
                FeedNativePanel(snapshot);
                FrameCost.Feed.Add(step);
            }
            catch (Exception ex)
            {
                // 게임 업데이트로 내부 구조가 바뀌면 여기서 터진다. 게임을 죽이지 않고 물러선다.
                Log.Error("스냅샷 생성 실패: " + ex);
                QueueAutomaticDiagnostic("스냅샷 생성 실패: ", ex.ToString());
                _nextPoll = Time.unscaledTime + 5f;
            }
            FrameCost.FinishPoll(started);
        }

        /// <summary>
        /// 게임이 세션을 세울 때 부른다(<c>DungeonManager.MarkSessionStartedForClients</c>, 참가자는
        /// <c>OnStartClient</c>). 저장된 판을 이어 하면 <paramref name="isSaved"/> 가 참이라 지정을 둔다.
        /// </summary>
        private void StartSession(bool isSaved)
        {
            if (!isSaved)
            {
                _newRunPending = true;
                PlanExtensions.Shared.Restore();
            }
            GameReader.ForgetArrivals();
            GameReader.ForgetCritical();
        }

        /// <summary>
        /// 새 판의 가방이 처음 읽힐 때 지난 판의 지정을 정리한다. 세션 신호는 아바타보다 먼저 올 수
        /// 있어 가방이 읽힐 때까지 미룬다 - 빈 가방으로 정리하면 시작 아이템의 지정까지 지운다.
        /// </summary>
        private void ForgetLastRun(GameSnapshot snapshot)
        {
            if (!_newRunPending || snapshot.Inventory == null) return;
            _newRunPending = false;
            if (!_settings.ForgetOnNewRun.Value) return;

            var present = new HashSet<int>();
            foreach (var item in snapshot.Inventory.Items) present.Add(item.DefinitionId);
            foreach (var tablet in snapshot.Inventory.Tablets) present.Add(tablet.DefinitionId);
            var forgotten = _prefs.ForgetAbsent(present);
            if (forgotten == 0) return;

            Log.Info($"새 판 - 가방에 없는 아이템 {forgotten}종의 지정을 정리했습니다.");
            Report(Tr("지난 판의 지정 {0}개를 정리했습니다. {1}의 ‘새 판에서 지난 판 지정 정리’로 끌 수 있습니다.",
                forgotten, Describe(_settings.SettingsKey)));
        }

        /// <summary>
        /// 근처 세피라이트의 상태를 남긴다. 무엇이 왜 후보에 못 들어갔는지 나중에 읽을 수 있어야 한다.
        /// </summary>
        private void ReportSephirites(GameSnapshot snapshot)
        {
            var report = OfferReader.LastSephiriteReport;
            if (report == _lastSephiriteReport) return;

            _lastSephiriteReport = report;
            Log.Info($"세피라이트 {(report.Length == 0 ? "없음" : report)} -> 후보 {snapshot.Offers.Count}개");
        }

        private void VerifySimulation(RuntimeSimulationCheck verification)
        {
            // 같은 어긋남인지는 한국어로 가른다. 화면 언어를 바꿨다고 새 어긋남으로 다시 알리지 않게.
            var korean = verification.Reason?.Korean ?? "";
            var changed = verification.Status != _simulationVerification || korean != _simulationReasonKorean;
            _simulationVerification = verification.Status;
            _simulationReason = verification.Reason?.ToString() ?? "";
            _simulationReasonKorean = korean;
            if (changed && verification.Status == PlanVerificationStatus.Failed)
            {
                Log.Warning(korean);
                QueueAutomaticDiagnostic("시뮬레이션 불일치", korean);
            }

            _unexplainedFixedCells = verification.UnexplainedFixedCells;
            var mismatch = verification.FixedEffectMismatch;
            var mismatchKey = verification.FixedEffectMismatchKey;
            if (mismatch.Length > 0 && mismatchKey != _reportedFixedEffectMismatch)
            {
                _reportedFixedEffectMismatch = mismatchKey;
                Log.Warning(mismatch);
                QueueAutomaticDiagnostic("고정 효과 원본 불일치", mismatch, null, mismatchKey);
            }

            // 일치할 때 아무것도 남기지 않으면 검증이 돌았는지조차 알 수 없다.
            var checkedTablets = SimulationVerifier.LastCheckedTablets;
            var fixedCells = SimulationVerifier.LastFixedCells;
            if (verification.Status == PlanVerificationStatus.Passed &&
                (checkedTablets > _verifiedTablets || fixedCells > _verifiedFixedCells))
            {
                if (checkedTablets > _verifiedTablets) _verifiedTablets = checkedTablets;
                if (fixedCells > _verifiedFixedCells) _verifiedFixedCells = fixedCells;
                Log.Info(
                    $"시뮬레이터 검증 통과 - 석판 {checkedTablets}개, 고정 효과 {fixedCells}칸과 칸별 레벨까지 일치");
            }
        }

        /// <summary>
        /// 인게임 화면이 쓸 배치를 푼다. 스냅샷이 그대로면
        /// 다시 풀지 않는다 - 같은 답을 얻자고 매번 빔 서치를 돌릴 이유가 없다.
        /// </summary>
        private void FeedNativePanel(GameSnapshot snapshot)
        {
            _lastSnapshot = snapshot;
            if (!_settings.Panel.Value) return;

            if (_runner == null)
            {
                // 카탈로그를 짓는 일은 아이템을 통째로 훑는 것이라 무겁다. 게임 데이터베이스가 서고
                // 덤프가 끝나 정의가 갖춰진 뒤에 한 번만 짓는다. 데이터베이스는 타이틀이 아니라
                // 세이브에 들어갈 때 서므로, 그 전에 지어 보면 폴링마다 실패한다(제보 3e262106, 527회).
                if (!CatalogSource.DatabasesReady || _dumping || !CatalogDump.HasCatalog()) return;

                var catalog = CatalogSource.Get();
                if (catalog == null)
                {
                    if (CatalogSource.LastError != _lastCatalogError)
                    {
                        _lastCatalogError = CatalogSource.LastError;
                        Log.Info("데이터를 아직 짓지 못했습니다. 다음에 다시 시도합니다 - " +
                                       CatalogSource.LastError);
                    }
                    return;
                }
                _lastCatalogError = "";
                _runner = new PlanRunner(catalog);
            }

            // 확장은 계획을 지을 때만 부른다(IPlanExtension 의 약속). 가방이 없는 스냅샷으로는 계획을 짓지 않는데, 그때도
            // 부르면 가방을 null 로 받을 줄 모르는 확장이 마을·타이틀에서 터져 그 판 내내 꺼진다.
            if (snapshot.Inventory != null)
            {
                _charmValues = PlanExtensions.Shared.Overlay(snapshot, CharmValueSource.Book, message => Log.Error(message));
                _extensionNotes = PlanExtensions.Shared.Notes(snapshot, NoteContext(), message => Log.Error(message));
            }
            var preferences = Preferences();
            _currentCatalogGeneration = CatalogDump.ActiveGeneration;
            _runner.Submit(snapshot, preferences, _currentCatalogGeneration);

            // 실행기가 방금 계산한 것을 받아 온다. 여기서 다시 계산하면 폴링마다 가방 전체를
            // 두 번 해싱하는 셈이고, 그 값이 폴링 시간의 절반이었다.
            _currentPlacementFingerprint = _runner.PlacementFingerprint;
            _panelAwaitingRefresh = false;
        }

        /// <summary>확장에 읽기 전용으로 넘기는 플레이어 지정. 빌드 창에서 바꿀 때만 다시 짓는다.</summary>
        private ExtensionNoteContext NoteContext()
        {
            if (_noteContext == null || _noteContextRevision != _prefs.Revision)
            {
                _noteContextRevision = _prefs.Revision;
                _noteContext = new ExtensionNoteContext(_prefs.Preset() != null, _prefs.PriorityCategories);
            }
            return _noteContext;
        }

        /// <summary>
        /// F3 "확장 모드" 묶음의 줄들. 창을 짓거나 확장의 줄 하나가 바뀔 때마다 새로 받는다 - 켜기를 끄면 아래 줄이
        /// 접히는 것처럼, 무엇을 보여 줄지는 확장이 그때그때 정한다.
        /// </summary>
        private List<OptionRow> ExtensionRows()
        {
            var rows = new List<OptionRow>();
            var groups = PlanExtensions.Shared.OptionGroups(message => Log.Error(message));
            if (groups.Count == 0) return rows;

            rows.Add(OptionRow.Heading(Tr("확장 모드")));
            foreach (var group in groups)
            {
                rows.Add(OptionRow.Subheading(group.Disabled
                    ? Widgets.Literal(group.Title) + "  " + Tr("오류로 새 판까지 꺼짐")
                    : Widgets.Literal(group.Title)));
                foreach (var option in group.Options)
                {
                    rows.Add(new OptionRow
                    {
                        Label = Widgets.Literal(option.Label),
                        Choices = Array.ConvertAll(option.Choices, Widgets.Literal),
                        Read = option.Read,
                        Write = option.Write,
                        Rebuilds = true,
                    });
                }
            }
            return rows;
        }

        /// <summary>빌드 창이 목록을 채울 재료. 창은 열려 있는 동안 시간이 멈추므로 그때 한 번 읽는다.</summary>
        private BuildContext CurrentBuild()
        {
            var state = _runner?.State;
            return new BuildContext
            {
                Catalog = _runner != null ? CatalogSource.Get() : null,
                Snapshot = _lastSnapshot,

                // 최신 계획이 아니라 마지막으로 게시된 계획을 준다. 강화 우선을 누르면 그 지정이
                // 계획 지문에 들어가 곧바로 다시 풀리는데, 그동안 "최신이 아니다"를 "계획이 없다"로
                // 읽으면 가방에 있는 아티팩트가 목록에서 사라지고 지정해 둔 것만 "가방에 없음"으로
                // 남는다. 누른 순간이 재계산과 겹치느냐에 따라 그랬다 말았다 한다.
                //
                // 이 창이 계획에서 읽는 것은 가방에 무엇이 있느냐인데, 지정을 바꾼다고 가방이
                // 바뀌지는 않는다. 그래서 최신성을 요구할 이유가 없다.
                Plan = state?.Latest,
                NoPlanReason = Blocked(state),
                Recommendations = _settings.Recommendations.Value,
            };
        }

        /// <summary>
        /// 지금 설정으로 푼다. 후보 추천을 끄면 가리는 것이 아니라 계산 자체를 건너뛴다 -
        /// 배치(정렬)는 손으로도 할 수 있는 일의 대행이지만 무엇을 집을지에 대한 조언은 판단을
        /// 빌려주는 것이라, 끄겠다고 한 사람에게는 답을 만들지도 않는 편이 정직하다.
        /// </summary>
        private PlanPreferences Preferences()
        {
            var preferences = _prefs.ToPreferences(_settings.Recommendations.Value);
            if (_charmValues != null) preferences.CharmValues = _charmValues;
            return preferences;
        }

        /// <summary>
        /// 화면을 만들고 최신 배치를 그린다. 만드는 것은 UI 가 준비된 뒤라야 되고, 씬이 바뀌면
        /// 화면도 함께 사라지므로 매 프레임 살아 있는지 확인해 다시 만든다.
        /// </summary>
        private bool DiagnosticNoticeShowing => Time.unscaledTime < _diagnosticNoticeUntil;

        /// <summary>화면이 없으면 짓고, 설정이 바뀌었으면 다시 짓는다. 지을 수 없으면 거짓.</summary>
        private bool EnsureHud()
        {
            // 자리·크기는 지을 때 한 번 정해진다. 설정 탭이나 설정 파일에서 바뀌었으면 지금 것을
            // 버리고 다시 짓는 것이, 살아 있는 화면을 부분부분 고치는 것보다 어긋날 여지가 없다.
            if (_hud.IsAlive && _builtLayout != _settings.Layout) _hud.Destroy();

            if (!_hud.TryCreate(
                    _settings.Corner.Value,
                    new Vector2(_settings.MarginX.Value, _settings.MarginY.Value),
                    _settings.Width.Value, _settings.Scale.Value))
            {
                // 런이 도는데도 못 붙었으면 무엇이 없어서인지 한 번은 남긴다. 조용히 안 뜨면
                // 게임 안에서는 확인할 길이 없다.
                if (_lastSnapshot?.Inventory != null && _hud.Blocker != _lastPanelBlocker)
                {
                    _lastPanelBlocker = _hud.Blocker;
                    Log.Warning("인게임 화면을 만들지 못했습니다 - " + _hud.Blocker);
                }
                return false;
            }

            if (_builtLayout != _settings.Layout)
            {
                _builtLayout = _settings.Layout;
                _appliedOpacity = -1f;

                // 접힌 화면은 안내 줄을 물고 있지 않다. 처음 뜰 때 잠깐 보여 주지 않으면
                // 무엇을 눌러야 하는지 알 길이 없다.
                Report(Guide());

                if (_hud.Origin != _lastPanelOrigin)
                {
                    _lastPanelOrigin = _hud.Origin;
                    Log.Info("인게임 화면 생성 - " + _hud.Origin);
                }
            }

            // 불투명도는 짓지 않고도 바뀐다(단축키·설정 탭·설정 파일). 값이 달라졌을 때만 건다.
            if (Mathf.Abs(_appliedOpacity - _settings.Opacity.Value) > 0.001f)
            {
                _appliedOpacity = _settings.Opacity.Value;
                _hud.SetOpacity(_appliedOpacity);
            }
            return true;
        }

        private void UpdateNativePanel()
        {
            if (AnsweringWindowOpen())
            {
                _hud.SetVisible(false);
                return;
            }
            // 숨겼거나 화면을 꺼도 F10 은 듣는다. 그 결과(제보 번호)와 숨김 안내만 잠깐 띄운다.
            if (!_settings.Panel.Value || _hidden)
            {
                var message = DiagnosticNoticeShowing ? _diagnosticNotice
                    : _hidden && Time.unscaledTime < _hideToastUntil ? Tr("패널을 숨겼습니다. {0} 로 다시 표시합니다.", Describe(_settings.HideKey))
                    : null;
                if (message != null && EnsureHud())
                {
                    _hud.SetVisible(true);
                    _hud.RenderNotice(message);
                }
                else _hud.SetVisible(false);
                return;
            }
            if (!EnsureHud()) return;
            _hud.SetVisible(true);

            PlanRunState state = null;
            if (_runner != null)
            {
                _runner.ReadState(_runState);
                state = _runState;
            }
            var blocked = Blocked(state);
            if (blocked != null)
            {
                _hud.RenderNotice(DiagnosticNoticeShowing ? _diagnosticNotice : blocked);
                return;
            }

            // 다시 푸는 동안에도 직전 계획을 그대로 둔다. 낡은 계획을 적용할 걱정은 없다 -
            // AutoPlacePolicy 가 배치 지문이 어긋나면 이미 자동 배치를 거절한다.
            var plan = state.Latest;
            var stale = !state.IsCurrent;

            // 조언은 배치 뒤에 붙는다. 그 사이에 조언 칸이 빈 것은 "없다" 가 아니라 "아직" 이다.
            // 실패한 조언은 다시 풀 때까지 Pending 으로 남으므로, 실패를 먼저 가른다.
            var adviceFailed = state.AdviceError != null;
            var adviceBusy = !adviceFailed && (state.AdviceBusy || plan.AdviceStatus == AdviceStatus.Pending);

            var mixerOpen = _settings.Recommendations.Value && GameReader.IsMixerOpen();
            var enchantOpen = _settings.Recommendations.Value && GameReader.IsEnchantOpen();
            AutoExpand(plan, mixerOpen, enchantOpen, adviceBusy || adviceFailed);

            var preview = PreviewName(plan);
            try
            {
                Render(plan, preview, state, mixerOpen, enchantOpen, stale, adviceBusy, adviceFailed);
            }
            catch (Exception ex)
            {
                // 유니티 쪽 예외는 Player.log 에만 쌓여 우리 로그가 조용하다. 매 프레임 도는
                // 자리라 같은 예외는 한 번만 남긴다.
                // 반쯤 그려진 화면이 굳지 않게 다음 프레임에 처음부터 다시 그리게 한다.
                _hud.Invalidate();

                RepeatingError("화면 그리기", "화면 그리기 실패 - ", ex, true);
            }
        }

        private void Render(
            Plan plan, string preview, PlanRunState state, bool mixerOpen, bool enchantOpen,
            bool stale, bool adviceBusy, bool adviceFailed)
        {
            _hudFrame.Snapshot = _lastSnapshot;
            _hudFrame.Plan = plan;
            _hudFrame.Catalog = CatalogSource.Get();
            _hudFrame.Prefs = _prefs;
            _hudFrame.Values = _charmValues ?? CharmValueSource.Book;
            _hudFrame.Notes = _extensionNotes;
            _hudFrame.Expanded = _expanded;
            _hudFrame.MixerOpen = mixerOpen;
            _hudFrame.EnchantOpen = enchantOpen;
            _hudFrame.Recommendations = _settings.Recommendations.Value;
            _hudFrame.MultiplayerAutoPlace = _settings.MultiplayerAutoPlace.Value;
            _hudFrame.QueryVerified = CatalogDump.QueryVerificationPassed();
            _hudFrame.RuntimeVerification = _simulationVerification;
            _hudFrame.RuntimeVerificationReason = _simulationReason;
            _hudFrame.UnexplainedFixedCells = _unexplainedFixedCells;
            _hudFrame.Hint = Hint(plan, preview, state);
            _hudFrame.HintIsPreview = preview != null;
            _hudFrame.DiagnosticNotice = DiagnosticNoticeShowing ? _diagnosticNotice : "";
            _hudFrame.PreviewKey = _previewKey;
            _hudFrame.Stale = stale;
            _hudFrame.AdviceBusy = adviceBusy;
            _hudFrame.AdviceFailed = adviceFailed;
            _hud.Render(_hudFrame);
        }

        /// <summary>보여 줄 계획이 없는 까닭. 계획이 있으면 null 이다. 화면과 빌드 창이 같은 말을 쓴다.</summary>
        private string Blocked(PlanRunState state)
        {
            // 런 밖이나 게임 오버 뒤에는 보여 줄 배치가 없다. 직전 런의 점수를 남겨 두면 거짓말이 된다.
            // "탐험"은 게임 자체가 쓰는 말이다.
            if (_lastSnapshot?.Inventory == null) return Tr("탐험 중이 아닙니다.");
            // 실행기가 아직 없으면 감출 낡은 계획도 없다. 그때는 데이터 준비·실패 안내가 나가야 한다.
            if (_panelAwaitingRefresh && state != null) return Tr("최신 게임 상태를 읽는 중입니다.");

            var error = state?.Error;
            if (error != null) return Tr("계산 실패 - {0}", error);
            return state?.Latest == null ? Waiting(state) : null;
        }

        /// <summary>
        /// 배치가 없을 때 무엇을 기다리는 중인지.
        ///
        /// 예전에는 전부 "계산 중"이라고 했는데, 풀 것이 없어서 답이 안 나온 경우까지 그렇게
        /// 말해서 영영 계산만 하는 것처럼 보였다. 탐험을 새로 시작해도 아티팩트를 하나 줍기
        /// 전까지는 풀 것이 없으므로 늘 그 상태다.
        /// </summary>
        private string Waiting(PlanRunState state)
        {
            if (state == null)
            {
                // 실패는 로그에만 남고 화면은 영영 "준비 중"이었다. 되살릴 키를 여기서 말한다.
                return CatalogDump.RefreshStatus == CatalogRefreshStatus.Failed
                    ? Tr("데이터 생성 실패 - {0} 로 다시 시도하세요(이유는 로그 파일 {1} 에 있습니다).", Describe(_settings.DumpKey), PluginHost.LogFile)
                    : Tr("데이터 준비 중");
            }

            switch (state.Blocker)
            {
                case PlanBlocker.NoCharms:
                    return Tr("가방에 아티팩트가 없습니다. 하나 주우면 배치를 계산합니다.");

                case PlanBlocker.UnknownItems:
                    return Tr("가방의 물건 중 아는 아티팩트가 없습니다. {0} 로 데이터를 다시 만들어 보세요.", Describe(_settings.DumpKey));

                case PlanBlocker.NoInventory:
                    return Tr("가방을 읽지 못했습니다.");

                default:
                    return Tr("계산 중");
            }
        }

        /// <summary>
        /// 지금 미리보고 있는 후보의 이름. 고른 것이 새 계획에서 사라졌으면 미리보기를 접는다 -
        /// 상자를 닫았는데 없는 후보의 격자를 계속 보여주면 그것이 지금 배치인 줄 알게 된다.
        /// </summary>
        private string PreviewName(Plan plan)
        {
            if (_previewKey.Length == 0) return null;

            foreach (var advice in plan.Offers)
            {
                if (advice.Key == _previewKey && advice.Preview != null) return advice.Candidate.Name;
            }

            _previewKey = "";
            return null;
        }

        /// <summary>
        /// 후보를 차례로 미리본다. 마지막 다음은 미리보기 없음이라, 한 키만으로 켜고 끌 수 있다.
        /// 자리를 번호가 아니라 후보의 열쇠로 기억하는 것은, 계획이 다시 풀려 순서가 달라져도
        /// 보고 있던 것을 계속 보고 있어야 하기 때문이다.
        /// </summary>
        private void CyclePreview()
        {
            var plan = CurrentPlan();
            var keys = new List<string>();
            if (plan != null)
            {
                for (var i = 0; i < plan.Offers.Count && i < NativeHud.OfferRows; i++)
                {
                    if (plan.Offers[i].Preview != null) keys.Add(plan.Offers[i].Key);
                }
            }

            if (keys.Count == 0)
            {
                _previewKey = "";
                Report(_settings.Recommendations.Value
                    ? Tr("미리볼 후보가 없습니다.")
                    : Tr("후보 추천이 꺼져 있습니다. {0} 에서 켤 수 있습니다.", Describe(_settings.SettingsKey)));
                return;
            }

            var index = keys.IndexOf(_previewKey);
            _previewKey = index + 1 < keys.Count ? keys[index + 1] : "";

            // 펼쳐 두지 않으면 격자가 보이지 않아 미리보기가 아무것도 바꾸지 않는 것처럼 보인다.
            if (_previewKey.Length > 0) _expanded = true;
        }

        /// <summary>
        /// 창을 열고 닫는다. 화면이 꺼져 있어도 열린다 - 다시 켜는 자리가 거기다.
        /// </summary>
        private void ToggleWindow(PlannerWindow window, Setting<Shortcut> key, string label)
        {
            try
            {
                window.Toggle(CloseHint(key));

                if (window.Blocker.Length > 0)
                {
                    var blocker = label + " - " + window.Blocker;
                    if (blocker == _lastWindowBlocker) return;

                    _lastWindowBlocker = blocker;
                    Log.Warning(label + "을 만들지 못했습니다 - " + window.Blocker);
                    return;
                }

                var origin = label + " - " + window.Origin;
                if (origin != _lastWindowOrigin)
                {
                    _lastWindowOrigin = origin;
                    Log.Info(label + " 생성 - " + window.Origin);
                }
            }
            catch (Exception ex)
            {
                // 창은 곁다리다. 여기서 터져도 표시와 자동 배치는 계속 돌아야 한다.
                Log.Error(label + " 실패: " + ex);
                QueueAutomaticDiagnostic(label, ex.ToString());
            }
        }

        private static string CloseHint(Setting<Shortcut> key) =>
            PadInput.InUse() ? Tr("B(취소)로 닫기") : Tr("{0} 또는 ESC 로 닫기", Describe(key));

        /// <summary>
        /// 패드로 창을 여닫는다. 어느 버튼이고 왜 그 버튼 하나뿐인지는 <see cref="PadShortcut"/>에
        /// 적혀 있다.
        ///
        /// <b>창 안은 이미 컨트롤러로 다룬다.</b> 우리 창이 게임의 컨트롤 스택에 올라가므로
        /// (<see cref="Ui.PlannerPanel"/>) 스틱으로 옮기고 A 로 누르는 것이 게임의 다른 창과
        /// 똑같다. 그래서 여기서 할 일은 "여는 길"을 하나 내주는 것뿐이다.
        /// </summary>
        private void HandlePadInput()
        {
            var action = _pad.Decide(
                _settings.PadWindow.Value,
                _window.IsOpen, _build.IsOpen, AnsweringWindowOpen());

            if (action == PadWindowAction.Open)
            {
                _window.ShowActions();
                ToggleWindow(_window, _settings.SettingsKey, "설정 창");
            }
            else if (action == PadWindowAction.CloseSettings) _window.Close();
            else if (action == PadWindowAction.CloseBuild) _build.Close();
        }

        /// <summary>
        /// 설정 창의 동작 탭이 내주는 버튼들. <b>패드에는 F 키가 없다</b> - 단축키로만 되던 일이
        /// 닿을 자리가 있어야 한다. 마우스가 있어야 뜻이 서는 이동 모드는 넣지 않고, 불투명도와
        /// 화면 숨기기는 일반 설정에 이미 줄이 있다. 접기·펼치기는 후보나 합성 창이 뜰 때 저절로 된다.
        /// </summary>
        private List<ActionRow> WindowActions() => new List<ActionRow>
        {
            new ActionRow { Label = Tr("자동 배치"), Key = _settings.AutoPlaceKey, Run = AutoPlace },
            new ActionRow { Label = Tr("다음 후보 미리보기"), Key = _settings.PreviewKey, Run = CyclePreview },
            new ActionRow { Label = Tr("패널 접기·펼치기"), Key = _settings.ExpandKey, Run = ToggleExpand },
            new ActionRow
            {
                Label = Tr("빌드 설정 창 열기"), Key = _settings.BuildKey,
                Run = () => ToggleWindow(_build, _settings.BuildKey, "빌드 창"),
            },
            new ActionRow { Label = Tr("아이템 데이터 다시 읽기"), Key = _settings.DumpKey, Run = StartDump },
            new ActionRow { Label = Tr("문제 진단 저장·전송"), Key = _settings.InventoryDumpKey, Run = DumpInventory },
        };

        private void ToggleExpand()
        {
            _expanded = !_expanded;

            // 접으면 안내 줄이 사라진다. 접는 순간만큼은 어떻게 되돌리는지 보여야 한다.
            Report(Guide());
        }

        /// <summary>
        /// 무엇을 집거나 합칠지 고르는 순간에는 격자와 후보를 다 봐야 한다. 후보나 합성 창이 나타나면
        /// 펼치고 닫히면 되돌린다. 그 사이에 직접 접거나 편 것은 상황이 바뀔 때까지 그대로 둔다.
        /// </summary>
        /// <summary>
        /// 후보가 뜨면 조언 칸을 펼친다. <b>아직 푸는 중인 것도 후보로 친다</b> - 배치가 먼저
        /// 게시되므로 창을 연 직후에는 조언이 비어 있는데, 그때 접혀 있으면 계산 중이라는 말도
        /// 함께 숨는다.
        /// </summary>
        private void AutoExpand(Plan plan, bool mixerOpen, bool enchantOpen, bool adviceUnsettled)
        {
            var coming = adviceUnsettled && _lastSnapshot != null && _lastSnapshot.Offers.Count > 0;
            var expanded = _adviceExpansion.Update(plan.Offers.Count > 0 || coming, mixerOpen, enchantOpen);
            if (expanded.HasValue) _expanded = expanded.Value;
        }

        /// <summary>
        /// 아래 한 줄. 누를 것이 없는 화면이라 무엇을 눌러야 하는지는 여기서만 알 수 있다.
        /// 자동 배치 결과도 잠깐 이 자리에 띄운다 - 로그에만 남기면 무음 실패가 된다.
        /// </summary>
        private string Hint(Plan plan, string preview, PlanRunState state)
        {
            // 참가자 세션의 적용은 걸음마다 서버 왕복을 기다려 수 초가 걸린다. 그동안 아무 말이
            // 없으면 인벤토리가 저 혼자 움직이는 것으로만 보인다.
            if (PlanApplier.InProgress) return PlanApplier.Progress;
            if (PlanApplier.RecoveryRequired) return PlanApplier.RecoveryMessage.ToString();

            // 이동 중에는 커서 좌표를 그대로 보여준다. 화면이 따라오지 않을 때 커서를 못 읽는
            // 것인지 자리가 안 먹는 것인지, 로그를 뒤지지 않고 화면에서 바로 갈린다.
            if (_moving)
            {
                var cursor = Cursor();
                return Tr("이동 중 - {0} 로 고정 · 우클릭/ESC 취소   커서 {1:0},{2:0}", Describe(_settings.MoveKey), cursor.x, cursor.y);
            }

            if (Time.unscaledTime < _autoPlaceShownUntil) return _autoPlaceResult;

            // 미리보기는 화면이 지금 무엇을 그리고 있는지를 바꾼다. 그 사실이 늘 보이지 않으면
            // 미리보기 격자를 지금 배치로 착각하게 된다.
            if (preview != null)
            {
                return Tr("미리보기 - {0} 을(를) 집었을 때   금색 테두리 = 달라지는 자리   {1} 로 다음 후보",
                    preview, Describe(_settings.PreviewKey));
            }

            // 접었을 때는 안내 줄도 접는다. 게임 화면을 가리지 않는 것이 접는 이유인데 안내가
            // 늘 붙어 있으면 줄어드는 것이 반뿐이다. 키를 누르면 잠깐 다시 뜬다.
            return _expanded ? Guide(state) : "";
        }

        private string _guide = "";
        private bool _guideExpanded;
        private bool _guideAutoPlace;
        private bool _guideOffers;
        private int _guideShortcuts = -1;
        private bool _guidePad;

        // 언어 형식(Core.Text.Language)이 아니라 코드로 든다. 이 클래스의 필드 형식은 판 대조보다 먼저, 클래스를
        // 올릴 때 풀린다 - 판이 섞여 Core 가 옛것이면 플러그인이 아예 뜨지 않아 FinishPreviousUpdate 가 돌지 못한다.
        private string _guideLanguage = "";

        private string Guide() => Guide(_runner?.State);

        /// <summary>
        /// 무엇을 누르면 되는지. 지금 할 수 있는 것만 적는다 - 멀티에서 자동 배치를, 후보가
        /// 없을 때 미리보기를 적어 두면 눌러도 아무 일이 없는 키를 알려주는 셈이 된다.
        ///
        /// <b>지은 것을 들고 있는다.</b> 이 줄은 그리는 쪽이 프레임마다 부르지만 내용이 바뀌는
        /// 것은 접거나 펴고, 자동 배치가 열리고 닫히고, 후보가 생기고 사라지고, 단축키나 화면
        /// 언어를 바꿀 때뿐이다. 짓는 값에 <c>KeyCode.ToString()</c>이 여덟 번 들어 있어 프레임마다 치를
        /// 값이 아니다 - 이 게임은 증분 GC 가 프레임당 3ms 를 가져간다.
        /// </summary>
        private string Guide(PlanRunState state)
        {
            // 화면이 그리는 계획을 그대로 본다. 낡았을 때도 후보 목록과 미리보기는 살아 있다.
            var plan = state?.Latest;
            var offers = plan != null && plan.Offers.Count > 0;
            var autoPlace = AutoPlaceAllowedCached(state);
            var shortcuts = _settings.ShortcutRevision;
            var pad = _settings.PadWindow.Value && PadInput.InUse();

            var language = Localization.Code(Localization.Current);

            if (_guideExpanded == _expanded && _guideAutoPlace == autoPlace &&
                _guideOffers == offers && _guideShortcuts == shortcuts && _guidePad == pad &&
                _guideLanguage == language)
                return _guide;

            _guideExpanded = _expanded;
            _guideAutoPlace = autoPlace;
            _guideOffers = offers;
            _guideShortcuts = shortcuts;
            _guidePad = pad;
            _guideLanguage = language;

            // 패드로 놀고 있으면 키 이름 여덟 개는 읽어 줘야 소용이 없다. 닿을 수 있는 길
            // 하나만 적는다 - 그 창 안에 나머지가 전부 있다.
            if (pad)
            {
                _guide = Tr("가방·상자 창을 열고 View(뒤로) 버튼으로 세피 플래너 창");
                return _guide;
            }

            var expandKey = Describe(_settings.ExpandKey);
            var text = _expanded ? Tr("{0} 접기", expandKey) : Tr("{0} 펼치기", expandKey);
            if (autoPlace) text += "   " + Tr("{0} 자동 배치", Describe(_settings.AutoPlaceKey));
            if (offers) text += "   " + Tr("{0} 후보 미리보기", Describe(_settings.PreviewKey));

            _guide = text +
                     "   " + Tr("{0} 빌드", Describe(_settings.BuildKey)) +
                     "   " + Tr("{0} 불투명도", Describe(_settings.OpacityKey)) +
                     "   " + Tr("{0} 이동", Describe(_settings.MoveKey)) +
                     "   " + Tr("{0} 숨기기", Describe(_settings.HideKey)) +
                     "   " + Tr("{0} 설정", Describe(_settings.SettingsKey));
            return _guide;
        }

        private bool AutoPlaceAllowedCached(PlanRunState state)
        {
            var latest = state?.Latest;
            var error = state?.Error;
            var requested = state?.RequestedGeneration ?? -1;
            var published = state?.PublishedGeneration ?? -1;
            var multiplayer = _settings.MultiplayerAutoPlace.Value;
            var inProgress = PlanApplier.InProgress;
            var recovery = PlanApplier.RecoveryRequired;
            var queryVerified = CatalogDump.QueryVerificationPassed();
            var netServer = NetworkServer.active;
            var netClient = NetworkClient.active;
            var downed = LocalPlayerDowned();
            var holding = GameReader.HoldingPickedItem();
            if (_cachedAutoPlacePoll == _pollRevision &&
                ReferenceEquals(_cachedAutoPlaceSnapshot, _lastSnapshot) &&
                ReferenceEquals(_cachedAutoPlaceLatest, latest) &&
                _cachedAutoPlaceError == error &&
                _cachedAutoPlaceRequested == requested &&
                _cachedAutoPlacePublished == published &&
                _cachedAutoPlaceMultiplayer == multiplayer &&
                _cachedAutoPlaceInProgress == inProgress &&
                _cachedAutoPlaceRecovery == recovery &&
                _cachedAutoPlacePreview == _previewKey &&
                _cachedAutoPlaceFingerprint == _currentPlacementFingerprint &&
                _cachedAutoPlaceCatalogGen == _currentCatalogGeneration &&
                _cachedAutoPlaceVerification == _simulationVerification &&
                _cachedAutoPlaceQueryVerified == queryVerified &&
                _cachedAutoPlaceNetServer == netServer &&
                _cachedAutoPlaceNetClient == netClient &&
                _cachedAutoPlaceDowned == downed &&
                _cachedAutoPlaceHolding == holding)
                return _cachedAutoPlaceAllowed;

            _cachedAutoPlacePoll = _pollRevision;
            _cachedAutoPlaceSnapshot = _lastSnapshot;
            _cachedAutoPlaceLatest = latest;
            _cachedAutoPlaceError = error;
            _cachedAutoPlaceRequested = requested;
            _cachedAutoPlacePublished = published;
            _cachedAutoPlaceMultiplayer = multiplayer;
            _cachedAutoPlaceInProgress = inProgress;
            _cachedAutoPlaceRecovery = recovery;
            _cachedAutoPlacePreview = _previewKey;
            _cachedAutoPlaceFingerprint = _currentPlacementFingerprint;
            _cachedAutoPlaceCatalogGen = _currentCatalogGeneration;
            _cachedAutoPlaceVerification = _simulationVerification;
            _cachedAutoPlaceQueryVerified = queryVerified;
            _cachedAutoPlaceNetServer = netServer;
            _cachedAutoPlaceNetClient = netClient;
            _cachedAutoPlaceDowned = downed;
            _cachedAutoPlaceHolding = holding;
            _cachedAutoPlaceAllowed = AutoPlaceAvailability(
                _lastSnapshot, state, _currentPlacementFingerprint, _currentCatalogGeneration).Allowed;
            return _cachedAutoPlaceAllowed;
        }

        /// <summary>
        /// 화면을 통째로 숨긴다. 계산은 그대로 돌려 둔다 - 다시 켰을 때 "계산 중"부터 보는
        /// 대신 곧바로 최신 배치가 뜬다. 아예 쓰지 않을 것이면 설정에서 끄는 쪽이 맞다.
        /// </summary>
        private void ToggleHidden()
        {
            _hidden = !_hidden;
            if (_hidden)
            {
                CancelMove(silent: true);
                _hideToastUntil = Time.unscaledTime + 2.5f;
                Log.Info($"인게임 화면을 숨겼습니다. {Describe(_settings.HideKey)} 로 다시 보입니다.");
                return;
            }

            _hideToastUntil = 0f;
            Report(Guide());
        }

        private static string Describe(Setting<Shortcut> entry) =>
            PluginSettings.Describe(entry.Value);

        /// <summary>
        /// 제안된 배치를 게임에 적용한다. 화면이 마우스를 받지 않으므로 버튼이 아니라 단축키다.
        /// 멀티 잠금과 사전 검증은 <see cref="PlanApplier"/>가 한다.
        ///
        /// 참가자로 접속한 세션에서는 걸음마다 서버 왕복을 기다리므로 여러 프레임에 걸친다.
        /// 그래서 적용기는 코루틴이고 결과는 끝난 뒤에 돌아온다.
        /// </summary>
        private void AutoPlace()
        {
            try
            {
                if (PlanApplier.InProgress)
                {
                    Report(Tr("자동 배치가 아직 진행 중입니다."));
                    _nextPoll = 0;
                    return;
                }

                if (_previewKey.Length > 0)
                {
                    _previewKey = "";
                    Report(Tr("현재 가방의 배치로 돌아왔습니다. 배치를 확인한 뒤 {0} 를 다시 누르세요.",
                        Describe(_settings.AutoPlaceKey)));
                    return;
                }

                var snapshot = GameReader.Read(_settings.OfferRadius.Value, _settings.Recommendations.Value);
                VerifySimulation(GameReader.CheckSimulation());
                FeedNativePanel(snapshot);

                var state = _runner?.State;
                var generation = CatalogDump.ActiveGeneration;

                // 바로 위 FeedNativePanel 이 이 스냅샷을 제출했으므로 지문은 이미 손에 있다.
                // 실행기가 없어 갱신되지 않았으면 state 도 null 이라 아래에서 거절된다.
                var decision = AutoPlaceAvailability(
                    snapshot, state, _currentPlacementFingerprint, generation);
                if (!decision.Allowed)
                {
                    Report(decision.Reason);
                    _nextPoll = 0;
                    return;
                }

                var plan = state.Latest;
                StartCoroutine(PlanApplier.Apply(
                    plan.CreateApplyCommand(), _settings.MultiplayerAutoPlace.Value, Describe(_settings.SettingsKey),
                    (result, settled) => AutoPlaceFinished(result, settled ? plan : null),
                    detail => QueueAutomaticDiagnostic("자동 배치 적용", detail)));
            }
            catch (Exception ex)
            {
                Log.Error("자동 배치 실패: " + ex);
                QueueAutomaticDiagnostic("자동 배치 실패: ", ex.ToString());
                Report(Tr("자동 배치 중 오류가 났습니다. 로그 파일({0})을 확인하세요.", PluginHost.LogFile));
                _nextPoll = 0;
            }
        }

        /// <param name="applied">
        /// 계획대로 다 놓였으면 그 계획. 실행기가 그것으로 다음 재계산을 건너뛴다 - 자동 배치
        /// 직후의 재계산은 답을 이미 아는 문제를 다시 푸는 일이고, 회전이 바뀐 탓에 빔 캐시도
        /// 못 써서 세션에서 가장 비싸다.
        /// </param>
        private void AutoPlaceFinished(Phrase result, Plan applied)
        {
            Log.Info(result.Korean);
            if (applied != null) _runner?.MarkApplied(applied);

            // 자동 배치 결과는 다른 안내보다 오래 띄운다. 실패하면 "손으로 정리한 뒤 다시
            // 시도하세요" 같은 긴 문장이 오는데, 전투 중이면 여섯 초로는 읽다 만다.
            // 이 길이는 재어 본 값이 아니라 읽는 데 걸릴 시간을 어림한 것이다.
            Report(result.ToString(), AutoPlaceNoticeSeconds);

            // 적용 결과가 화면에 바로 보이도록 다음 폴링을 기다리지 않는다.
            _nextPoll = 0;
        }

        /// <summary>가방에서 고른 아티팩트의 강화칸 우선을 한 단계 옮긴다. 빌드 창의 좌·우클릭과 같은 규칙이다.</summary>
        private void StepSelectedPin(int direction)
        {
            var entityId = GameReader.SelectedCharm();
            if (entityId == 0)
            {
                Report(Tr("가방을 열고 아티팩트에 커서를 올리거나 선택한 뒤 누르세요."));
                return;
            }

            _prefs.StepPin(entityId, direction);
            var definition = _runner != null ? CatalogSource.Get()?.Charm(entityId) : null;
            var artifact = Tr("아티팩트");
            var name = definition != null ? Naming.Of(definition.Names, definition.Id, artifact) : artifact;
            var level = _prefs.PinLevel(entityId);
            var weight = PlanPreferences.WeightOf(level).ToString("0.##");
            Report(level > 0 ? Tr("{0}: 강화칸 우선 {1}단계({2}배)", name, level, weight)
                : level < 0 ? Tr("{0}: 강화칸 양보 {1}단계({2}배)", name, -level, weight)
                : Tr("{0}: 강화칸 우선·양보 해제", name));
        }

        private Plan CurrentPlan()
        {
            var state = _runner?.State;
            return state != null && state.IsCurrent ? state.Latest : null;
        }

        private AutoPlaceDecision AutoPlaceAvailability(
            GameSnapshot snapshot, PlanRunState state,
            string placementFingerprint, string catalogGeneration) =>
            AutoPlacePolicy.Evaluate(new AutoPlaceContext
            {
                Runner = state,
                CatalogVerified = CatalogDump.QueryVerificationPassed(),
                CatalogGeneration = catalogGeneration,
                RuntimeVerification = _simulationVerification,
                RuntimeVerificationReason = _simulationReason,
                CurrentPlacementFingerprint = placementFingerprint,
                IsMultiplayer = snapshot != null && snapshot.IsMultiplayer,
                AllowMultiplayer = _settings.MultiplayerAutoPlace.Value,
                SettingsKey = Describe(_settings.SettingsKey),
                SessionActive = NetworkServer.active || NetworkClient.active,
                WritesLandImmediately = NetworkServer.active,
                Applying = PlanApplier.InProgress,
                RecoveryRequired = PlanApplier.RecoveryRequired,
                Previewing = _previewKey.Length > 0,
                Downed = LocalPlayerDowned(),
                HoldingItem = GameReader.HoldingPickedItem(),
            });

        /// <summary>
        /// 안내 줄이 프레임마다 부르므로 <see cref="GameReader.FindLocalPlayer"/> 의 씬 훑기 폴백(4ms 대)을 타지 않는다.
        /// 접속 초기화 중이라 아바타를 못 찾으면 쓰러지지 않은 것으로 본다 - 실제 적용은
        /// <see cref="PlanApplier"/> 가 찾은 아바타의 사망을 다시 본다.
        /// </summary>
        private static bool LocalPlayerDowned()
        {
            var identity = NetworkClient.localPlayer;
            var avatar = identity != null ? identity.GetComponent<PlayerAvatar>() : null;
            return avatar != null && avatar.IsDead;
        }

        /// <summary>커서 위치. 1.1 이상은 새 InputSystem 만 사용하므로 마우스가 없을 때는 영점을 돌려준다.</summary>
        private static Vector2 Cursor()
        {
            var mouse = UnityEngine.InputSystem.Mouse.current;
            return mouse != null ? mouse.position.ReadValue() : Vector2.zero;
        }

        /// <summary>오른쪽 버튼이 이 프레임에 눌렸는가. 커서와 같은 길로 읽는다.</summary>
        private static bool RightClicked()
        {
            var mouse = UnityEngine.InputSystem.Mouse.current;
            return mouse != null && mouse.rightButton.wasPressedThisFrame;
        }

        /// <summary>
        /// 화면을 커서로 옮긴다. 끌어서 옮기려면 마우스를 받아야 하는데 그러면 게임 조작을
        /// 가로채게 되므로, 잡고 놓는 것만 단축키로 하고 그 사이에는 커서 위치를 읽기만 한다.
        /// </summary>
        private void ToggleMove()
        {
            // 숨긴 패널은 보이지 않을 뿐 살아 있다. 그대로 이동에 들어가면 보이지 않는 패널을 끌면서 일시정지 창까지 막는다.
            if (!_hud.IsAlive || _hidden) return;

            SetMoving(!_moving);
            if (_moving)
            {
                _moveSavedMargin = _hud.Margin;
                _hud.BeginDrag(Cursor());
                Log.Info($"이동 모드 시작 - 커서 {Cursor()}");
                return;
            }

            var margin = _hud.Margin;
            _settings.SavePanelMargin(margin.x, margin.y);

            // 화면은 이미 그 자리에 가 있다. 여백이 바뀌었다고 다시 짓게 두면 같은 자리에
            // 같은 것을 짓느라 한 프레임 깜빡일 뿐이다.
            _builtLayout = _settings.Layout;
            Report(Tr("자리를 기억했습니다."));

            // 커서가 움직이지 않으면 화면도 제자리에 선다. 그때 무엇이 잘못인지는 좌표를 봐야 안다.
            Log.Info($"이동 모드 끝 - 커서 {Cursor()} 여백 {margin}");
        }

        private void SetMoving(bool moving)
        {
            _moving = moving;
            MovePauseGuard.SetMoving(moving);
        }

        private void CancelMove(bool silent)
        {
            if (!_moving) return;
            SetMoving(false);
            _hud.SetMargin(_moveSavedMargin);
            if (!silent) Report(Tr("이동을 취소했습니다."));
            Log.Info($"이동 모드 취소 - 여백 {_moveSavedMargin}");
        }

        private const float NoticeSeconds = 6f;
        private const float AutoPlaceNoticeSeconds = 12f;

        private void Report(string message, float seconds = NoticeSeconds)
        {
            _autoPlaceResult = message;
            _autoPlaceShownUntil = Time.unscaledTime + seconds;
        }

        private void OnDestroy()
        {
            FrameCost.PlanStats = null;
            SafeCleanup(() => _runner?.Dispose());
            SafeCleanup(StopDiagnostics);
            SafeCleanup(() => Log.Written -= CaptureOwnLog);
            SafeCleanup(() => Application.logMessageReceivedThreaded -= CaptureGameLog);
            SafeCleanup(() =>
            {
                if (LocalizationManager.Instance != null)
                    LocalizationManager.Instance.OnLanguageChanged -= GameLanguageChanged;
            });
            SafeCleanup(() => HorayModAPI.OnStartSessionClientside -= StartSession);
            SafeCleanup(() => HorayModAPI.OnAllDatabasesReady -= DatabasesReady);
            SafeCleanup(Unpatch);
            MovePauseGuard.SetMoving(false);
            SafeCleanup(() =>
            {
                if (_moving && _settings != null && _hud.IsAlive)
                {
                    var margin = _hud.Margin;
                    _settings.SavePanelMargin(margin.x, margin.y);
                }
            });
            SafeCleanup(() => _hud.Destroy());
            SafeCleanup(() => _window?.Destroy());
            SafeCleanup(() => _build?.Destroy());
            SafeCleanup(GrowthProgressWatch.Clear);
            SafeCleanup(NetworkRegistry.ClearAll);
        }

        private static void SafeCleanup(Action step)
        {
            try { step(); }
            catch (Exception ex) { Log.Warning("종료 정리 중 오류: " + ex.Message); }
        }

        /// <summary>
        /// 우리가 건 패치만 푼다. BepInEx 의 HarmonyX 와 게임에 든 Lib.Harmony 2.4.3 이 함께 가진 멤버로만 한다 -
        /// <c>UnpatchSelf</c> 는 HarmonyX 에만 있고, 창작마당 판이라도 BepInEx 가 깔린 게임에서는 HarmonyX 가 대신 실린다.
        /// </summary>
        private void Unpatch()
        {
            if (_harmony == null) return;
            foreach (var method in new List<System.Reflection.MethodBase>(_harmony.GetPatchedMethods()))
                _harmony.Unpatch(method, HarmonyPatchType.All, _harmony.Id);
        }
    }
}
