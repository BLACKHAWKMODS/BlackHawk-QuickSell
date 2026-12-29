[CmdletBinding()]
param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot "dist")
)

$ErrorActionPreference = "Stop"
$RepoRoot = $PSScriptRoot

function Invoke-DotNet {
    param([Parameter(Mandatory = $true)][string[]]$Arguments)

    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet $($Arguments -join ' ') failed with exit code $LASTEXITCODE."
    }
}

function Require-File {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$Description
    )

    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "$Description was not created: $Path"
    }
}

$ClientProject = Join-Path $RepoRoot "Tarkov-QuickSell\QuickSell.csproj"
$ServerProject = Join-Path $RepoRoot "QuickSell-Server\QuickSell.Server.csproj"
$HelperProject = Join-Path $RepoRoot "tools\TestFixes\QuickSell.TestFixes.csproj"
$PatcherProject = Join-Path $RepoRoot "tools\Patcher\Patcher.csproj"
$ConfigJson = Join-Path $RepoRoot "Tarkov-QuickSell\config.json"

$ClientDll = Join-Path $RepoRoot "Tarkov-QuickSell\bin\Release\net10.0\QuickSell.dll"
$ServerDll = Join-Path $RepoRoot "QuickSell-Server\bin\Release\net10.0\BlackHawk.QuickSell.Server.dll"
$HelperDll = Join-Path $RepoRoot "tools\TestFixes\bin\Release\netstandard2.1\QuickSell.TestFixes.dll"
$PatcherDll = Join-Path $RepoRoot "tools\Patcher\bin\Release\net8.0\Patcher.dll"

$PackageRoot = Join-Path $OutputDirectory "QuickSell-spt-5.0.0"
$ClientPackage = Join-Path $PackageRoot "BepInEx\plugins\QuickSell"
$ServerPackage = Join-Path $PackageRoot "SPT_Runtime\user\mods\QuickSell"
$ZipPath = Join-Path $OutputDirectory "QuickSell-spt-5.0.0.zip"
$BuildExitCode = 0

try {
    Require-File $ClientProject "QuickSell client project"
    Require-File $ServerProject "QuickSell server project"
    Require-File $HelperProject "QuickSell runtime helper project"
    Require-File $PatcherProject "QuickSell binary patcher project"
    Require-File $ConfigJson "QuickSell config.json"

    Write-Host "Building QuickSell for SPT 5.0.0..." -ForegroundColor Cyan
    Invoke-DotNet @("build", $ClientProject, "-c", "Release", "--nologo", "-p:DeployOnBuild=false")
    Invoke-DotNet @("build", $HelperProject, "-c", "Release", "--nologo")
    Invoke-DotNet @("build", $PatcherProject, "-c", "Release", "--nologo")
    Invoke-DotNet @("build", $ServerProject, "-c", "Release", "--nologo", "-p:DeployOnBuild=false")

    Require-File $ClientDll "Compiled QuickSell client DLL"
    Require-File $ServerDll "Compiled QuickSell server DLL"
    Require-File $HelperDll "Compiled runtime helper DLL"
    Require-File $PatcherDll "Compiled binary patcher"

    Write-Host "Inlining runtime helper into QuickSell.dll..." -ForegroundColor Cyan
    Invoke-DotNet @("--roll-forward", "Major", $PatcherDll, $ClientDll, $HelperDll)

    Write-Host "Verifying the final client assembly..." -ForegroundColor Cyan
    Invoke-DotNet @("--roll-forward", "Major", $PatcherDll, "--verify", $ClientDll, "5.0.0")

    if (Test-Path -LiteralPath $PackageRoot) {
        Remove-Item -LiteralPath $PackageRoot -Recurse -Force
    }
    if (-not (Test-Path -LiteralPath $OutputDirectory)) {
        New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
    }

    New-Item -ItemType Directory -Path $ClientPackage -Force | Out-Null
    New-Item -ItemType Directory -Path $ServerPackage -Force | Out-Null

    Copy-Item -LiteralPath $ClientDll -Destination (Join-Path $ClientPackage "QuickSell.dll") -Force
    Copy-Item -LiteralPath $ConfigJson -Destination (Join-Path $ClientPackage "config.json") -Force
    Copy-Item -LiteralPath $ServerDll -Destination (Join-Path $ServerPackage "BlackHawk.QuickSell.Server.dll") -Force

    $ClientDllCount = @(Get-ChildItem -LiteralPath $ClientPackage -Filter "*.dll" -File).Count
    if ($ClientDllCount -ne 1) {
        throw "The client package must contain exactly one DLL; found $ClientDllCount."
    }

    if (Test-Path -LiteralPath $ZipPath) {
        Remove-Item -LiteralPath $ZipPath -Force
    }

    Compress-Archive -Path (Join-Path $PackageRoot "*") -DestinationPath $ZipPath -CompressionLevel Optimal

    Write-Host ""
    Write-Host "BUILD SUCCESSFUL" -ForegroundColor Green
    Write-Host "Package folder: $PackageRoot"
    Write-Host "Package ZIP:    $ZipPath"
}
catch {
    Write-Host ""
    Write-Host "BUILD FAILED" -ForegroundColor Red
    Write-Host $_.Exception.Message -ForegroundColor Red
    $BuildExitCode = 1
}
finally {
    # Keep a manually opened Windows console visible, but never pause a CI runner.
    if (-not $env:GITHUB_ACTIONS) {
        Write-Host ""
        Read-Host "Press ENTER to close this window"
    }
}

if ($BuildExitCode -ne 0) {
    exit $BuildExitCode
}
