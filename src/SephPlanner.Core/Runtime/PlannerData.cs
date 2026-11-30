using System;
using System.IO;
using System.Runtime.InteropServices;

namespace SephPlanner.Core.Runtime
{
    /// <summary>
    /// 플러그인과 진단 도구가 공유하는 로컬 데이터 파일 이름과 버전.
    /// </summary>
    public static class PlannerData
    {
        public const string TabletDbFile = "tablets.json";
        public const string CharmDbFile = "charms.json";
        public const string ComboDbFile = "combos.json";
        public const string VerificationReportFile = "query-verification.txt";
        public const string VerificationStatusFile = "query-verification.json";
        public const string CatalogVersionFile = "catalog-version.txt";
        public const string StatMeasurementFile = "stat-measure.json";
        public const string CatalogGenerationsDirectory = "catalog-generations";
        public const string CatalogManifestFile = "manifest.txt";
        public const string ActiveCatalogFile = "active-catalog.txt";
        public const string CatalogRefreshStateFile = "catalog-refresh-state.txt";

        public static readonly string[] RequiredCatalogFiles =
        {
            TabletDbFile,
            CharmDbFile,
            ComboDbFile,
            StatMeasurementFile,
            VerificationReportFile,
            VerificationStatusFile,
            CatalogVersionFile,
        };

        /// <summary>
        /// 덤프에 담기는 내용이 늘어날 때 올린다. 덤프는 첫 실행에 한 번만 만들어지므로, 이 번호가
        /// 없으면 예전 덤프를 가진 사람은 새 항목이 영영 빈 채로 남는다.
        /// v2: 아티팩트 효과 설명을 함께 담는다.
        /// v3: 조화의 수정 계열의 레벨별 배수와, 콤보 가중치를 재기 위한 능력치 표를 담는다.
        /// v4: 아티팩트가 레벨마다 주는 값어치를 잰 표를 담는다. 없으면 점수가 레어도 어림값으로
        ///     물러서므로, 예전 덤프를 가진 사람에게는 이 항목이 반드시 새로 만들어져야 한다.
        /// v5: 게임이 매겨 둔 원가와 사파이어 해금가를 담는다. 능력치로 잴 수 없는 아티팩트의
        ///     값어치를 가늠할 후보라, 쓸 만한지 재려면 먼저 덤프에 있어야 한다.
        /// v6: 자동 배치가 질의 검증 결과를 확인할 수 있는 상태 파일을 담는다.
        /// v7: 데이터와 검증 결과를 generation 묶음으로 원자적으로 게시한다.
        /// v8: 자리에 따라 하는 일이 달라지는 아티팩트들(북향의 침, 거대한 망원경, 헌신의 휘장,
        ///     캘세더니 열쇠)의 판정에 필요한 항목을 담는다. 없으면 그 넷은 평범한 아티팩트로만
        ///     평가되어 아무 자리에나 놓인다.
        /// v9: 값어치 표의 환산 누락 여부와 미환산 능력치를 담는다.
        /// v10: 가중치가 패널티를 키우지 않도록 능력치 이득과 손해를 따로 담는다.
        /// v11: 방향에 따라 마법을 강화하는 효과의 위치와 레벨별 회복 속도를 담는다.
        /// v12: 게임 공통 콤보 데이터의 특수 발동 단계를 포함한다.
        /// v13: 방향별 마법 지원 종류·비용 표와 실제 공격 가능한 마법의 판정을 담는다.
        /// v14: 수량·행별 능력치와 종이의 일치 조건을 담는다.
        /// v15: 능력치별 원본·환산 근거와 마법 치명타 적용 여부를 담는다.
        /// v22: 능력치 표 없이 아티팩트 코드가 올려 주는 능력치를 함께 담는다. 없으면 그쪽
        ///      아티팩트들이 레어도 어림값으로만 평가된다.
        /// v23: 소환 행성의 레벨별 피해량을 담는다. 거대 망원경의 거대화 크기를 이 표의 비율로
        ///      재며, 없으면 예전처럼 레벨 한 칸이라는 어림값으로 물러선다.
        /// v24: 합성 재료에서 제외할 석판의 버리기 금지 속성을 담는다.
        /// v25: 아이템 이름을 게임의 표시 이름으로 다시 수집한다.
        /// v26: 콤보 발동 단계에서 게임이 읽지 않는 구형 <c>setStatus</c> 단계를 뺀다. 그 단계(대부분
        ///      3·5, 신비 3·5·6)에도 문턱 가치가 붙고 있었다.
        /// v27: 게임 1.1.0 나침반의 부모 칸(<c>parentOffsets</c>)을 담는다. 1.1.0 에서는 이 판부터 카탈로그가
        ///      지어진다.
        /// v28: 마법 치명타 적용을 볼트에서 소환을 뺀 공격 마법 전부로 넓힌다.
        /// v29: 처치 수로 자라는 버려진 금반지(<c>Charm_SweepRange</c>)의 성장 목표와 보상을 담는다.
        /// </summary>
        public const int CatalogVersion = 29;

        /// <summary>플러그인이 생성하고 진단 도구가 읽는 데이터 위치.</summary>
        public static string DataDirectory => Path.Combine(
            DataRoot(RuntimeInformation.IsOSPlatform(OSPlatform.OSX), Environment.GetEnvironmentVariable("XDG_DATA_HOME"),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)),
            "SephPlanner");

        /// <summary>
        /// 게임의 Mono 는 macOS 에서도 <c>LocalApplicationData</c> 를 리눅스처럼 <c>$XDG_DATA_HOME</c>(없으면 <c>~/.local/share</c>)로
        /// 주고, .NET 은 <c>~/Library/Application Support</c> 를 준다(2026-11-30, 게임 1.1.4 의 libmonobdwgc 로 확인). 플러그인(Mono)과
        /// DataTool(.NET)이 같은 폴더를 보도록 macOS 에서는 Mono 의 규칙을 그대로 짓는다. 이미 자료가 그쪽에 있다.
        /// </summary>
        internal static string DataRoot(bool macOS, string? xdgDataHome, string home, string localApplicationData)
        {
            if (!macOS) return localApplicationData;
            return string.IsNullOrEmpty(xdgDataHome) ? Path.Combine(home, ".local", "share") : xdgDataHome!;
        }

        public static string? ActiveDataFile(string fileName) => ActiveDataFile(fileName, DataDirectory);

        public static string? ActiveDataFile(string fileName, string dataDirectory)
        {
            if (!IsCatalogFile(fileName) ||
                !CatalogBundleStore.TryGetActive(dataDirectory, null, null, out var info, out _))
                return null;
            return Path.Combine(info.Directory, fileName);
        }

        public static bool IsCatalogFile(string fileName)
        {
            foreach (var required in RequiredCatalogFiles)
            {
                if (string.Equals(required, fileName, StringComparison.Ordinal)) return true;
            }
            return false;
        }
    }
}
