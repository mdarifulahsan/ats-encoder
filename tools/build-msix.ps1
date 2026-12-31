# Builds artifacts\ATS-Encoder-<version>-x64.msix: publishes the app with .NET included, makes the package's logos from
# AppIcon.png, fills in installer\msix\AppxManifest.xml, and packs it with the Windows SDK tools named in
# tools\msix-tools.json (downloaded once into tools\msix-tools\, not installed). The version comes from
# src\Directory.Build.props.
#
# For the Microsoft Store, pass the values Partner Center shows under Product identity, and -DisplayName if the
# reserved app name isn't exactly 'ATS Encoder' (the package's name must match it). The package is left
# unsigned, because the Store signs what you upload:
#   tools\build-msix.ps1 -IdentityName 12345Name.AtsEncoder -Publisher 'CN=...' -PublisherDisplayName 'Your name'
#
# With the defaults, the package is for testing on this computer. Windows won't install a desktop app's package
# unsigned, so it is signed with a self-signed "CN=ATS Encoder Test" certificate (made once in your personal
# certificate store) and the certificate is saved next to it as ATS-Encoder-Test.cer. Trust that once, from an
# administrator PowerShell:
#   Import-Certificate artifacts\ATS-Encoder-Test.cer -CertStoreLocation Cert:\LocalMachine\TrustedPeople
# then install by double-clicking the .msix, or with Add-AppxPackage artifacts\ATS-Encoder-<version>-x64.msix
param(
    [string]$IdentityName = 'AtsEncoder.Test',
    [string]$Publisher = 'CN=ATS Encoder Test',
    [string]$DisplayName = 'ATS Encoder',
    [string]$PublisherDisplayName = 'ATS Encoder',
    [string]$ReleaseDate = (Get-Date -Format 'yyyy-MM-dd')
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root 'artifacts'
$stage = Join-Path $out 'msix'
$app = Join-Path $stage 'app'
$version = ([xml](Get-Content (Join-Path $root 'src\Directory.Build.props') -Raw)).Project.PropertyGroup.Version

$pin = Get-Content (Join-Path $PSScriptRoot 'ffmpeg.json') -Raw | ConvertFrom-Json
foreach ($exe in 'ffmpeg', 'ffprobe') {
    $file = Join-Path $PSScriptRoot "ffmpeg\$exe.exe"
    if (-not (Test-Path $file)) { throw "$file is missing. Run tools\get-ffmpeg.ps1 first." }
    if ((Get-FileHash $file -Algorithm SHA256).Hash -ne $pin."$($exe)Sha256") { throw "$exe.exe doesn't match tools\ffmpeg.json." }
}

$sdk = Get-Content (Join-Path $PSScriptRoot 'msix-tools.json') -Raw | ConvertFrom-Json
$sdkDir = Join-Path $PSScriptRoot "msix-tools\$($sdk.version)"
$bin = Join-Path $sdkDir $sdk.bin
if (-not (Test-Path (Join-Path $bin 'makeappx.exe'))) {
    New-Item -ItemType Directory -Force $sdkDir | Out-Null
    $zip = Join-Path $sdkDir 'buildtools.zip'
    Write-Host "Downloading the Windows SDK build tools $($sdk.version)..."
    Invoke-WebRequest -Uri $sdk.download -OutFile $zip -UseBasicParsing
    if ((Get-FileHash $zip -Algorithm SHA256).Hash -ne $sdk.sha256) { Remove-Item $zip; throw "The download doesn't match tools\msix-tools.json." }
    Expand-Archive $zip $sdkDir -Force
    Remove-Item $zip
}

if (Test-Path $stage) { Remove-Item -Recurse -Force $stage } # nothing left over from an earlier build
& dotnet publish (Join-Path $root 'src\AtsEncoder.App') -c Release -r win-x64 --self-contained -o $app "-p:ReleaseDate=$ReleaseDate" --nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw 'Publishing the app failed.' }
$stamped = (Get-Item (Join-Path $app 'ATSEncoder.exe')).VersionInfo.ProductVersion
if (-not $stamped.StartsWith($version)) { throw "The app says version $stamped, not $version." }
Get-ChildItem $app -Recurse -Filter *.pdb | Remove-Item
New-Item -ItemType Directory -Force (Join-Path $app 'licenses') | Out-Null
Copy-Item (Join-Path $root 'LICENSE') (Join-Path $app 'licenses\ATS-Encoder-LICENSE.txt')

# The manifest and logos are indexed in their own folder, so makepri doesn't walk the whole app.
$res = Join-Path $stage 'resources'
$assets = Join-Path $res 'Assets'
New-Item -ItemType Directory -Force $assets | Out-Null
$manifest = Get-Content (Join-Path $root 'installer\msix\AppxManifest.xml') -Raw
$manifest = $manifest.Replace('{{IdentityName}}', $IdentityName).Replace('{{Version}}', "$version.0") # the Store requires a 0 fourth part
$manifest = $manifest.Replace('{{Publisher}}', [Security.SecurityElement]::Escape($Publisher))
$manifest = $manifest.Replace('{{PublisherDisplayName}}', [Security.SecurityElement]::Escape($PublisherDisplayName))
$manifest = $manifest.Replace('{{DisplayName}}', [Security.SecurityElement]::Escape($DisplayName))
[IO.File]::WriteAllText((Join-Path $res 'AppxManifest.xml'), $manifest, [Text.UTF8Encoding]::new($false))

Add-Type -AssemblyName System.Drawing
$icon = [Drawing.Image]::FromFile((Join-Path $root 'src\AtsEncoder.App\Assets\AppIcon.png'))
function Save-Logo([string]$name, [int]$size, [double]$fill = 1.0) {
    $bmp = New-Object Drawing.Bitmap $size, $size
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.InterpolationMode = 'HighQualityBicubic'; $g.PixelOffsetMode = 'HighQuality'; $g.SmoothingMode = 'HighQuality'
    $inner = [int][Math]::Round($size * $fill); $at = [int](($size - $inner) / 2)
    $g.DrawImage($icon, $at, $at, $inner, $inner)
    $g.Dispose()
    $bmp.Save((Join-Path $assets $name), [Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
}
try {
    foreach ($scale in 100, 200) {
        Save-Logo "Square44x44Logo.scale-$scale.png" (44 * $scale / 100)
        Save-Logo "Square150x150Logo.scale-$scale.png" (150 * $scale / 100) 0.6 # a tile shows the icon with a margin
        Save-Logo "StoreLogo.scale-$scale.png" (50 * $scale / 100)
    }
    # Start menu, taskbar and Explorer pick these by pixel size; "unplated" means drawn without a coloured plate.
    foreach ($px in 16, 20, 24, 32, 48, 256) {
        Save-Logo "Square44x44Logo.targetsize-$px.png" $px
        Save-Logo "Square44x44Logo.targetsize-${px}_altform-unplated.png" $px
        Save-Logo "Square44x44Logo.targetsize-${px}_altform-lightunplated.png" $px
    }
} finally { $icon.Dispose() }

$makepri = Join-Path $bin 'makepri.exe'
$priConfig = Join-Path $stage 'priconfig.xml'
& $makepri createconfig /cf $priConfig /dq en-US /pv 10.0.0 /o | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'makepri createconfig failed.' }
& $makepri new /pr $res /cf $priConfig /mn (Join-Path $res 'AppxManifest.xml') /of (Join-Path $res 'resources.pri') /o | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'makepri new failed.' }
Copy-Item (Join-Path $res '*') $app -Recurse -Force

$package = Join-Path $out "ATS-Encoder-$version-x64.msix"
& (Join-Path $bin 'makeappx.exe') pack /d $app /p $package /o | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'makeappx pack failed.' }
if ($Publisher -eq 'CN=ATS Encoder Test') {
    $cert = Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Subject -eq $Publisher -and $_.NotAfter -gt (Get-Date) } | Select-Object -First 1
    if (-not $cert) {
        # Code signing use (1.3.6.1.5.5.7.3.3), not a certificate authority: it can sign packages and nothing else.
        $cert = New-SelfSignedCertificate -Type Custom -Subject $Publisher -KeyUsage DigitalSignature -FriendlyName 'ATS Encoder test package signing' `
            -CertStoreLocation Cert:\CurrentUser\My -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}') -NotAfter (Get-Date).AddYears(3)
    }
    Export-Certificate -Cert $cert -FilePath (Join-Path $out 'ATS-Encoder-Test.cer') | Out-Null
    & (Join-Path $bin 'signtool.exe') sign /fd SHA256 /sha1 $cert.Thumbprint /s My /q $package | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Signing the test package failed.' }
}
$msix = Get-Item $package
Write-Host ("{0}  {1:N0} MB  SHA-256 {2}" -f $msix.FullName, ($msix.Length / 1MB), (Get-FileHash $msix -Algorithm SHA256).Hash.ToLowerInvariant())
