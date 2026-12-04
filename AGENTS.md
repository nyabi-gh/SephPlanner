# 프로젝트 지침

- **기본 원칙**: 증상 우회·임시 땜질 없이 근본 원인을 해결한다. 주석은 코드만으로 알 수 없는 의도·제약에만 최소한으로 단다. 커밋 메시지와 PR 본문에 Git 트레일러(`Co-authored-by`, `Signed-off-by` 등)를 넣지 않는다.
- **짐작하지 말고 확인**: 게임 규칙은 게임 어셈블리(`Sephiria_Data/Managed/Assembly-CSharp.dll` 또는 `Sephiria.app/Contents/Resources/Data/Managed/Assembly-CSharp.dll`)를 `ilspycmd`로 디컴파일해 확인한다(없으면 `dotnet tool install --global ilspycmd`). 성능·품질 개선은 실측으로 검증하고, 잴 수 없는 수치는 추정치라고 코드에 적는다.
- **언어와 제품명**: 문서·코드 주석·로그·진단·예외 메시지는 한국어로 쓴다. 한국어 플레이어 노출 텍스트에서 제품명은 **세피 플래너**다(`배치 도우미`·`도우미` 금지). 화면 문구는 한국어 원문을 `Tr("…")`로 감싸고 `src/SephPlanner.Core/Text/Strings.*.cs`에 영·일·간체·번체 번역을 둔다(누락 시 `LocalizationTests` 실패). 화면과 로그·진단에 함께 쓰는 문장은 `Phrase`(화면 `ToString()`, 로그 `.Korean`)로 짓는다. README는 번역본(`README.*.md`)을 두고 다른 문서는 한국어로만 쓴다. 커밋 메시지와 PR 글은 영어로 쓴다. 세부 번역 규칙은 `docs/DEVELOPMENT.md`를 따른다.
- **커밋 전 `scripts/check.ps1` 실행**: 플러그인(`src/SephPlanner.Plugin`, 창작마당 판)은 게임 어셈블리가 필요해 CI가 빌드하지 못한다. `check.ps1`이 CI 검사에 플러그인 빌드를 더해 검증한다.
- **변경 기록 형식**: `docs/CHANGELOG.md`에 `### Added` / `### Changed` / `### Fixed`(필요 시 `### Contributors`) 목록으로 플레이어에게 달라진 점을 평이한 한두 문장으로 쓴다. 구현 세부, 벤치마크 수치, 항목별 굵게 쓰기는 넣지 않는다. `scripts/make-release.ps1`이 이 절을 창작마당 변경 사항 글로 그대로 뽑으므로 따로 쓰지 않는다.
- **모호하면 묻기**: 코드·게임 어셈블리·git 이력으로 확인할 수 있는 것은 먼저 확인하고, 요구 사항 해석에 따라 결과가 갈릴 때만 사용자에게 묻는다. 결과를 바꾸지 않는 사소한 선택은 직접 정하고 알린다.
