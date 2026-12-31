# Builds artifacts\ATS-Encoder-Setup-<version>.exe: publishes the app with .NET included, then packs it with the
# Inno Setup version named in tools\innosetup.json (downloaded once into tools\innosetup\, not installed).
# The version comes from src\Directory.Build.props.
param([string]$ReleaseDate = (Get-Date -Format 'yyyy-MM-dd'))
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root 'artifacts'
$app = Join-Path $out 'app'
$version = ([xml](Get-Content (Join-Path $root 'src\Directory.Build.props') -Raw)).Project.PropertyGroup.Version

$pin = Get-Content (Join-Path $PSScriptRoot 'ffmpeg.json') -Raw | ConvertFrom-Json
foreach ($exe in 'ffmpeg', 'ffprobe') {
    $file = Join-Path $PSScriptRoot "ffmpeg\$exe.exe"
    if (-not (Test-Path $file)) { throw "$file is missing. Run tools\get-ffmpeg.ps1 first." }
    if ((Get-FileHash $file -Algorithm SHA256).Hash -ne $pin."$($exe)Sha256") { throw "$exe.exe doesn't match tools\ffmpeg.json." }
}

$inno = Get-Content (Join-Path $PSScriptRoot 'innosetup.json') -Raw | ConvertFrom-Json
$innoDir = Join-Path $PSScriptRoot "innosetup\$($inno.version)"
$iscc = Join-Path $innoDir 'tools\ISCC.exe'
if (-not (Test-Path $iscc)) {
    New-Item -ItemType Directory -Force $innoDir | Out-Null
    $zip = Join-Path $innoDir 'innosetup.zip'
    Write-Host "Downloading Inno Setup $($inno.version)..."
    Invoke-WebRequest -Uri $inno.download -OutFile $zip -UseBasicParsing
    if ((Get-FileHash $zip -Algorithm SHA256).Hash -ne $inno.sha256) { Remove-Item $zip; throw "The download doesn't match tools\innosetup.json." }
    Expand-Archive $zip $innoDir -Force
    Remove-Item $zip
}

if (Test-Path $app) { Remove-Item -Recurse -Force $app } # nothing left over from an earlier build
& dotnet publish (Join-Path $root 'src\AtsEncoder.App') -c Release -r win-x64 --self-contained -o $app "-p:ReleaseDate=$ReleaseDate" --nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw 'Publishing the app failed.' }
$stamped = (Get-Item (Join-Path $app 'ATSEncoder.exe')).VersionInfo.ProductVersion
if (-not $stamped.StartsWith($version)) { throw "The app says version $stamped, not $version." }

& $iscc /Qp "/DAppVersion=$version" "/DSourceDir=$app" "/DOutputDir=$out" (Join-Path $root 'installer\AtsEncoder.iss')
if ($LASTEXITCODE -ne 0) { throw 'Building the installer failed.' }
$setup = Get-Item (Join-Path $out "ATS-Encoder-Setup-$version.exe")
Write-Host ("{0}  {1:N0} MB  SHA-256 {2}" -f $setup.FullName, ($setup.Length / 1MB), (Get-FileHash $setup -Algorithm SHA256).Hash.ToLowerInvariant())
