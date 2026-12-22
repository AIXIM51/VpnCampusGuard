param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [string]$OutputDir = ""
)

$ErrorActionPreference = "Stop"
$projectRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$csproj = Join-Path $projectRoot "VpnCampusGuard.csproj"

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

$dotnet = Resolve-DotNetExe
Write-Host "使用 dotnet: $dotnet" -ForegroundColor Cyan
& $dotnet --list-sdks

Write-Host "`n[1/2] 执行完整编译校验 ($Configuration)..." -ForegroundColor Cyan
& $dotnet build $csproj -c $Configuration -p:NuGetAudit=false --nologo
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build 失败（退出码: $LASTEXITCODE）。"
}

Write-Host "`n[2/2] 发布单文件自包含 EXE ($Runtime -> $OutputDir)..." -ForegroundColor Cyan
if (Test-Path -LiteralPath $OutputDir) {
    Remove-Item -LiteralPath $OutputDir -Recurse -Force
}

& $dotnet publish $csproj `
    -c $Configuration `
    -r $Runtime `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=embedded `
    -p:NuGetAudit=false `
    -o $OutputDir `
    --nologo

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish 失败（退出码: $LASTEXITCODE）。"
}

$exePath = Join-Path $OutputDir "VpnCampusGuard.exe"
if (-not (Test-Path -LiteralPath $exePath)) {
    throw "未找到发布产物：$exePath"
}

$fileInfo = Get-Item -LiteralPath $exePath
$versionInfo = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($exePath)
if ([string]::IsNullOrWhiteSpace($versionInfo.ProductVersion)) {
    throw "发布产物缺少 ProductVersion 元数据：$exePath"
}
$hash = (Get-FileHash -LiteralPath $exePath -Algorithm SHA256).Hash
$sizeMb = [Math]::Round($fileInfo.Length / 1MB, 2)

Write-Host "`n发布成功！" -ForegroundColor Green
Write-Host "输出文件: $exePath"
Write-Host "产品版本: v$($versionInfo.ProductVersion) (FileVersion: $($versionInfo.FileVersion))"
Write-Host "文件大小: $sizeMb MB"
Write-Host "SHA256  : $hash"
