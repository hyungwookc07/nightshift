# teamradio56 업데이트 스크립트 — 우클릭 → "PowerShell에서 실행"
#
# 하는 일: git pull → 플러그인 빌드 → SimHub 폴더에 DLL 복사.
# SimHub 설치 경로가 기본과 다르면:  .\update.ps1 -SimHubPath "D:\SimHub"
param(
    [string]$SimHubPath = "C:\Program Files (x86)\SimHub"
)

$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

function Fail($msg) {
    Write-Host ""
    Write-Host "❌ $msg" -ForegroundColor Red
    Read-Host "Enter를 누르면 닫힙니다"
    exit 1
}

if (-not (Test-Path (Join-Path $SimHubPath "SimHub.Plugins.dll"))) {
    Fail "SimHub을 찾을 수 없습니다: $SimHubPath  (다른 경로면 -SimHubPath 로 지정)"
}

Write-Host "▶ git pull" -ForegroundColor Cyan
git pull
if ($LASTEXITCODE -ne 0) { Fail "git pull 실패 — 위 메시지를 확인하세요" }

Write-Host "▶ 빌드" -ForegroundColor Cyan
dotnet build simhub -c Release -p:SimHubPath="$SimHubPath" -v m --nologo
if ($LASTEXITCODE -ne 0) { Fail "빌드 실패 — 위 에러를 알려주세요" }

# SimHub이 떠 있으면 DLL이 잠겨 복사가 실패한다
$simhubProc = Get-Process -Name "SimHubWPF" -ErrorAction SilentlyContinue
if ($simhubProc) {
    Write-Host ""
    Write-Host "SimHub이 실행 중입니다 — 종료한 뒤 Enter를 누르세요." -ForegroundColor Yellow
    Read-Host
}

Write-Host "▶ DLL 복사 → $SimHubPath" -ForegroundColor Cyan
Copy-Item "simhub\src\TeamRadio56.SimHub\bin\Release\net48\Nightshift.SimHub.dll" `
          $SimHubPath -Force

# TeamRadio56.*: 0.20.x까지의 파일 이름 — 남아 있으면 SimHub이 같은 플러그인을 두 번 띄운다.
# Nightshift.Core.dll: 0.26까지 따로 있던 DLL — 이제 Nightshift.SimHub.dll 안에 있다
foreach ($old in @("Nightshift.Core.dll", "TeamRadio56.Core.dll", "TeamRadio56.SimHub.dll")) {
    $p = Join-Path $SimHubPath $old
    if (Test-Path $p) {
        Remove-Item $p -Force
        Write-Host "  안 쓰는 DLL 삭제: $old" -ForegroundColor Yellow
    }
}

Write-Host ""
Write-Host "✅ 업데이트 완료 — SimHub을 시작하면 새 버전이 적용됩니다." -ForegroundColor Green
Read-Host "Enter를 누르면 닫힙니다"
