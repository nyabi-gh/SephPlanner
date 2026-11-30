#Requires -Version 7
# 아래 ZipFile 은 5.1 에서는 어셈블리를 따로 불러와야 쓸 수 있다.
$ErrorActionPreference = "Stop"
# 한국어 로캘의 pwsh 는 위치 밑줄 끝에 "에서" 를 붙이는데 기본 오류 보기(ConciseView)가 그 두 글자까지 밑줄 길이로
# 세어 줄 끝을 넘기면 아무것도 찍지 않고 종료 코드 1 로 끝난다. 실패 이유를 직접 쓴다.
trap { [Console]::Error.WriteLine("$($_.Exception.Message)`n$($_.InvocationInfo.PositionMessage)"); exit 1 }
$projectRoot = Split-Path $PSScriptRoot -Parent
$diagnosticsProject = Join-Path $projectRoot "src/SephPlanner.Diagnostics/SephPlanner.Diagnostics.csproj"
$dirty = (& git -C $projectRoot status --porcelain)
if ($LASTEXITCODE -eq 0 -and $dirty) {
    Write-Warning "작업 트리에 커밋되지 않은 변경이 있습니다. 배포 묶음에 반영되는 내용을 확인하세요."
}
$commit = (& git -C $projectRoot rev-parse HEAD)
if ($LASTEXITCODE -ne 0) { $commit = "unknown" }
$bundle = Join-Path $projectRoot ("artifacts/diagnostics-" + (Get-Date -Format "yyyyMMdd-HHmmss"))
New-Item -ItemType Directory -Path $bundle -ErrorAction Stop | Out-Null
& dotnet restore $diagnosticsProject --locked-mode
if ($LASTEXITCODE -ne 0) { throw "진단 서버 패키지 복원 실패" }
& dotnet publish $diagnosticsProject -c Release --no-restore -p:UseAppHost=false -o (Join-Path $bundle "publish")
if ($LASTEXITCODE -ne 0) { throw "진단 서버 게시 빌드 실패" }
$templates = Join-Path $projectRoot "deploy/diagnostics"
if (-not (Test-Path -LiteralPath $templates)) {
    throw "배포 템플릿이 없다: $templates. 서버 주소가 적혀 있어 저장소에 넣지 않으므로 배포 담당자 사본에서 가져온다."
}
foreach ($name in @("Dockerfile", ".dockerignore", "compose.yaml", "sephplanner.caddy", "sephplanner.service", "README.md")) {
    Copy-Item -LiteralPath (Join-Path $templates $name) -Destination $bundle
}
$meta = "commit=$commit`nbuiltUtc=$((Get-Date).ToUniversalTime().ToString('O'))`n"
[System.IO.File]::WriteAllText((Join-Path $bundle "build-info.txt"), $meta, (New-Object System.Text.UTF8Encoding($false)))
$archive = $bundle + ".zip"
# Compress-Archive 의 와일드카드는 macOS·Linux 에서 점으로 시작하는 파일을 말없이 빼므로 .dockerignore 가 빠진다.
[System.IO.Compression.ZipFile]::CreateFromDirectory($bundle, $archive)
Write-Host "진단 서버 배포 준비 파일: $archive"
Get-FileHash -LiteralPath $archive -Algorithm SHA256
