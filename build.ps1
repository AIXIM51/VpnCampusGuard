param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [string]$OutputDir = ""
)

$ErrorActionPreference = "Stop"
$projectRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$csproj = Join-Path $projectRoot "VpnCampusGuard.csproj"
$issPath = Join-Path $projectRoot "installer\VpnCampusGuard.iss"

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $projectRoot "dist"
}

function Resolve-DotNetExe {
    $candidates = New-Object System.Collections.Generic.List[string]

    $userDotNet = Join-Path $env:USERPROFILE ".dotnet\dotnet.exe"
    if (Test-Path -LiteralPath $userDotNet) {
        $candidates.Add($userDotNet)
    }

    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) {
        $candidates.Add($cmd.Source)
    }

    foreach ($exe in $candidates) {
        try {
            $sdks = & $exe --list-sdks 2>$null
            if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace(($sdks -join ""))) {
                return $exe
            }
        } catch {}
    }

    throw "未找到可用的 .NET SDK。请先安装 .NET 8 SDK（或确保 %USERPROFILE%\.dotnet\dotnet.exe 可用）。"
}

function Resolve-IsccExe {
    $candidates = New-Object System.Collections.Generic.List[string]
    $cmd = Get-Command iscc.exe -ErrorAction SilentlyContinue
    if ($cmd) {
        $candidates.Add($cmd.Source)
    }

    $known = @(
        (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe"),
        (Join-Path ${env:ProgramFiles(x86)} "Inno Setup 6\ISCC.exe"),
        (Join-Path $env:ProgramFiles "Inno Setup 6\ISCC.exe")
    )
    foreach ($p in $known) {
        if (-not [string]::IsNullOrWhiteSpace($p) -and (Test-Path -LiteralPath $p)) {
            $candidates.Add($p)
        }
    }

    foreach ($exe in $candidates) {
        if (Test-Path -LiteralPath $exe) {
            return $exe
        }
    }

    throw "未找到 Inno Setup 6 编译器 (ISCC.exe)。请先安装 Inno Setup 6（例如执行 winget install JRSoftware.InnoSetup）。"
}

function Read-ProjectVersion {
    param([string]$CsprojPath)

    [xml]$xml = Get-Content -LiteralPath $CsprojPath -Raw -Encoding UTF8
    $prefix = ""
    $suffix = ""
    foreach ($pg in $xml.Project.PropertyGroup) {
        if ($pg.VersionPrefix) { $prefix = ([string]$pg.VersionPrefix).Trim() }
        if ($pg.VersionSuffix) { $suffix = ([string]$pg.VersionSuffix).Trim() }
    }
    if ([string]::IsNullOrWhiteSpace($prefix)) {
        throw "无法从 $CsprojPath 读取 <VersionPrefix>。"
    }
    $full = if ([string]::IsNullOrWhiteSpace($suffix)) { $prefix } else { "$prefix-$suffix" }
    $numeric = if ($prefix -match '^\d+\.\d+\.\d+$') { "$prefix.0" } else { $prefix }
    return @{
        Prefix = $prefix
        Suffix = $suffix
        Full = $full
        Numeric = $numeric
    }
}

$dotnet = Resolve-DotNetExe
$iscc = Resolve-IsccExe
$ver = Read-ProjectVersion -CsprojPath $csproj

Write-Host "使用 dotnet : $dotnet" -ForegroundColor Cyan
Write-Host "使用 ISCC   : $iscc" -ForegroundColor Cyan
Write-Host "目标版本    : v$($ver.Full)" -ForegroundColor Cyan
& $dotnet --list-sdks

Write-Host "`n[1/5] 执行完整编译校验 ($Configuration)..." -ForegroundColor Cyan
& $dotnet build $csproj -c $Configuration -p:NuGetAudit=false --nologo
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build 失败（退出码: $LASTEXITCODE）。"
}

$appDir = Join-Path $OutputDir "app"
$portableName = "VpnCampusGuard-Portable-$Runtime.zip"
$setupName = "VpnCampusGuard-Setup-$Runtime.exe"
$portablePath = Join-Path $OutputDir $portableName
$setupPath = Join-Path $OutputDir $setupName
$sumsPath = Join-Path $OutputDir "SHA256SUMS.txt"

Write-Host "`n[2/5] 发布标准目录拆分自包含产物 ($Runtime -> $appDir)..." -ForegroundColor Cyan
if (Test-Path -LiteralPath $OutputDir) {
    Remove-Item -LiteralPath $OutputDir -Recurse -Force
}
New-Item -ItemType Directory -Path $appDir -Force | Out-Null

& $dotnet publish $csproj `
    -c $Configuration `
    -r $Runtime `
    --self-contained true `
    -p:PublishSingleFile=false `
    -p:DebugType=embedded `
    -p:NuGetAudit=false `
    -o $appDir `
    --nologo

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish 失败（退出码: $LASTEXITCODE）。"
}

$exePath = Join-Path $appDir "VpnCampusGuard.exe"
if (-not (Test-Path -LiteralPath $exePath)) {
    throw "未找到发布主程序：$exePath"
}

$exeVersionInfo = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($exePath)
if ([string]::IsNullOrWhiteSpace($exeVersionInfo.ProductVersion)) {
    throw "发布主程序缺少 ProductVersion 元数据：$exePath"
}
if ($exeVersionInfo.ProductVersion -ne $ver.Full) {
    throw "主程序 ProductVersion ($($exeVersionInfo.ProductVersion)) 与项目版本 ($($ver.Full)) 不一致。"
}

Write-Host "`n[3/5] 打包绿色便携版 ($portableName)..." -ForegroundColor Cyan
Add-Type -AssemblyName System.IO.Compression.FileSystem
if (Test-Path -LiteralPath $portablePath) {
    Remove-Item -LiteralPath $portablePath -Force
}
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $appDir,
    $portablePath,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $false
)

Write-Host "`n[4/5] 编译 Inno Setup 6 标准安装版 ($setupName)..." -ForegroundColor Cyan
if (-not (Test-Path -LiteralPath $issPath)) {
    throw "未找到安装脚本：$issPath"
}

$isccArgs = New-Object System.Collections.Generic.List[string]
$isccArgs.Add("/Q")
$isccArgs.Add("/DAppVersion=$($ver.Full)")
$isccArgs.Add("/DNumericVersion=$($ver.Numeric)")
$isccArgs.Add("/DAppDir=$appDir")
$isccArgs.Add("/DOutputDir=$OutputDir")
$isccArgs.Add("/DRepoRoot=$projectRoot")

$innoLangFile = Join-Path (Split-Path -Parent $iscc) "Languages\ChineseSimplified.isl"
if (Test-Path -LiteralPath $innoLangFile) {
    $isccArgs.Add("/DExternalChineseIsl=$innoLangFile")
}
$isccArgs.Add($issPath)

& $iscc @($isccArgs.ToArray())
if ($LASTEXITCODE -ne 0) {
    throw "ISCC 编译安装程序失败（退出码: $LASTEXITCODE）。"
}
if (-not (Test-Path -LiteralPath $setupPath)) {
    throw "未找到安装包产物：$setupPath"
}

Write-Host "`n[5/5] 计算双产物 SHA-256 并生成 SHA256SUMS.txt..." -ForegroundColor Cyan
$setupInfo = Get-Item -LiteralPath $setupPath
$portableInfo = Get-Item -LiteralPath $portablePath
$setupVerInfo = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($setupPath)
$setupHash = (Get-FileHash -LiteralPath $setupPath -Algorithm SHA256).Hash
$portableHash = (Get-FileHash -LiteralPath $portablePath -Algorithm SHA256).Hash

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$sumsContent = "$setupHash  $setupName`n$portableHash  $portableName`n"
[System.IO.File]::WriteAllText($sumsPath, $sumsContent, $utf8NoBom)

$setupFileVersion = if ($null -ne $setupVerInfo.FileVersion) { $setupVerInfo.FileVersion.Trim() } else { "" }
Write-Host "`n构建与双产物打包成功！" -ForegroundColor Green
Write-Host "产品版本  : v$($ver.Full) (App ProductVersion: $($exeVersionInfo.ProductVersion), Setup FileVersion: $setupFileVersion)"
Write-Host "拆分目录  : $appDir"
Write-Host ("标准安装版: {0} ({1} MB)" -f $setupPath, [Math]::Round($setupInfo.Length / 1MB, 2))
Write-Host "  SHA256  : $setupHash"
Write-Host ("绿色便携版: {0} ({1} MB)" -f $portablePath, [Math]::Round($portableInfo.Length / 1MB, 2))
Write-Host "  SHA256  : $portableHash"
Write-Host "校验清单  : $sumsPath"
