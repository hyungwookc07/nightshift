# teamradio56 릴리스 스크립트 (메인테이너 전용) — release.bat 더블클릭 또는:
#
#   .\release.bat                                   기본 SimHub 경로로 빌드 → 릴리스
#   .\release.bat -SimHubPath "D:\SimHub"           SimHub이 다른 경로면
#   .\release.bat -AudioDir "D:\packs"              음성 팩 zip도 이번 릴리스에 올릴 때
#                                                   (voice_lines\audio_pack.txt의 tag가 이번 태그일 때만)
#   .\release.bat -Notes "한 줄 요약"                설정 화면에 보일 변경 사항
#   .\release.bat -NoPublish                        파일만 만들고 업로드는 손으로
#
# 평소 릴리스는 GitHub Actions(release 워크플로)가 v* 태그 push로 만든다 — 이 스크립트를
# -Ci 모드로 부른다 (빌드·zip·매니페스트·메타만, 게시는 워크플로가). 이 파일은 그 대체 경로.
#
# 하는 일: 버전 읽기(Nightshift.cs) → 실제 SimHub으로 Release 빌드 → zip 두 개(받는 용 · 업데이터용)
#          → sha256 → 매니페스트(teamradio56-release.txt) → dist\release\<버전>\
#          → gh가 있고 로그인돼 있으면 릴리스 생성, 없으면 새 릴리스 페이지와 폴더를 열고 올릴 파일 안내.
#
# Windows PowerShell 5 호환으로 쓴다 (?: ?? && 같은 PowerShell 7 문법 금지 — 검증 게이트가 막는다).
param(
    [string]$SimHubPath = "C:\Program Files (x86)\SimHub",
    [string]$AudioDir = "",
    [string]$Notes = "",
    [switch]$NoPublish,
    [string]$OutDir = "",
    # 검증 게이트 전용: 빌드 대신 이 폴더의 DLL을 쓴다. 게시·네트워크·창 열기는 전부 꺼진다.
    [string]$TestDllDir = "",
    # GitHub Actions 전용: 멈춤·창 열기·게시 없이 -OutDir(자산)과 -MetaDir(release-info.txt,
    # release-notes.md)만 만든다. 게시는 워크플로가 이 출력을 검증한 뒤 따로 한다.
    [switch]$Ci,
    [string]$ExpectTag = "",
    # 한 줄 요약을 UTF-8 파일로 — Windows PowerShell 5는 명령줄 한글을 ANSI 코드페이지로 받는다
    [string]$NotesFile = "",
    [string]$MetaDir = "",
    # 음성 팩 기술자 (기본 voice_lines\audio_pack.txt). Actions가 같은 실행에서 새 팩을 렌더했으면
    # 그 아티팩트의 audio_pack.txt를 넘긴다 — 체크아웃한 파일을 덮어쓰면 '커밋하지 않은 변경'이 된다
    [string]$AudioPackFile = "",
    # 다른 목소리 음성 팩 기술자(audio_pack_ko_m1.txt …) 폴더 (기본 voice_lines) — 검증 게이트가 가짜 팩으로
    [string]$VoicePackDir = "",
    # 최신 릴리스보다 높지 않아도 경고만 (시험 빌드)
    [switch]$DryRun
)

$ErrorActionPreference = "Stop"

$Repo = "hyungwookc07/nightshift"
$RepoUrl = "https://github.com/$Repo"
$ManifestName = "teamradio56-release.txt"
$DllName = "Nightshift.SimHub.dll"
# 0.21~0.26 업데이터는 zip에 이 DLL도 있어야 설치한다 — 업데이터용 zip에만 넣는 빈 DLL
$StubName = "Nightshift.Core.dll"
$TestMode = $TestDllDir -ne ""
# 매니페스트 이름 규칙 — Core ReleaseManifest.IsSafeName과 같아야 한다
$SafeNamePattern = '^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$'

function Pause-IfInteractive {
    if (-not $TestMode -and -not $Ci) { Read-Host "Enter를 누르면 닫힙니다" | Out-Null }
}

function Fail($msg) {
    Write-Host ""
    Write-Host "❌ $msg" -ForegroundColor Red
    Pause-IfInteractive
    exit 1
}

# 더블클릭으로 연 창이 예상 못 한 오류(잠긴 파일 등)로 바로 닫히지 않게 — 전부 Fail의 멈춤 경로로
trap { Fail ("예상하지 못한 오류: " + $_.Exception.Message) }

function Step($msg) { Write-Host "▶ $msg" -ForegroundColor Cyan }
function Warn($msg) { Write-Host "⚠ $msg" -ForegroundColor Yellow }

function Test-SafeName([string]$s) {
    return ($s -match $SafeNamePattern) -and (-not $s.Contains(".."))
}

function Get-Sha256([string]$path) {
    return (Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash.ToLowerInvariant()
}

# 네이티브 명령의 stderr를 2>&1로 받으면 PowerShell 5는 Stop 모드에서 예외로 바꾼다
function Invoke-Quiet([scriptblock]$block) {
    $old = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    $global:LASTEXITCODE = -1
    try {
        $out = & $block 2>&1 | ForEach-Object { "$_" }
        return @{ Code = $LASTEXITCODE; Output = @($out) }
    } catch [System.Management.Automation.CommandNotFoundException] {
        # 명령이 아예 없으면 예외가 호출부까지 올라가 Stop 모드에선 스크립트가 죽는다
        return @{ Code = -1; Output = @("command not found: " + $_.Exception.Message) }
    } finally {
        $ErrorActionPreference = $old
    }
}

function Write-Utf8NoBom([string]$path, [string]$text) {
    [System.IO.File]::WriteAllText($path, $text, (New-Object System.Text.UTF8Encoding($false)))
}

function Test-PeImage([string]$path) {
    $fs = [System.IO.File]::OpenRead($path)
    try {
        if ($fs.Length -lt 2) { return $false }
        $a = $fs.ReadByte(); $b = $fs.ReadByte()
        return ($a -eq 0x4D) -and ($b -eq 0x5A)
    } finally {
        $fs.Dispose()
    }
}

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

if ($Ci) {
    # 러너 로그에서 한글이 깨지지 않게
    try { [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false) } catch { }
    if ($OutDir -eq "" -or $MetaDir -eq "") { Fail "-Ci에는 -OutDir와 -MetaDir가 필요합니다" }
    if ($AudioDir -ne "") { Fail "-Ci에는 -AudioDir를 쓰지 않습니다 — 음성 팩은 audio-<pack> 릴리스에 따로 있습니다" }
}
if ($NotesFile -ne "") {
    if ($Notes -ne "") { Fail "-Notes와 -NotesFile은 함께 쓸 수 없습니다" }
    if (-not (Test-Path -LiteralPath $NotesFile -PathType Leaf)) { Fail "-NotesFile 파일이 없습니다: $NotesFile" }
    $Notes = [System.IO.File]::ReadAllText((Resolve-Path -LiteralPath $NotesFile).Path, [System.Text.Encoding]::UTF8)
}

# 상대 경로는 실행한 위치 기준 — 작업 폴더를 옮기기 전에 절대 경로로 바꾼다
# (.NET 호출은 PowerShell 현재 위치가 아니라 프로세스 작업 폴더 기준이라 절대 경로가 필요하다)
if ($AudioDir -ne "") {
    if (-not (Test-Path -LiteralPath $AudioDir -PathType Container)) { Fail "-AudioDir 폴더가 없습니다: $AudioDir" }
    $AudioDir = (Resolve-Path -LiteralPath $AudioDir).Path
}
if ($AudioPackFile -ne "") {
    if (-not (Test-Path -LiteralPath $AudioPackFile -PathType Leaf)) { Fail "-AudioPackFile 파일이 없습니다: $AudioPackFile" }
    $AudioPackFile = (Resolve-Path -LiteralPath $AudioPackFile).Path
}
if ($TestMode) {
    if (-not (Test-Path -LiteralPath $TestDllDir -PathType Container)) { Fail "-TestDllDir 폴더가 없습니다: $TestDllDir" }
    $TestDllDir = (Resolve-Path -LiteralPath $TestDllDir).Path
}
if ($OutDir -ne "") { $OutDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutDir) }
if ($MetaDir -ne "") { $MetaDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($MetaDir) }
Set-Location $PSScriptRoot

# ── 1. 버전 ──────────────────────────────────────────────────────────────
$pluginSource = Join-Path $PSScriptRoot "simhub\src\TeamRadio56.SimHub\Nightshift.cs"
if (-not (Test-Path -LiteralPath $pluginSource)) { Fail "플러그인 소스가 없습니다: $pluginSource" }
$src = Get-Content -LiteralPath $pluginSource -Raw -Encoding UTF8
$m = [regex]::Match($src, 'public\s+const\s+string\s+Version\s*=\s*"([^"]+)"')
if (-not $m.Success) { Fail "Nightshift.cs에서 Version 상수를 찾지 못했습니다" }
$FullVersion = $m.Groups[1].Value
$vm = [regex]::Match($FullVersion, '^(\d+)\.(\d+)\.(\d+)')
if (-not $vm.Success) { Fail "Version이 x.y.z로 시작하지 않습니다: $FullVersion" }
$Version = $vm.Value
$Tag = "v$Version"
# 업데이터용(매니페스트 plugin_asset — 플러그인 DLL + 빈 Core DLL) · 사람이 받는 용(DLL 하나)
$PluginZipName = "teamradio56-plugin-$Version.zip"
$SetupZipName = "Nightshift-plugin-$Version.zip"
Write-Host "teamradio56 $FullVersion  →  태그 $Tag" -ForegroundColor Green
if ($ExpectTag -ne "" -and $ExpectTag -ne $Tag) {
    Fail "태그 $ExpectTag 와 플러그인 버전 태그 $Tag 가 다릅니다 (Nightshift.Version = $FullVersion)"
}

# ── 2. 음성 팩 기술자 ────────────────────────────────────────────────────
$packFile = Join-Path $PSScriptRoot "voice_lines\audio_pack.txt"
if ($AudioPackFile -ne "") {
    $packFile = $AudioPackFile
    Write-Host "음성 팩 기술자: $packFile"
}
if (-not (Test-Path -LiteralPath $packFile)) { Fail "음성 팩 기술자가 없습니다: $packFile" }
# 기술자 하나 읽기 — pack/tag/asset/delta (형식은 tools/pack_audio.py parse_descriptor와 같다).
# 줄이 하나도 없는 기술자(아직 팩을 낸 적 없는 목소리)는 Pack이 빈 값
function Read-PackDescriptor([string]$path) {
    $d = New-Object PSObject -Property @{ Pack = ""; Tag = ""; Assets = @(); Delta = $null }
    $name0 = Split-Path -Leaf $path
    foreach ($raw in (Get-Content -LiteralPath $path -Encoding UTF8)) {
        $line = $raw.Trim()
        if ($line -eq "" -or $line.StartsWith("#")) { continue }
        $eq = $line.IndexOf("=")
        if ($eq -le 0) { Fail "$name0 줄 형식이 잘못됨: $line" }
        $key = $line.Substring(0, $eq).Trim()
        $val = $line.Substring($eq + 1).Trim()
        switch ($key) {
            "pack" { $d.Pack = $val }
            "tag" { $d.Tag = $val }
            "asset" {
                $parts = $val.Split(",")
                if ($parts.Count -ne 3) { Fail "asset 줄은 이름,sha256,크기 세 칸이어야 합니다: $line" }
                $name = $parts[0].Trim()
                $sha = $parts[1].Trim().ToLowerInvariant()
                $sizeText = $parts[2].Trim()
                if (-not (Test-SafeName $name) -or -not $name.ToLowerInvariant().EndsWith(".zip")) {
                    Fail "asset 이름이 잘못됨: $name"
                }
                if ($sha -notmatch '^[0-9a-f]{64}$') { Fail "asset sha256이 64자리 16진수가 아닙니다: $name" }
                if ($sizeText -notmatch '^[0-9]+$' -or [int64]$sizeText -le 0) { Fail "asset 크기가 잘못됨: $name" }
                foreach ($a in $d.Assets) {
                    if ($a.Name -eq $name) { Fail "asset 이름 중복: $name" }
                }
                $d.Assets += New-Object PSObject -Property @{ Name = $name; Sha = $sha; Size = [int64]$sizeText }
            }
            "delta" {
                $parts = $val.Split(",")
                if ($parts.Count -ne 4) { Fail "delta 줄은 이전팩,이름,sha256,크기 네 칸이어야 합니다: $line" }
                if ($null -ne $d.Delta) { Fail "delta 줄이 두 개입니다" }
                $base = $parts[0].Trim()
                $name = $parts[1].Trim()
                $sha = $parts[2].Trim().ToLowerInvariant()
                $sizeText = $parts[3].Trim()
                if (-not (Test-SafeName $base)) { Fail "delta 이전 팩 이름이 잘못됨: $base" }
                if (-not (Test-SafeName $name) -or -not $name.ToLowerInvariant().EndsWith(".zip")) {
                    Fail "delta 이름이 잘못됨: $name"
                }
                if ($sha -notmatch '^[0-9a-f]{64}$') { Fail "delta sha256이 64자리 16진수가 아닙니다: $name" }
                if ($sizeText -notmatch '^[0-9]+$' -or [int64]$sizeText -le 0) { Fail "delta 크기가 잘못됨: $name" }
                $d.Delta = New-Object PSObject -Property @{ Base = $base; Name = $name; Sha = $sha; Size = [int64]$sizeText }
            }
            default { Fail "$name0 에 모르는 키: $key" }
        }
    }
    if ($d.Pack -eq "" -and $d.Tag -eq "" -and $d.Assets.Count -eq 0 -and $null -eq $d.Delta) { return $d }
    if (-not (Test-SafeName $d.Pack)) { Fail "$name0 의 pack이 비었거나 잘못됨: '$($d.Pack)'" }
    if (-not (Test-SafeName $d.Tag)) { Fail "$name0 의 tag가 비었거나 잘못됨: '$($d.Tag)'" }
    if ($d.Assets.Count -eq 0) { Fail "$name0 에 asset 줄이 없습니다" }
    if ($null -ne $d.Delta) {
        if ($d.Delta.Base -eq $d.Pack) { Fail "$name0 의 delta 이전 팩이 이 팩($($d.Pack))과 같습니다" }
        foreach ($a in $d.Assets) {
            if ($a.Name -eq $d.Delta.Name) { Fail "delta 이름이 asset과 같습니다: $($a.Name)" }
        }
    }
    if ($d.Tag.StartsWith("audio-") -and $d.Tag -ne "audio-$($d.Pack)") {
        Fail "$name0 의 tag($($d.Tag))가 audio-$($d.Pack) 가 아닙니다"
    }
    return $d
}

$enDesc = Read-PackDescriptor $packFile
if ($enDesc.Pack -eq "") { Fail "audio_pack.txt의 pack이 비었거나 잘못됨: ''" }
$PackId = $enDesc.Pack
$AudioTag = $enDesc.Tag
$AudioAssets = @($enDesc.Assets)
$AudioDelta = $enDesc.Delta      # 변경분 zip (이전 팩 사용자용, 선택) — delta=이전팩,이름,sha256,크기
$AudioHere = $AudioTag -eq $Tag
if ($Ci -and $AudioHere) {
    Fail "CI 릴리스는 audio-<pack> 릴리스만 참조합니다 — audio_pack.txt의 tag가 이번 태그입니다. Actions → audio-pack 을 먼저 실행하세요"
}
$audioTotal = [int64]0
foreach ($a in $AudioAssets) { $audioTotal += $a.Size }
Write-Host ("음성 팩 {0}: zip {1}개, {2:N1} MB — 자산 위치 {3}{4}" -f $PackId, $AudioAssets.Count,
    ($audioTotal / 1MB), $AudioTag, $(if ($AudioHere) { " (이번 릴리스)" } else { "" }))
if ($null -ne $AudioDelta) {
    Write-Host ("  변경분: {0} 사용자는 {1} ({2:N2} MB)만 받는다" -f $AudioDelta.Base, $AudioDelta.Name, ($AudioDelta.Size / 1MB))
}

# 다른 목소리 음성 팩 (한국어 — voices.py와 같은 목록). 기술자에 줄이 없으면 그 목소리 팩을 아직 낸 적이
# 없다 — 매니페스트에 줄을 쓰지 않는다. 한국어 팩은 늘 audio-<pack> 릴리스에 있다 (이번 릴리스에 올리지 않는다)
$VoicePacks = @()
$voiceDir = Join-Path $PSScriptRoot "voice_lines"
if ($VoicePackDir -ne "") {
    if (-not (Test-Path -LiteralPath $VoicePackDir -PathType Container)) { Fail "-VoicePackDir 폴더가 없습니다: $VoicePackDir" }
    $voiceDir = (Resolve-Path -LiteralPath $VoicePackDir).Path
}
foreach ($vp in @(@("ko-m1", "audio_ko_m1_", "audio_pack_ko_m1.txt"), @("ko-f4", "audio_ko_f4_", "audio_pack_ko_f4.txt"))) {
    $vf = Join-Path $voiceDir $vp[2]
    if (-not (Test-Path -LiteralPath $vf)) { continue }
    $vd = Read-PackDescriptor $vf
    if ($vd.Pack -eq "") {
        Write-Host ("음성 팩 {0}: 아직 없음 ({1}에 줄 없음 — 매니페스트에 쓰지 않는다)" -f $vp[0], $vp[2])
        continue
    }
    if ($vd.Tag -ne "audio-$($vd.Pack)") { Fail "$($vp[2])의 tag는 audio-$($vd.Pack) 이어야 합니다 (한국어 팩은 audio-<pack> 릴리스에만): $($vd.Tag)" }
    $vt = [int64]0
    foreach ($a in $vd.Assets) { $vt += $a.Size }
    Write-Host ("음성 팩 {0}: {1} zip {2}개, {3:N1} MB — 자산 위치 {4}" -f $vp[0], $vd.Pack, $vd.Assets.Count, ($vt / 1MB), $vd.Tag)
    $VoicePacks += New-Object PSObject -Property @{ Voice = $vp[0]; Key = $vp[1]; Desc = $vd }
}

# ── 3. 출력 폴더 ─────────────────────────────────────────────────────────
if ($OutDir -eq "") {
    $OutDir = Join-Path $PSScriptRoot (Join-Path "dist\release" $Version)
    if (Test-Path -LiteralPath $OutDir) { Remove-Item -LiteralPath $OutDir -Recurse -Force }
} elseif ((Test-Path -LiteralPath $OutDir) -and (Get-ChildItem -LiteralPath $OutDir -Force | Select-Object -First 1)) {
    Fail "-OutDir 폴더가 비어 있지 않습니다: $OutDir"
}
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$OutDir = (Resolve-Path -LiteralPath $OutDir).Path

# ── 4. 최신 릴리스보다 높은 버전인지 (사용자 플러그인은 더 높은 버전만 제안한다) ──
if (-not $TestMode) {
    try {
        [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
        $resp = Invoke-WebRequest -UseBasicParsing -TimeoutSec 20 -Uri "$RepoUrl/releases/latest/download/$ManifestName"
        $text = $resp.Content
        if ($text -is [byte[]]) { $text = [System.Text.Encoding]::UTF8.GetString($text) }
        $lm = [regex]::Match($text, '(?m)^\s*version\s*=\s*(\d+\.\d+\.\d+)\s*$')
        if ($lm.Success) {
            $latest = $lm.Groups[1].Value
            if ([version]$Version -le [version]$latest) {
                $msg = "이번 버전 $Version 이(가) 게시된 최신 $latest 보다 높지 않습니다 — 사용자에게 업데이트가 안 뜹니다. Nightshift.Version을 올리세요"
                if ($DryRun) { Warn "$msg (-DryRun이라 계속)" } else { Fail $msg }
            }
            Write-Host "게시된 최신 버전: $latest → 이번 $Version"
        }
    } catch {
        $status = $null
        if ($_.Exception.Response) { $status = [int]$_.Exception.Response.StatusCode }
        if ($status -eq 404) {
            Write-Host "게시된 매니페스트 없음 — 첫 업데이터 릴리스입니다"
        } else {
            Warn "최신 릴리스를 확인하지 못했습니다 (버전 비교 생략): $($_.Exception.Message)"
        }
    }
}

# ── 5. 빌드 ──────────────────────────────────────────────────────────────
$simHubWpfVersion = ""
$simHubPluginsVersion = ""
if ($TestMode) {
    Warn "검증 모드 — 빌드하지 않고 $TestDllDir 의 DLL을 씁니다 (게시하지 않음)"
    $dllDir = $TestDllDir
    $stubDir = $TestDllDir
} else {
    # 끝의 \ 는 PowerShell 5가 따옴표를 붙여 넘길 때 \" 로 바뀌어 인자가 깨진다
    $SimHubPath = $SimHubPath.TrimEnd('\', '/')
    # 스텁(simhub\verify\stubout)에는 SimHubWPF.exe가 없다 — 릴리스 DLL은 실제 SimHub으로만 빌드
    foreach ($n in @("SimHub.Plugins.dll", "GameReaderCommon.dll", "SimHubWPF.exe")) {
        if (-not (Test-Path -LiteralPath (Join-Path $SimHubPath $n))) {
            Fail "실제 SimHub을 찾을 수 없습니다: $SimHubPath 에 $n 없음  (다른 경로면 -SimHubPath 로 지정)"
        }
    }
    $SimHubPath = (Resolve-Path -LiteralPath $SimHubPath).Path
    $verifyDir = Join-Path $PSScriptRoot "simhub\verify"
    if ($SimHubPath.StartsWith($verifyDir, [System.StringComparison]::OrdinalIgnoreCase)) {
        Fail "-SimHubPath가 검증용 스텁 폴더입니다: $SimHubPath — 릴리스는 실제 SimHub으로만 빌드합니다"
    }
    $simHubWpfVersion = (Get-Item -LiteralPath (Join-Path $SimHubPath "SimHubWPF.exe")).VersionInfo.ProductVersion
    $simHubPluginsVersion = [System.Reflection.AssemblyName]::GetAssemblyName((Join-Path $SimHubPath "SimHub.Plugins.dll")).Version.ToString()
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        Fail "dotnet이 없습니다 — winget install Microsoft.DotNet.SDK.8 후 창을 새로 여세요"
    }
    if (Get-Command git -ErrorAction SilentlyContinue) {
        $gitState = Invoke-Quiet { git status --porcelain }
        if ($gitState.Code -eq 0 -and $gitState.Output.Count -gt 0) {
            if ($Ci) {
                foreach ($l in $gitState.Output) { Write-Host "  $l" }
                Fail "CI 작업 폴더에 커밋하지 않은 변경이 있습니다 — 체크아웃한 커밋 그대로만 빌드합니다"
            }
            Warn "커밋하지 않은 변경이 있습니다 — 릴리스는 지금 작업 폴더 그대로 빌드됩니다"
        }
    } else {
        Warn "git이 PATH에 없어 커밋 상태를 확인하지 못했습니다 (gh로 게시하려면 git이 필요합니다)"
    }

    Step "Release 빌드 (SimHub: $SimHubPath)"
    $buildStart = (Get-Date).AddSeconds(-2)
    dotnet build simhub\src\TeamRadio56.SimHub\TeamRadio56.SimHub.csproj -c Release --no-incremental `
        -p:SimHubPath="$SimHubPath" -v m --nologo
    if ($LASTEXITCODE -ne 0) { Fail "빌드 실패 — 위 에러를 확인하세요" }
    dotnet build simhub\src\Nightshift.CoreStub\Nightshift.CoreStub.csproj -c Release --no-incremental -v m --nologo
    if ($LASTEXITCODE -ne 0) { Fail "빈 $StubName 빌드 실패 — 위 에러를 확인하세요" }
    $dllDir = Join-Path $PSScriptRoot "simhub\src\TeamRadio56.SimHub\bin\Release\net48"
    $stubDir = Join-Path $PSScriptRoot "simhub\src\Nightshift.CoreStub\bin\Release\net48"
    foreach ($p in @((Join-Path $dllDir $DllName), (Join-Path $stubDir $StubName))) {
        $n = Split-Path -Leaf $p
        if ((Test-Path -LiteralPath $p) -and (Get-Item -LiteralPath $p).LastWriteTime -lt $buildStart) {
            Fail "$n 이(가) 이번 빌드에서 새로 쓰이지 않았습니다 — 빌드 출력을 확인하세요"
        }
    }
    # 빌드가 정말 이 SimHub 어셈블리를 참조했는지 (스텁·다른 버전으로 빌드된 DLL 차단).
    # 바이트로 읽어 로드해 파일을 잠그지 않는다. ReflectionOnly는 .NET Framework(PowerShell 5) 전용.
    $builtDll = Join-Path $dllDir "Nightshift.SimHub.dll"
    if ((Test-Path -LiteralPath $builtDll) -and $PSVersionTable.PSEdition -ne "Core") {
        $refs = [System.Reflection.Assembly]::ReflectionOnlyLoad([System.IO.File]::ReadAllBytes($builtDll)).GetReferencedAssemblies()
        foreach ($rn in @("SimHub.Plugins", "GameReaderCommon")) {
            $want = [System.Reflection.AssemblyName]::GetAssemblyName((Join-Path $SimHubPath "$rn.dll")).Version
            $got = $refs | Where-Object { $_.Name -eq $rn } | Select-Object -First 1
            if (-not $got) { Fail "Nightshift.SimHub.dll이 $rn 을(를) 참조하지 않습니다" }
            if ($got.Version -ne $want) {
                Fail "Nightshift.SimHub.dll이 $rn $($got.Version) 으로 빌드됨 — $SimHubPath 의 $want 와 다릅니다"
            }
            Write-Host "  참조 확인: $rn $want"
        }
        # 하나로 합친 DLL — 따로 있던 Core를 참조하면 그 파일 없이는 뜨지 않는다
        if ($refs | Where-Object { $_.Name -eq "Nightshift.Core" }) {
            Fail "$DllName 이(가) Nightshift.Core를 참조합니다 — DLL 하나로 뜨지 않습니다"
        }
    } elseif ($PSVersionTable.PSEdition -eq "Core") {
        Warn "PowerShell 7에서는 참조 어셈블리 버전 확인을 건너뜁니다 (Windows PowerShell 5에서만)"
    }
}
$dllPath = Join-Path $dllDir $DllName
$stubPath = Join-Path $stubDir $StubName
foreach ($p in @($dllPath, $stubPath)) {
    if (-not (Test-Path -LiteralPath $p)) { Fail "DLL이 없습니다: $p" }
    if (-not (Test-PeImage $p)) { Fail "DLL 형식이 아닙니다: $p" }
}

# ── 6. 플러그인 zip 두 개 (루트에 DLL만) ─────────────────────────────────
function New-DllZip([string]$path, [string[]]$dlls) {
    $zip = [System.IO.Compression.ZipFile]::Open($path, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($d in $dlls) {
            [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $zip, $d, (Split-Path -Leaf $d), [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
        }
    } finally {
        $zip.Dispose()
    }
}
Step "플러그인 zip → $SetupZipName (받는 용), $PluginZipName (업데이터용)"
$setupZip = Join-Path $OutDir $SetupZipName
New-DllZip $setupZip @($dllPath)
$setupSha = Get-Sha256 $setupZip
$pluginZip = Join-Path $OutDir $PluginZipName
New-DllZip $pluginZip @($stubPath, $dllPath)
$pluginSha = Get-Sha256 $pluginZip

# ── 7. 음성 팩 zip 확인 (-AudioDir) ──────────────────────────────────────
$uploadAudio = @()
$audioZips = @($AudioAssets)
if ($null -ne $AudioDelta) { $audioZips += $AudioDelta }
if ($AudioDir -ne "") {
    Step "음성 팩 zip 확인 ($AudioDir)"
    foreach ($a in $audioZips) {
        $p = Join-Path $AudioDir $a.Name
        if (-not (Test-Path -LiteralPath $p)) { Fail "음성 팩 zip이 없습니다: $p" }
        if ((Get-Item -LiteralPath $p).Length -ne $a.Size) { Fail "크기가 audio_pack.txt와 다릅니다: $($a.Name)" }
        if ((Get-Sha256 $p) -ne $a.Sha) { Fail "sha256이 audio_pack.txt와 다릅니다: $($a.Name)" }
        # 플러그인은 zip 루트의 *.wav만 푼다 — 폴더째 묶은 zip은 아무것도 설치되지 않는다
        $za = [System.IO.Compression.ZipFile]::OpenRead($p)
        try {
            $wav = 0
            foreach ($e in $za.Entries) {
                $isRootWav = ($e.FullName -notmatch '[\\/]') -and $e.FullName.ToLowerInvariant().EndsWith(".wav")
                if (-not $isRootWav) { Fail "$($a.Name)에 루트 *.wav가 아닌 항목이 있습니다: $($e.FullName)" }
                $wav++
            }
        } finally {
            $za.Dispose()
        }
        Write-Host ("  ✓ {0} — wav {1}개" -f $a.Name, $wav)
        if ($AudioHere) { $uploadAudio += $p }
    }
    if (-not $AudioHere) {
        Warn "음성 팩은 이미 $AudioTag 릴리스에 있으므로 이번 릴리스에는 올리지 않습니다"
    }
} elseif ($AudioHere) {
    Warn "audio_pack.txt의 tag가 이번 태그($Tag)입니다 — 팩 zip $($audioZips.Count)개를 이 릴리스에 함께 올려야 합니다 (-AudioDir <zip 폴더>)"
}

# ── 8. 매니페스트 ────────────────────────────────────────────────────────
$noteLine = ($Notes -replace '[\r\n]+', ' ').Trim()
$lines = @(
    "# teamradio56 릴리스 매니페스트 — release.ps1이 생성 ($FullVersion)",
    "format=1",
    "version=$Version",
    "tag=$Tag",
    "plugin_asset=$PluginZipName",
    "plugin_sha256=$pluginSha",
    # 사람이 받는 zip — 사이트 /nightshift/download 가 읽는다 (플러그인은 모르는 키라 무시)
    "setup_asset=$SetupZipName",
    "setup_sha256=$setupSha",
    "audio_pack=$PackId",
    "audio_tag=$AudioTag",
    ("audio_assets=" + (($AudioAssets | ForEach-Object { $_.Name }) -join ",")),
    ("audio_sha256=" + (($AudioAssets | ForEach-Object { $_.Sha }) -join ",")),
    ("audio_size=" + (($AudioAssets | ForEach-Object { $_.Size }) -join ","))
)
if ($null -ne $AudioDelta) {
    # 이전 팩 사용자는 이 zip만 받는다 — 옛 플러그인은 모르는 키라 무시하고 전체 팩을 받는다
    $lines += @(
        "audio_delta_from=$($AudioDelta.Base)",
        "audio_delta_asset=$($AudioDelta.Name)",
        "audio_delta_sha256=$($AudioDelta.Sha)",
        "audio_delta_size=$($AudioDelta.Size)"
    )
}
foreach ($vp in $VoicePacks) {
    # 목소리별 키 (audio_ko_m1_* …) — 예전 플러그인은 모르는 키라 무시한다
    $k = $vp.Key
    $d = $vp.Desc
    $lines += @(
        "${k}pack=$($d.Pack)",
        "${k}tag=$($d.Tag)",
        ("${k}assets=" + (($d.Assets | ForEach-Object { $_.Name }) -join ",")),
        ("${k}sha256=" + (($d.Assets | ForEach-Object { $_.Sha }) -join ",")),
        ("${k}size=" + (($d.Assets | ForEach-Object { $_.Size }) -join ","))
    )
    if ($null -ne $d.Delta) {
        $lines += @(
            "${k}delta_from=$($d.Delta.Base)",
            "${k}delta_asset=$($d.Delta.Name)",
            "${k}delta_sha256=$($d.Delta.Sha)",
            "${k}delta_size=$($d.Delta.Size)"
        )
    }
}
if ($noteLine -ne "") { $lines += "notes=$noteLine" }
$manifestPath = Join-Path $OutDir $ManifestName
Write-Utf8NoBom $manifestPath (($lines -join "`n") + "`n")

$files = @($setupZip, $pluginZip, $manifestPath)
foreach ($p in $uploadAudio) {
    # 손으로 올릴 때 폴더 하나만 끌어다 놓으면 되게 복사해 둔다
    $dst = Join-Path $OutDir (Split-Path -Leaf $p)
    Copy-Item -LiteralPath $p -Destination $dst -Force
    $files += $dst
}

Write-Host ""
Write-Host "릴리스 파일 ($OutDir):" -ForegroundColor Green
foreach ($f in $files) {
    Write-Host ("  {0}  ({1:N1} MB)" -f (Split-Path -Leaf $f), ((Get-Item -LiteralPath $f).Length / 1MB))
}
Write-Host "  plugin_sha256 = $pluginSha"

$title = "teamradio56 $FullVersion"
$bodyText = "teamradio56 $FullVersion"
if ($noteLine -ne "") { $bodyText += "`n`n$noteLine" }
$bodyText += "`n`n설치된 플러그인(0.16 이상)은 SimHub 설정 화면 [업데이트 확인]으로 받습니다. " +
    "처음 설치하거나 0.20 이하에서 올라올 때는 $SetupZipName 의 $DllName 을 SimHub 폴더에 복사하세요. " +
    "($PluginZipName 은 플러그인의 자동 업데이트가 받는 파일입니다.)"

# ── 9. 메타 (Actions가 게시할 때 쓰는 제목·본문·검증용 요약) ─────────────
if ($Ci -or $MetaDir -ne "") {
    if ($MetaDir -eq "") { Fail "-MetaDir가 필요합니다" }
    if ((Test-Path -LiteralPath $MetaDir) -and (Get-ChildItem -LiteralPath $MetaDir -Force | Select-Object -First 1)) {
        Fail "-MetaDir 폴더가 비어 있지 않습니다: $MetaDir"
    }
    New-Item -ItemType Directory -Force -Path $MetaDir | Out-Null
    $commit = ""
    if (Get-Command git -ErrorAction SilentlyContinue) {
        $head = Invoke-Quiet { git rev-parse HEAD }
        if ($head.Code -eq 0 -and $head.Output.Count -gt 0) { $commit = $head.Output[0].Trim() }
    }
    $info = @(
        "format=1",
        "version=$Version",
        "full_version=$FullVersion",
        "tag=$Tag",
        "title=$title",
        "plugin_asset=$PluginZipName",
        "plugin_sha256=$pluginSha",
        "setup_asset=$SetupZipName",
        "setup_sha256=$setupSha",
        "audio_pack=$PackId",
        "audio_tag=$AudioTag",
        "commit=$commit",
        "simhub_wpf_version=$simHubWpfVersion",
        "simhub_plugins_version=$simHubPluginsVersion"
    )
    Write-Utf8NoBom (Join-Path $MetaDir "release-info.txt") (($info -join "`n") + "`n")
    Write-Utf8NoBom (Join-Path $MetaDir "release-notes.md") ($bodyText + "`n")
    Write-Host "메타 ($MetaDir): release-info.txt, release-notes.md"
}

if ($TestMode) {
    Write-Host "검증 모드 — 여기서 끝냅니다"
    exit 0
}
if ($Ci) {
    Write-Host "CI 모드 — 빌드·패키징 끝. 게시는 워크플로가 검증 후에 합니다"
    exit 0
}

# ── 10. 게시 ─────────────────────────────────────────────────────────────

$useGh = $false
if (-not $NoPublish -and (Get-Command gh -ErrorAction SilentlyContinue)) {
    $auth = Invoke-Quiet { gh auth status }
    if ($auth.Code -eq 0) { $useGh = $true } else { Warn "gh가 로그인돼 있지 않습니다 (gh auth login) — 수동 업로드로 진행합니다" }
}

if ($useGh) {
    if ($AudioHere -and $uploadAudio.Count -eq 0) {
        Fail "이번 릴리스가 음성 팩 자산 위치($AudioTag)입니다 — -AudioDir <팩 zip 폴더> 를 함께 주세요"
    }
    if (-not $AudioHere) {
        $view = Invoke-Quiet { gh release view $AudioTag --repo $Repo --json assets -q '.assets[]|[.name,(.size|tostring)]|@tsv' }
        if ($view.Code -ne 0) { Fail "음성 팩 릴리스 $AudioTag 를 찾지 못했습니다 — 지우지 않았는지 확인하세요" }
        foreach ($a in $AudioAssets) {
            if ($view.Output -notcontains ("{0}`t{1}" -f $a.Name, $a.Size)) {
                Fail "$AudioTag 릴리스에 $($a.Name) ($($a.Size) 바이트) 이(가) 없습니다 — audio_pack.txt와 다릅니다"
            }
        }
    }
    foreach ($vp in $VoicePacks) {
        $vt = $vp.Desc.Tag
        $view = Invoke-Quiet { gh release view $vt --repo $Repo --json assets -q '.assets[]|[.name,(.size|tostring)]|@tsv' }
        if ($view.Code -ne 0) { Fail "음성 팩 릴리스 $vt ($($vp.Voice))를 찾지 못했습니다 — 지우지 않았는지 확인하세요" }
        foreach ($a in $vp.Desc.Assets) {
            if ($view.Output -notcontains ("{0}`t{1}" -f $a.Name, $a.Size)) {
                Fail "$vt 릴리스에 $($a.Name) ($($a.Size) 바이트) 이(가) 없습니다 — voice_lines의 $($vp.Voice) 기술자와 다릅니다"
            }
        }
    }
    if (-not (Get-Command git -ErrorAction SilentlyContinue)) {
        Fail "git이 PATH에 없습니다 — Git for Windows를 설치하거나 -NoPublish로 파일만 만든 뒤 손으로 올리세요"
    }
    $exists = Invoke-Quiet { gh release view $Tag --repo $Repo }
    if ($exists.Code -eq 0) {
        Fail "릴리스 $Tag 가 이미 있습니다 — 버전을 올리거나, 아무도 받지 않았다면 gh release delete $Tag --repo $Repo --cleanup-tag 로 릴리스와 태그를 함께 지운 뒤 다시 실행하세요"
    }
    # 릴리스만 지우면 태그는 남고, gh release create는 남은 태그(예전 커밋)에 붙어 --target을 무시한다
    $tagRef = Invoke-Quiet { git ls-remote --tags "$RepoUrl.git" "refs/tags/$Tag" }
    if ($tagRef.Code -ne 0) { Fail "GitHub 태그를 확인하지 못했습니다 (git ls-remote) — 네트워크를 확인하세요" }
    if (@($tagRef.Output | Where-Object { $_.Trim() -ne "" }).Count -gt 0) {
        Fail "태그 $Tag 가 GitHub에 남아 있습니다 (릴리스를 지워도 태그는 남습니다) — git push origin :refs/tags/$Tag 로 태그를 지우거나 버전을 올린 뒤 다시 실행하세요"
    }

    $head = Invoke-Quiet { git rev-parse HEAD }
    if ($head.Code -ne 0) { Fail "git 커밋을 확인하지 못했습니다" }
    $commit = $head.Output[0].Trim()
    $remote = Invoke-Quiet { git branch -r --contains $commit }
    if ($remote.Code -ne 0 -or $remote.Output.Count -eq 0) {
        Fail "현재 커밋 $commit 이(가) GitHub에 push되지 않았습니다 — push 후 다시 실행하세요"
    }

    $notesFile = Join-Path ([System.IO.Path]::GetTempPath()) "teamradio56-release-notes.txt"
    Write-Utf8NoBom $notesFile $bodyText
    Step "GitHub 릴리스 생성: $Tag"
    gh release create $Tag @files --repo $Repo --target $commit --title $title --notes-file $notesFile
    $code = $LASTEXITCODE
    Remove-Item -LiteralPath $notesFile -Force -ErrorAction SilentlyContinue
    if ($code -ne 0) { Fail "gh release create 실패 — 위 메시지를 확인하세요 (파일은 $OutDir 에 있습니다)" }

    Write-Host ""
    Write-Host "✅ 릴리스 게시 완료: $RepoUrl/releases/tag/$Tag" -ForegroundColor Green
    Write-Host "   확인: $RepoUrl/releases/latest/download/$ManifestName"
    Pause-IfInteractive
    exit 0
}

# gh 없음 / -NoPublish — 새 릴리스 페이지와 폴더를 열고 손으로 올린다
$branch = Invoke-Quiet { git rev-parse --abbrev-ref HEAD }
$branchName = "main"
if ($branch.Code -eq 0 -and $branch.Output.Count -gt 0) { $branchName = $branch.Output[0].Trim() }
if (Get-Command git -ErrorAction SilentlyContinue) {
    $tagRef = Invoke-Quiet { git ls-remote --tags "$RepoUrl.git" "refs/tags/$Tag" }
    if ($tagRef.Code -eq 0 -and @($tagRef.Output | Where-Object { $_.Trim() -ne "" }).Count -gt 0) {
        Warn "태그 $Tag 가 GitHub에 이미 있습니다 — 그대로 게시하면 그 태그의 예전 커밋에 붙습니다. 먼저 git push origin :refs/tags/$Tag 로 지우세요"
    }
}
Start-Process "$RepoUrl/releases/new?tag=$Tag"
Invoke-Item -LiteralPath $OutDir

Write-Host ""
Write-Host "수동 업로드 순서 (브라우저에 새 릴리스 페이지, 탐색기에 릴리스 폴더를 열었습니다):" -ForegroundColor Cyan
Write-Host "  0. 이 커밋을 먼저 push 하세요 (git push)"
Write-Host "  1. Choose a tag: $Tag  (없으면 'Create new tag'), Target: $branchName"
Write-Host "  2. Release title: $title"
Write-Host "  3. 설명란에 붙여 넣기:"
foreach ($l in $bodyText.Split("`n")) { Write-Host "       $l" }
Write-Host "  4. 아래 파일을 전부 'Attach binaries' 칸에 끌어다 놓기 (이름 바꾸지 말 것):"
foreach ($f in $files) { Write-Host "       $(Split-Path -Leaf $f)" }
if ($AudioHere -and $uploadAudio.Count -eq 0) {
    Write-Host "       + 음성 팩 zip $($AudioAssets.Count)개 (이번 릴리스가 팩 자산 위치 — 빠뜨리면 음성 팩 업데이트가 404):" -ForegroundColor Yellow
    foreach ($a in $AudioAssets) { Write-Host "         $($a.Name)" -ForegroundColor Yellow }
}
Write-Host "  5. 'Set as a pre-release'는 끄고 'Set as the latest release'는 켠 채 Publish release"
Write-Host "  6. 확인: $RepoUrl/releases/latest/download/$ManifestName 이 이번 버전을 보여야 합니다"
Pause-IfInteractive
