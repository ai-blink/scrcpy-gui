# 서명 키는 저장소 밖에서 받는다. 이 스크립트는 키를 만들거나 찾지 않고 비밀번호를 출력하지 않는다.
#   -KeyStore / BLINKLINK_KEYSTORE   키 저장소 파일 경로
#   -KeyAlias / BLINKLINK_KEY_ALIAS  키 별칭
#   BLINKLINK_KS_PASS, BLINKLINK_KEY_PASS  비밀번호(환경 변수로만 받는다. 키 비밀번호를 비우면 저장소 비밀번호를 쓴다)
# 키를 지정하지 않으면 서명하지 않은 APK까지만 만든다. 서명 안 한 APK는 휴대폰에 설치할 수 없다.
param(
    [string]$Sdk = "$PSScriptRoot\..\work\android-lab\sdk",
    [string]$JavaHome = "$PSScriptRoot\..\work\android-lab\jdk",
    [string]$KeyStore = $env:BLINKLINK_KEYSTORE,
    [string]$KeyAlias = $env:BLINKLINK_KEY_ALIAS
)
$ErrorActionPreference = 'Stop'
if ($KeyStore) {
    if (!(Test-Path -LiteralPath $KeyStore -PathType Leaf)) { throw "서명 키 파일을 찾지 못했습니다: $KeyStore" }
    if (!$KeyAlias) { throw '서명 키 별칭이 없습니다. -KeyAlias 또는 BLINKLINK_KEY_ALIAS를 지정하세요.' }
    if (!$env:BLINKLINK_KS_PASS) { throw '키 저장소 비밀번호가 없습니다. BLINKLINK_KS_PASS 환경 변수로 지정하세요.' }
    $KeyStore = (Resolve-Path -LiteralPath $KeyStore).Path
}
$Sdk = (Resolve-Path -LiteralPath $Sdk).Path
$JavaHome = (Resolve-Path -LiteralPath $JavaHome).Path
$env:JAVA_HOME = $JavaHome
$bt = Join-Path $Sdk 'build-tools\36.0.0'
$platform = Join-Path $Sdk 'platforms\android-36\android.jar'
$build = Join-Path $PSScriptRoot ('build\run-' + [Guid]::NewGuid().ToString('N'))
$out = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\app\android'))
New-Item -ItemType Directory -Force $build,"$build\classes","$build\dex","$build\tests",$out | Out-Null
function Invoke-Checked([string]$Exe, [string[]]$Arguments) {
    & $Exe @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Failed ($LASTEXITCODE): $Exe" }
}
$sources = @(Get-ChildItem -LiteralPath "$PSScriptRoot\src" -Recurse -Filter '*.java' | ForEach-Object FullName)
Invoke-Checked "$JavaHome\bin\javac.exe" (@('-encoding','UTF-8','-source','8','-target','8','-Xlint:-options','-classpath',$platform,'-d',"$build\classes") + $sources)
$testSources = @(Get-ChildItem -LiteralPath "$PSScriptRoot\tests" -Filter '*Test.java' | ForEach-Object FullName)
Invoke-Checked "$JavaHome\bin\javac.exe" (@('-encoding','UTF-8','-d',"$build\tests","$PSScriptRoot\src\kr\blinklabs\blinklink\RecoveryPolicy.java","$PSScriptRoot\src\kr\blinklabs\blinklink\RetryBudget.java","$PSScriptRoot\src\kr\blinklabs\blinklink\SpeechSessions.java") + $testSources)
Invoke-Checked "$JavaHome\bin\java.exe" @('-cp',"$build\tests",'RecoveryPolicyTest')
Invoke-Checked "$JavaHome\bin\java.exe" @('-cp',"$build\tests",'RetryBudgetTest')
Invoke-Checked "$JavaHome\bin\java.exe" @('-cp',"$build\tests",'SpeechSessionsTest')
Invoke-Checked "$bt\aapt2.exe" @('link','-I',$platform,'--manifest',"$PSScriptRoot\AndroidManifest.xml",'-o',"$build\base.apk")
$classes = @(Get-ChildItem -LiteralPath "$build\classes" -Recurse -Filter '*.class' | ForEach-Object FullName)
# Call D8 through Java to avoid cmd.exe argument limits and shell quoting.
Invoke-Checked "$JavaHome\bin\java.exe" (@('-cp',"$bt\lib\d8.jar",'com.android.tools.r8.D8','--lib',$platform,'--min-api','30','--output',"$build\dex") + $classes)
# 같은 소스에서 같은 APK가 나오도록 압축 항목의 시각을 고정한다.
Invoke-Checked "$JavaHome\bin\jar.exe" @('--update','--file',"$build\base.apk",'--date','2026-01-01T00:00:00Z','-C',"$build\dex",'classes.dex')
Invoke-Checked "$bt\zipalign.exe" @('-f','4',"$build\base.apk","$build\aligned.apk")
if (!$KeyStore) {
    $apk = Join-Path $out 'BlinkLink-0.5.0-unsigned.apk'
    Copy-Item -LiteralPath "$build\aligned.apk" -Destination $apk -Force
    Write-Warning '서명 키를 지정하지 않아 서명하지 않은 APK만 만들었습니다. 이 파일은 설치하거나 동봉할 수 없습니다. android/README.md의 «빌드 및 검사»를 참고해 -KeyStore와 -KeyAlias를 지정하세요.'
    Get-FileHash -LiteralPath $apk -Algorithm SHA256
    return
}
$apk = Join-Path $out 'BlinkLink-0.5.0-debug.apk'
$keyPass = if ($env:BLINKLINK_KEY_PASS) { 'env:BLINKLINK_KEY_PASS' } else { 'env:BLINKLINK_KS_PASS' }
Invoke-Checked "$JavaHome\bin\java.exe" @('-jar',"$bt\lib\apksigner.jar",'sign','--ks',$KeyStore,'--ks-key-alias',$KeyAlias,'--ks-pass','env:BLINKLINK_KS_PASS','--key-pass',$keyPass,'--out',$apk,"$build\aligned.apk")
# 인증서 SHA-256을 함께 보여 준다. 기존 설치 위에 덮으려면 앞 배포본의 값과 같아야 한다.
Invoke-Checked "$JavaHome\bin\java.exe" @('-jar',"$bt\lib\apksigner.jar",'verify','--verbose','--print-certs',$apk)
Get-FileHash -LiteralPath $apk -Algorithm SHA256
