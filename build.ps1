# Build cả 2 app và gom vào thư mục dist\
#   powershell -ExecutionPolicy Bypass -File build.ps1
# Cần: .NET SDK 8+ ; JDK 17+ và Android SDK (ANDROID_HOME hoặc android\local.properties).
# Nếu máy có Unity (module Android) script sẽ tự dùng .NET SDK / OpenJDK / Android SDK đi kèm Unity.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$dist = Join-Path $root 'dist'

function Find-Unity {
    $hubs = @("$env:ProgramFiles\Unity\Hub\Editor")
    $sec = Join-Path $env:APPDATA 'UnityHub\secondaryInstallPath.json'
    if (Test-Path $sec) { $p = (Get-Content $sec -Raw | ConvertFrom-Json); if ($p) { $hubs += $p } }
    foreach ($h in $hubs) {
        if (-not (Test-Path $h)) { continue }
        Get-ChildItem $h -Directory | Sort-Object Name -Descending | ForEach-Object {
            $d = Join-Path $_.FullName 'Editor\Data'
            if (Test-Path "$d\PlaybackEngines\AndroidPlayer\SDK") { return $d }
        }
    }
}
$unity = Find-Unity | Select-Object -First 1

# ---------- .NET ----------
$dotnet = 'dotnet'
$hasSdk = $false
try { $hasSdk = [bool]((& dotnet --list-sdks) 2>$null) } catch {}
if (-not $hasSdk -and $unity) { $dotnet = "$unity\DotNetSdk\dotnet.exe" }
Write-Host "== PC app ($dotnet)"
& $dotnet publish "$root\pc\UsbDisplay.csproj" -c Release -o $dist --nologo
if ($LASTEXITCODE) { throw 'Build PC thất bại' }

# ---------- Android ----------
$android = Join-Path $root 'android'
if (-not $env:JAVA_HOME -and $unity) { $env:JAVA_HOME = "$unity\PlaybackEngines\AndroidPlayer\OpenJDK" }
$lp = Join-Path $android 'local.properties'
if (-not (Test-Path $lp)) {
    $sdk = $env:ANDROID_HOME
    if (-not $sdk -and $unity) { $sdk = "$unity\PlaybackEngines\AndroidPlayer\SDK" }
    if (-not $sdk) { $sdk = "$env:LOCALAPPDATA\Android\Sdk" }
    "sdk.dir=$($sdk.Replace('\','/').Replace(':','\:'))" | Set-Content $lp -Encoding ascii
}
Write-Host "== Android app (JAVA_HOME=$env:JAVA_HOME)"
Push-Location $android
try {
    & .\gradlew.bat assembleRelease
    if ($LASTEXITCODE) { throw 'Build Android thất bại' }
} finally { Pop-Location }
Copy-Item "$android\app\build\outputs\apk\release\app-release.apk" "$dist\UsbDisplay.apk" -Force

# ---------- adb ----------
$adbSrc = $null
foreach ($c in @("$env:ANDROID_HOME\platform-tools", "$env:LOCALAPPDATA\Android\Sdk\platform-tools", "$unity\PlaybackEngines\AndroidPlayer\SDK\platform-tools")) {
    if ($c -and (Test-Path "$c\adb.exe")) { $adbSrc = $c; break }
}
if ($adbSrc) {
    New-Item -ItemType Directory -Force "$dist\platform-tools" | Out-Null
    Copy-Item "$adbSrc\adb.exe", "$adbSrc\AdbWinApi.dll", "$adbSrc\AdbWinUsbApi.dll" "$dist\platform-tools" -Force
}
Copy-Item "$root\README.md" $dist -Force
Write-Host "`nXong: $dist"
if (-not (Test-Path "$dist\ffmpeg.exe")) { Write-Host 'Nhớ đặt ffmpeg.exe (>= 6.1) vào thư mục dist.' -ForegroundColor Yellow }
