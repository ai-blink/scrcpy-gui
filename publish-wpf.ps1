[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'src\ScrcpyGui\ScrcpyGui.csproj'
$output = Join-Path $PSScriptRoot 'app'

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw '.NET 10 SDK를 찾지 못했습니다. https://dotnet.microsoft.com/download/dotnet/10.0 에서 설치한 뒤 다시 실행하세요.'
}

$apk = Join-Path $PSScriptRoot 'app\android\BlinkLink-0.5.0-debug.apk'
if (!(Test-Path -LiteralPath $apk)) {
    if (!$env:BLINKLINK_KEYSTORE) {
        throw "동봉할 Blink Link APK가 없습니다: $apk`n공개 릴리스의 BlinkLink-0.5.0-debug.apk를 그 위치에 두거나, 서명 키(BLINKLINK_KEYSTORE 등)를 지정해 android\build.ps1로 만드세요. 자세한 내용은 android/README.md의 «빌드 및 검사»에 있습니다."
    }
    & (Join-Path $PSScriptRoot 'android\build.ps1')
    if (!(Test-Path -LiteralPath $apk)) { throw 'Blink Link APK를 만들지 못했습니다. Android SDK/JDK 경로를 확인하세요.' }
}
& dotnet publish $project -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    --output $output --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "빌드 완료: $output\ScrcpyGui.exe"
