# Holt ffmpeg.exe (Gyan-Build 9.0.2 "essentials", GPLv3) in den Programmordner.
# Die Datei liegt nicht im Repository, weil GitHub nur Dateien bis 100 MiB annimmt.
# Version und SHA-256 sind fest: FFmpeg 9 kontrolliert HTTPS-Zertifikate von sich aus.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$url = 'https://github.com/GyanD/codexffmpeg/releases/download/9.0.2/ffmpeg-9.0.2-essentials_build.zip'
$entryName = 'ffmpeg-9.0.2-essentials_build/bin/ffmpeg.exe'
$expected = '3256173f3f8bffd7df12227c68adf68025edb1832273a9530688a7bb1ed8edec'
$target = Join-Path $PSScriptRoot 'ffmpeg.exe'

if ((Test-Path -LiteralPath $target) -and
    (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -eq $expected) {
    Write-Host 'ffmpeg.exe ist bereits vorhanden.'
    return
}

[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = Join-Path ([IO.Path]::GetTempPath()) ('ffmpeg-' + [Guid]::NewGuid().ToString('N') + '.zip')
$temporary = $target + '.part'
try {
    Write-Host 'FFmpeg 9.0.2 wird heruntergeladen (rund 110 MB) ...'
    Invoke-WebRequest -Uri $url -OutFile $zip -UseBasicParsing
    $archive = [IO.Compression.ZipFile]::OpenRead($zip)
    try {
        $entry = $archive.GetEntry($entryName)
        if ($null -eq $entry) { throw 'ffmpeg.exe fehlt im heruntergeladenen Archiv.' }
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $temporary, $true)
    }
    finally { $archive.Dispose() }
    if ((Get-FileHash -LiteralPath $temporary -Algorithm SHA256).Hash -ne $expected) {
        throw 'Der SHA-256-Wert von ffmpeg.exe stimmt nicht. Die Datei wurde verworfen.'
    }
    Move-Item -LiteralPath $temporary -Destination $target -Force
    Write-Host 'ffmpeg.exe wurde im Programmordner abgelegt.'
}
finally {
    foreach ($file in $zip, $temporary) {
        if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file -Force }
    }
}
