# Render assets\logo.svg bang Microsoft Edge (headless) roi dong goi thanh pc\app.ico (16..256 px) + assets\logo-512.png.
# Chay: powershell -ExecutionPolicy Bypass -File assets\make-pc-icon.ps1
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing
$root = Split-Path $PSScriptRoot
$edge = @("${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe", "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe") |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $edge) { throw "Khong tim thay msedge.exe" }

$tmp = Join-Path ([IO.Path]::GetTempPath()) ("usbdisplay-icon-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory $tmp | Out-Null
$svg = [IO.File]::ReadAllText((Join-Path $PSScriptRoot "logo.svg"))

function Render([int]$size) {
    $html = Join-Path $tmp "r$size.html"
    $png = Join-Path $tmp "r$size.png"
    $s = $svg -replace 'width="512" height="512"', "width=`"$size`" height=`"$size`""
    [IO.File]::WriteAllText($html, "<html><body style='margin:0;background:transparent'>$s</body></html>")
    $p = Start-Process $edge -ArgumentList @("--headless=new", "--disable-gpu", "--hide-scrollbars",
        "--user-data-dir=`"$tmp\profile`"", "--default-background-color=00000000",
        "--window-size=$size,$size", "--screenshot=`"$png`"", "`"file:///$($html.Replace('\','/'))`"") -PassThru -WindowStyle Hidden
    $p.WaitForExit(30000) | Out-Null
    if (-not (Test-Path $png)) { throw "Render $size px that bai" }
    $png
}

# Kich thuoc lon render 1 lan roi thu nho; kich thuoc nho render truc tiep (vector -> net hon)
$big = Render 512
Copy-Item $big (Join-Path $PSScriptRoot "logo-512.png") -Force
$sizes = 16, 20, 24, 32, 40, 48, 64, 96, 128, 256
$entries = foreach ($sz in $sizes) {
    $srcPath = if ($sz -le 64) { Render $sz } else { $big }
    $src = [Drawing.Image]::FromFile($srcPath)
    $bmp = New-Object Drawing.Bitmap $sz, $sz, ([Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.CompositingQuality = [Drawing.Drawing2D.CompositingQuality]::HighQuality
    $g.Clear([Drawing.Color]::Transparent)
    $g.DrawImage($src, 0, 0, $sz, $sz)
    $g.Dispose(); $src.Dispose()
    $ms = New-Object IO.MemoryStream
    if ($sz -ge 256) {
        # 256 px: PNG (gon); Windows Vista+ doc duoc
        $bmp.Save($ms, [Drawing.Imaging.ImageFormat]::Png)
    } else {
        # Cac co nho: DIB 32-bit BGRA co dien (moi trinh doc ICO deu ho tro, ke ca System.Drawing.Icon)
        $bw = New-Object IO.BinaryWriter $ms
        $bw.Write([uint32]40); $bw.Write([int32]$sz); $bw.Write([int32]($sz * 2)); $bw.Write([uint16]1); $bw.Write([uint16]32)
        $bw.Write([uint32]0); $bw.Write([uint32]($sz * $sz * 4)); $bw.Write([int32]0); $bw.Write([int32]0); $bw.Write([uint32]0); $bw.Write([uint32]0)
        $rect = New-Object Drawing.Rectangle 0, 0, $sz, $sz
        $bd = $bmp.LockBits($rect, [Drawing.Imaging.ImageLockMode]::ReadOnly, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $px = New-Object byte[] ($bd.Stride * $sz)
        [Runtime.InteropServices.Marshal]::Copy($bd.Scan0, $px, 0, $px.Length)
        $bmp.UnlockBits($bd)
        for ($y = $sz - 1; $y -ge 0; $y--) { $bw.Write($px, $y * $bd.Stride, $sz * 4) }   # tu duoi len
        $maskRow = [int]([Math]::Ceiling($sz / 32.0) * 4)
        $bw.Write((New-Object byte[] ($maskRow * $sz)))                                   # AND mask = 0 (dung alpha)
        $bw.Flush()
    }
    $bmp.Dispose()
    [pscustomobject]@{ Size = $sz; Data = $ms.ToArray() }
}

# ICO: ICONDIR + ICONDIRENTRY[] + anh PNG (Windows Vista+ ho tro PNG trong ICO)
$out = Join-Path $root "pc\app.ico"
$fs = [IO.File]::Create($out)
$w = New-Object IO.BinaryWriter $fs
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$entries.Count)
$offset = 6 + 16 * $entries.Count
foreach ($e in $entries) {
    $d = if ($e.Size -ge 256) { 0 } else { $e.Size }
    $w.Write([byte]$d); $w.Write([byte]$d); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$e.Data.Length); $w.Write([uint32]$offset)
    $offset += $e.Data.Length
}
foreach ($e in $entries) { $w.Write($e.Data) }
$w.Close()
Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
"OK -> $out ($((Get-Item $out).Length) bytes)"
