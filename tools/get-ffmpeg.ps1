# Downloads the pinned FFmpeg build named in tools\ffmpeg.json, checks its SHA-256 and puts
# ffmpeg.exe, ffprobe.exe and the licence in tools\ffmpeg\. The app never uses a copy found on PATH.
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$pin = Get-Content (Join-Path $here 'ffmpeg.json') -Raw | ConvertFrom-Json
$dest = Join-Path $here 'ffmpeg'
$tmp = Join-Path ([IO.Path]::GetTempPath()) ("ats-ffmpeg-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force $tmp, $dest | Out-Null
try {
    $zip = Join-Path $tmp 'ffmpeg.zip'
    Write-Host "Downloading FFmpeg $($pin.version)..."
    Invoke-WebRequest -Uri $pin.download -OutFile $zip -UseBasicParsing
    $hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($hash -ne $pin.zipSha256) {
        throw "The download doesn't match tools\ffmpeg.json (got $hash). The release may have moved on: pin the new build on purpose, or download the archived $($pin.version) build."
    }
    Expand-Archive $zip (Join-Path $tmp 'x')
    $dir = (Get-ChildItem (Join-Path $tmp 'x') -Directory)[0].FullName
    Copy-Item (Join-Path $dir 'bin\ffmpeg.exe'), (Join-Path $dir 'bin\ffprobe.exe'), (Join-Path $dir 'LICENSE') $dest -Force
    foreach ($exe in 'ffmpeg', 'ffprobe') {
        $h = (Get-FileHash (Join-Path $dest "$exe.exe") -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($h -ne $pin."$($exe)Sha256") { throw "$exe.exe doesn't match tools\ffmpeg.json." }
    }
    Write-Host "FFmpeg $($pin.version) is in $dest"
}
finally { Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue }
