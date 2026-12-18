param(
    [string]$DotnetExe = "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe",
    [string]$OutputDir = "$PSScriptRoot\..\publish\win-x64",
    [string]$Version = "",
    [switch]$SelfContained = $true,
    [switch]$SingleFile = $false
)

if (-not (Test-Path $DotnetExe)) {
    $DotnetExe = "dotnet"
}

$HostProj = Join-Path $PSScriptRoot "..\src\SignerBridge.Host\SignerBridge.Host.csproj"
$sc = if ($SelfContained) { "true" } else { "false" }
$sf = if ($SingleFile) { "true" } else { "false" }

$publishArgs = @(
    "publish", $HostProj,
    "-c", "Release",
    "-r", "win-x64",
    "--self-contained", $sc,
    "-p:PublishSingleFile=$sf",
    "-p:IncludeNativeLibrariesForSelfExtract=$sf",
    "-p:EnableCompressionInSingleFile=$sf",
    "-o", $OutputDir
)

if (-not [string]::IsNullOrWhiteSpace($Version)) {
    $cleanVer = $Version.Trim().TrimStart('v', 'V')
    $publishArgs += "-p:Version=$cleanVer"
    $publishArgs += "-p:AssemblyVersion=$cleanVer.0"
    $publishArgs += "-p:FileVersion=$cleanVer.0"
    $publishArgs += "-p:InformationalVersion=$cleanVer"
}

Write-Host "Publishing SignerBridge.Host (win-x64, SelfContained=$sc, SingleFile=$sf, Version=$Version) -> $OutputDir"
& $DotnetExe @publishArgs
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "Publish completed successfully."
