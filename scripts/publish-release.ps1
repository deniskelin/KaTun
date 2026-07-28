[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+(?:[-+][0-9A-Za-z.-]+)?$')]
    [string]$Version,
    [ValidateSet('win-x64')]
    [string]$RuntimeIdentifier = 'win-x64',
    [string]$OutputDirectory,
    [switch]$RequireInstaller
)

$ErrorActionPreference = 'Stop'

$repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $repositoryRoot 'artifacts\release'
} elseif (-not [IO.Path]::IsPathRooted($OutputDirectory)) {
    $OutputDirectory = Join-Path $repositoryRoot $OutputDirectory
}
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)

$artifactsRoot = [IO.Path]::GetFullPath((Join-Path $repositoryRoot 'artifacts'))
$artifactsPrefix = $artifactsRoot.TrimEnd(
    [IO.Path]::DirectorySeparatorChar,
    [IO.Path]::AltDirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
if (-not $OutputDirectory.Equals($artifactsRoot, [StringComparison]::OrdinalIgnoreCase) -and
    -not $OutputDirectory.StartsWith($artifactsPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'OutputDirectory must be located below the repository artifacts directory.'
}

$publishDirectory = Join-Path $artifactsRoot "publish\$RuntimeIdentifier"
$stagingRoot = Join-Path $artifactsRoot 'release-staging'
$commonDirectory = Join-Path $stagingRoot 'common'
$portableName = "AppTun-$Version-portable"
$portableDirectory = Join-Path $stagingRoot $portableName
$portableArchive = Join-Path $OutputDirectory "$portableName.zip"
$numericVersion = [regex]::Match($Version, '^[0-9]+\.[0-9]+\.[0-9]+').Value

foreach ($path in @($publishDirectory, $stagingRoot)) {
    if (Test-Path -LiteralPath $path) {
        Remove-Item -LiteralPath $path -Recurse -Force
    }
}
New-Item -ItemType Directory -Path $publishDirectory, $commonDirectory, $portableDirectory, $OutputDirectory -Force | Out-Null

$requiredVendorFiles = @(
    'vendor\netfilter\x64\README.txt',
    'vendor\netfilter\x64\nfapi.dll',
    'vendor\netfilter\x64\app_tun_nf.sys'
)
foreach ($relativePath in $requiredVendorFiles) {
    if (-not (Test-Path -LiteralPath (Join-Path $repositoryRoot $relativePath) -PathType Leaf)) {
        throw "Required release file is missing: $relativePath"
    }
}

& dotnet publish (Join-Path $repositoryRoot 'src\AppTun.WinUI\AppTun.WinUI.csproj') `
    --configuration Release `
    --runtime $RuntimeIdentifier `
    --self-contained true `
    --output $publishDirectory `
    -p:Version=$Version `
    -p:AssemblyVersion="$numericVersion.0" `
    -p:FileVersion="$numericVersion.0" `
    -p:PublishSingleFile=true `
    -p:DebugType=None `
    -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

$payload = [ordered]@{
    'AppTun.exe' = Join-Path $publishDirectory 'AppTun.exe'
    'Assets\AppTun.ico' = Join-Path $repositoryRoot 'src\AppTun.WinUI\Assets\AppTun.ico'
    'vendor\netfilter\x64\README.txt' = Join-Path $repositoryRoot 'vendor\netfilter\x64\README.txt'
    'vendor\netfilter\x64\nfapi.dll' = Join-Path $repositoryRoot 'vendor\netfilter\x64\nfapi.dll'
    'vendor\netfilter\x64\app_tun_nf.sys' = Join-Path $repositoryRoot 'vendor\netfilter\x64\app_tun_nf.sys'
}
foreach ($relativePath in $payload.Keys) {
    $source = $payload[$relativePath]
    if (-not (Test-Path -LiteralPath $source -PathType Leaf)) {
        throw "Published payload is missing: $relativePath"
    }
    $destination = Join-Path $commonDirectory $relativePath
    New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
    Copy-Item -LiteralPath $source -Destination $destination -Force
}

Copy-Item -Path (Join-Path $commonDirectory '*') -Destination $portableDirectory -Recurse -Force
Copy-Item -LiteralPath (Join-Path $repositoryRoot 'packaging\portable\README.txt') `
    -Destination (Join-Path $portableDirectory 'README.txt') -Force
New-Item -ItemType File -Path (Join-Path $portableDirectory 'portable.flag') -Force | Out-Null

if (Test-Path -LiteralPath $portableArchive) {
    Remove-Item -LiteralPath $portableArchive -Force
}
Compress-Archive -LiteralPath $portableDirectory -DestinationPath $portableArchive -CompressionLevel Optimal

$innoCompiler = Get-Command ISCC.exe -ErrorAction SilentlyContinue
$innoCompilerPath = if ($null -ne $innoCompiler) { $innoCompiler.Source } else { $null }
if ([string]::IsNullOrWhiteSpace($innoCompilerPath)) {
    $knownCompiler = Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'
    if (Test-Path -LiteralPath $knownCompiler -PathType Leaf) {
        $innoCompilerPath = $knownCompiler
    }
}

$installerPath = Join-Path $OutputDirectory "AppTun-$Version-setup.exe"
if (-not [string]::IsNullOrWhiteSpace($innoCompilerPath)) {
    & $innoCompilerPath `
        "/DAppVersion=$Version" `
        "/DSourceDir=$commonDirectory" `
        "/DOutputDir=$OutputDirectory" `
        (Join-Path $repositoryRoot 'packaging\installer\AppTun.iss')
    if ($LASTEXITCODE -ne 0) {
        throw "Inno Setup failed with exit code $LASTEXITCODE."
    }
    if (-not (Test-Path -LiteralPath $installerPath -PathType Leaf)) {
        throw "The installer was not created: $installerPath"
    }
} elseif ($RequireInstaller) {
    throw 'Inno Setup 6 was not found, but -RequireInstaller was specified.'
} else {
    Write-Warning 'Inno Setup 6 was not found. The portable archive was created; installer generation was skipped.'
}

Write-Host "Portable: $portableArchive"
if (Test-Path -LiteralPath $installerPath -PathType Leaf) {
    Write-Host "Installer: $installerPath"
}
