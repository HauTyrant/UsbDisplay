# Sinh icon launcher Android (VectorDrawable) từ cùng hình học với assets\logo.svg.
# Chạy: powershell -ExecutionPolicy Bypass -File assets\make-android-icons.ps1
$ErrorActionPreference = "Stop"
$res = Join-Path $PSScriptRoot "..\android\app\src\main\res"
$inv = [Globalization.CultureInfo]::InvariantCulture
function F($v) { ([double]$v).ToString("0.###", $inv) }
function RR($x, $y, $w, $h, $r) {
    if ($r -le 0) { return "M$(F $x),$(F $y)h$(F $w)v$(F $h)h$(F (-$w))z" }
    "M$(F ($x+$r)),$(F $y)h$(F ($w-2*$r))a$(F $r),$(F $r) 0 0 1 $(F $r),$(F $r)v$(F ($h-2*$r))a$(F $r),$(F $r) 0 0 1 $(F (-$r)),$(F $r)h$(F (-($w-2*$r)))a$(F $r),$(F $r) 0 0 1 $(F (-$r)),$(F (-$r))v$(F (-($h-2*$r)))a$(F $r),$(F $r) 0 0 1 $(F $r),$(F (-$r))z"
}
function Solid($d, $color) { "        <path android:pathData=`"$d`" android:fillColor=`"$color`"/>" }
function Grad($d, $x1, $y1, $x2, $y2, $c1, $c2) {
@"
        <path android:pathData="$d">
            <aapt:attr name="android:fillColor">
                <gradient android:type="linear" android:startX="$(F $x1)" android:startY="$(F $y1)" android:endX="$(F $x2)" android:endY="$(F $y2)" android:startColor="$c1" android:endColor="$c2"/>
            </aapt:attr>
        </path>
"@
}

$fg = @(
    "        <path android:pathData=`"M47,67.5C47,78 69,79 69,71`" android:strokeColor=`"#FFFFFF`" android:strokeWidth=`"2.6`" android:strokeLineCap=`"round`"/>"
    Solid (RR 27 33 40 27 3) "#FFFFFF"
    Grad (RR 30 36 34 21 1.2) 30 36 64 57 "#FF1E3A8A" "#FF1D4ED8"
    Solid (RR 44.5 60 5 5 0) "#FFFFFF"
    Solid (RR 39 64.5 16 3 1.5) "#FFFFFF"
    Solid (RR 50.5 45.5 33 24 4.5) "#1E40AF"
    Solid (RR 53 48 28 19 3) "#FFFFFF"
    Grad (RR 55.5 50.5 23 14 1) 55.5 50.5 78.5 64.5 "#FF1E3A8A" "#FF1D4ED8"
    Solid (RR 33 40 14 9 1) "#67E8F9"
    Solid (RR 58 53 12 7 1) "#D967E8F9"
) -join "`n"

$head = '<?xml version="1.0" encoding="utf-8"?>
<vector xmlns:android="http://schemas.android.com/apk/res/android"
    xmlns:aapt="http://schemas.android.com/aapt"
    android:width="108dp" android:height="108dp"
    android:viewportWidth="108" android:viewportHeight="108">'

function Write-Res($rel, $text) {
    $p = Join-Path $res $rel
    New-Item -ItemType Directory -Force (Split-Path $p) | Out-Null
    [IO.File]::WriteAllText($p, $text, (New-Object Text.UTF8Encoding $false))
}

# Adaptive icon (Android 8+): lớp nền gradient + lớp hình (thu nhỏ để nằm trong vùng an toàn 66dp)
Write-Res "drawable\ic_launcher_background.xml" ($head + "`n" + (Grad "M0,0h108v108h-108z" 0 0 108 108 "#FF2563EB" "#FF06B6D4") + "</vector>`n")
Write-Res "drawable\ic_launcher_foreground.xml" ($head + "`n    <group android:pivotX=`"54`" android:pivotY=`"54`" android:scaleX=`"0.9`" android:scaleY=`"0.9`">`n" + $fg + "`n    </group>`n</vector>`n")
$adaptive = '<?xml version="1.0" encoding="utf-8"?>
<adaptive-icon xmlns:android="http://schemas.android.com/apk/res/android">
    <background android:drawable="@drawable/ic_launcher_background"/>
    <foreground android:drawable="@drawable/ic_launcher_foreground"/>
</adaptive-icon>
'
Write-Res "mipmap-anydpi-v26\ic_launcher.xml" $adaptive
Write-Res "mipmap-anydpi-v26\ic_launcher_round.xml" $adaptive

# Android 7.x: icon vector dạng ô bo góc như logo.svg
$legacyBg = Grad (RR 4 4 100 100 24) 0 0 108 108 "#FF2563EB" "#FF06B6D4"
$legacy = $head + "`n" + $legacyBg + "    <group android:pivotX=`"54`" android:pivotY=`"54`" android:scaleX=`"1.32`" android:scaleY=`"1.32`">`n" + $fg + "`n    </group>`n</vector>`n"
Write-Res "drawable\ic_launcher_legacy.xml" $legacy
$alias = '<?xml version="1.0" encoding="utf-8"?>
<layer-list xmlns:android="http://schemas.android.com/apk/res/android">
    <item android:drawable="@drawable/ic_launcher_legacy"/>
</layer-list>
'
Write-Res "mipmap\ic_launcher.xml" $alias
Write-Res "mipmap\ic_launcher_round.xml" $alias
"OK -> $res"
