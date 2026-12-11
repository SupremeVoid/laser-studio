# Renders assets/icon.svg with headless Chrome and packs assets/icon.ico (16-256 px, PNG entries).
param([string]$Chrome = "$env:ProgramFiles\Google\Chrome\Application\chrome.exe")
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$root = Split-Path $PSScriptRoot -Parent
$svg = Join-Path $root 'assets\icon.svg'
$png = Join-Path $root 'assets\icon-256.png'
$prof = Join-Path $env:TEMP 'laserstudio-icon-chrome'
$url = 'file:///' + ($svg -replace '\\', '/' -replace ' ', '%20')
$args = @('--headless=new', '--disable-gpu', '--hide-scrollbars', '--window-size=256,256', '--default-background-color=00000000',
          "--user-data-dir=`"$prof`"", "--screenshot=`"$png`"", $url)
Start-Process -FilePath $Chrome -ArgumentList $args -Wait -WindowStyle Hidden
if (-not (Test-Path $png)) { throw "Chrome did not render $png" }
$src = [System.Drawing.Image]::FromFile($png)
$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$blobs = foreach ($s in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.InterpolationMode = 'HighQualityBicubic'; $g.SmoothingMode = 'HighQuality'; $g.PixelOffsetMode = 'HighQuality'
    $g.DrawImage($src, 0, 0, $s, $s); $g.Dispose()
    $ms = New-Object System.IO.MemoryStream; $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
    , $ms.ToArray()
}
$src.Dispose()
$out = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter $out
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $b = $blobs[$i]
    $w.Write([byte]($s % 256)); $w.Write([byte]($s % 256)); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$b.Length); $w.Write([uint32]$offset)
    $offset += $b.Length
}
foreach ($b in $blobs) { $w.Write($b) }
[System.IO.File]::WriteAllBytes((Join-Path $root 'assets\icon.ico'), $out.ToArray())
"wrote assets\icon.ico ($($sizes -join ', ') px)"
