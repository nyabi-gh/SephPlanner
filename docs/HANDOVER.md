# 인계

직전 세션이 무엇을 했고 다음에 무엇을 할지. **[현재 상태](STATUS.md)가 정본이고 이 문서는 그날의 길잡이다.**
둘이 어긋나면 STATUS 를 믿는다. 세션마다 이 파일을 통째로 덮어쓴다 - 날짜별로 쌓지 않고, 제보별 조사 경위도
여기 남기지 않는다(결론은 해당 문서에, 경위는 커밋 메시지에).

## 2026-11-29 - v0.6.8 종합 개선 (보안·성능·동시성·UI/UX·문서)

0.6.7 이 창작마당에 게시된 상태를 유지하고 0.6.8 개발 사이클을 열어 종합 분석의 P0·P1 항목을 일괄 반영했다.

- **진단 서버·보안:** ZIP 헤더 길이 검증 및 64 KB 초기 버퍼 상한, `report.json` 128 KB 개별 제한, 스트리밍 해시 검증과 관리자 경로 속도 제한 및 스트림 다운로드, 메모 요약 캐시, 로그 마스킹 락 분리·타임아웃 폴백·JSON/쿼리 토큰 마스킹 확장.
- **코어 성능·동시성·정확성:** `OfferAdvisor.Clone` 보호 활성화 캐싱, `TabletSimulator.RunInto` 고정 석판 분리 오버로드, `Describe` 이중 `ScoreOf` 제거, `HungarianAssignment` ThreadStatic 버퍼 및 NaN 방어, `PlacementQuality` 양자화 추이성 및 빔 정렬 결정론, `Localization.Scope` 비동기 격리, `Parallel.For` 취소 및 예외 평탄화, `PlanExtensions` 방어 복사 및 노트 상한, `ApplyPlanRoutine` 중복 문구 제거 및 `ApplyPlanValidator` 불변성 검사.
- **플러그인·UI/UX·접근성:** `OnDestroy` null 가드, `StopDiagnostics` 비동기 해제 분리, 1.1 비호환 Legacy Input 제거, `UpdateNativePanel`·`Guide`·`UpdateHover` 프레임당 할당 제거, 진단 알림의 HUD 점유 해소, `NativeHud` 자동 재클램프·축소·빈 상태 줄바꿈, 게임패드 X 버튼 역순 조작 및 포커스 복구·빠른 동작 확장, WCAG AA 4.5:1 대비 상향 및 비색상 기호 병기, 다국어 고정 폭 잘림 해소.
- **CI·문서:** `.gitignore` 에 `uploadticket.json` 추가, CI 버전 검증·`Plugin.Net` 포맷·캐시·동시성 제어 추가, Release `PathMap`/`DebugType none`, 0.6.7 전환 이후 낡은 문서와 `audit-effects.py` 현행화.

## 다음 세션

1. **진단 서버 재배포**(사용자). 배포 템플릿이 있는 환경에서 `scripts/package-diagnostics.ps1` 을 실행해 0.6.8 보안 패치(ZIP 헤더 상한, `report.json` 128 KB 제한, 관리자 경로 속도 제한)를 서버에 반영한다.
2. **0.6.8 실기 확인 및 창작마당 배포**(사용자). HUD 알림·해상도 클램프·게임패드 X 버튼·접근성 대비·다국어 폭을 게임에서 확인한 뒤 `v0.6.8` 태그와 `make-release.ps1` 으로 창작마당에 올린다. GitHub 릴리스는 만들지 않는다.
3. **남은 중기 과제:** `PlacementSolver`·`Plugin` 분해, Core 4방향 순환 의존성 해소, 검토 4-3(고정 아티팩트 앵커 인덱스), `DataTool` `MetadataLoadContext` 전환, `STATUS.md` 미검증 항목 소화.

**문서를 새로 만들기 전에** STATUS 의 문서 지도에 들어갈 자리가 있는지 먼저 본다. 날짜가 붙은 보고서 파일은
만들지 않는다.
