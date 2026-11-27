param(
    [string]$Version = "2.2.0",
    [string]$CommitSha = "local"
)

$ErrorActionPreference = "Stop"

$RepoRoot = Split-Path -Parent $PSScriptRoot
$HostProj = Join-Path $RepoRoot "windows\WEP.Host\WEP.Host.csproj"
$SetupProj = Join-Path $RepoRoot "windows\WEP.Setup\WEP.Setup.csproj"
$HostOut = Join-Path $RepoRoot "dist\host"
$SetupPayloadDir = Join-Path $RepoRoot "windows\WEP.Setup\Payload"
$SetupOut = Join-Path $RepoRoot "dist\setup"
$ReleasesDir = Join-Path $RepoRoot "releases"

$InfoVersion = "$Version+$CommitSha"

Write-Host "=== [1/4] Publishing WEP.Host.exe ($InfoVersion) ===" -ForegroundColor Cyan
if (Test-Path $HostOut) { Remove-Item $HostOut -Recurse -Force }
dotnet publish $HostProj `
    -c Release `
    -r win-x64 `
    --self-contained false `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:Version=$Version `
    -p:InformationalVersion=$InfoVersion `
    -o $HostOut
if ($LASTEXITCODE -ne 0) { throw "dotnet publish WEP.Host failed." }

$HostExe = Join-Path $HostOut "WEP.Host.exe"
if (-not (Test-Path $HostExe)) { throw "WEP.Host.exe not found at $HostExe" }

Write-Host "=== [2/4] Compressing WEP.Host.exe into WEP.Setup Payload ===" -ForegroundColor Cyan
New-Item -ItemType Directory -Path $SetupPayloadDir -Force | Out-Null
$GzPath = Join-Path $SetupPayloadDir "WEP.Host.exe.gz"
$inStream = [System.IO.File]::OpenRead($HostExe)
try {
    $outStream = [System.IO.File]::Create($GzPath)
    try {
        $gzip = New-Object System.IO.Compression.GZipStream($outStream, [System.IO.Compression.CompressionLevel]::Optimal)
        try {
            $inStream.CopyTo($gzip)
        } finally {
            $gzip.Dispose()
        }
    } finally {
        $outStream.Dispose()
    }
} finally {
    $inStream.Dispose()
}

$rawSize = (Get-Item $HostExe).Length
$gzSize = (Get-Item $GzPath).Length
Write-Host ("Payload compressed: {0:N0} bytes -> {1:N0} bytes" -f $rawSize, $gzSize)

Write-Host "=== [3/4] Publishing WEPHOST_SETUP.exe ($InfoVersion) ===" -ForegroundColor Cyan
if (Test-Path $SetupOut) { Remove-Item $SetupOut -Recurse -Force }
dotnet publish $SetupProj `
    -c Release `
    -r win-x64 `
    --self-contained false `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:Version=$Version `
    -p:InformationalVersion=$InfoVersion `
    -o $SetupOut
if ($LASTEXITCODE -ne 0) { throw "dotnet publish WEP.Setup failed." }

$SetupExe = Join-Path $SetupOut "WEPHOST_SETUP.exe"
if (-not (Test-Path $SetupExe)) { throw "WEPHOST_SETUP.exe not found at $SetupExe" }

Write-Host "=== [4/4] Verifying WEPHOST_SETUP.exe payload & copying to releases/ ===" -ForegroundColor Cyan
& $SetupExe --verify-payload
if ($LASTEXITCODE -ne 0) { throw "WEPHOST_SETUP.exe --verify-payload failed." }

New-Item -ItemType Directory -Path $ReleasesDir -Force | Out-Null
$ReleaseSetupExe = Join-Path $ReleasesDir "WEPHOST_SETUP.exe"
Copy-Item $SetupExe $ReleaseSetupExe -Force

$finalSizeMb = [Math]::Round(((Get-Item $ReleaseSetupExe).Length / 1MB), 2)
Write-Host "SUCCESS: $ReleaseSetupExe ($finalSizeMb MB)" -ForegroundColor Green
