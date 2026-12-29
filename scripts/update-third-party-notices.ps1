# 배포본에 들어가는 외부 구성 요소의 라이선스 원문을 실제 NuGet 패키지에서 모아 THIRD-PARTY-NOTICES.txt를 만든다.
# -Check: 파일을 바꾸지 않고, 저장소의 파일이 지금 빌드에 들어갈 버전과 같은지만 확인한다.
[CmdletBinding()]
param([switch]$Check)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src\ScrcpyGui\ScrcpyGui.csproj'
$target = Join-Path $root 'THIRD-PARTY-NOTICES.txt'

& dotnet restore $project -r win-x64 --nologo --verbosity quiet
if ($LASTEXITCODE -ne 0) { throw 'NuGet 복원에 실패했습니다.' }
$runtimeVersion = (& dotnet msbuild $project -getProperty:BundledNETCoreAppPackageVersion).Trim()
$packages = ((& dotnet nuget locals global-packages --list) -replace '^global-packages:\s*', '').Trim()
$assets = Get-Content -LiteralPath (Join-Path $root 'src\ScrcpyGui\obj\project.assets.json') -Raw | ConvertFrom-Json -AsHashtable

function Read-Package([string]$Id, [string]$Version) {
    $folder = Join-Path $packages ($Id.ToLowerInvariant() + '\' + $Version)
    if (!(Test-Path -LiteralPath $folder)) { throw "패키지가 없습니다: $Id $Version. 먼저 publish-wpf.ps1을 실행하세요." }
    $metadata = ([xml](Get-Content -LiteralPath (Get-ChildItem -LiteralPath $folder -Filter '*.nuspec' | Select-Object -First 1).FullName -Raw)).package.metadata
    $texts = @(Get-ChildItem -LiteralPath $folder -File | Where-Object Name -Match '^(LICENSE|THIRD-PARTY-NOTICES)(\.(txt|md))?$' | Sort-Object Name)
    [pscustomobject]@{ Id = $metadata.id; Version = $Version; Copyright = [string]$metadata.copyright; LicenseUrl = [string]$metadata.licenseUrl; Texts = $texts }
}

$components = @(
    Read-Package 'Microsoft.NETCore.App.Runtime.win-x64' $runtimeVersion
    Read-Package 'Microsoft.WindowsDesktop.App.Runtime.win-x64' $runtimeVersion
)
$framework = @($assets.project.frameworks.Values)[0]
foreach ($item in @($framework.downloadDependencies | Where-Object name -EQ 'Microsoft.Windows.SDK.NET.Ref')) {
    $components += Read-Package $item.name ($item.version -replace '^\[([^,]+),.*$', '$1')
}
$runtimeTarget = $assets.targets[@($assets.targets.Keys | Where-Object { $_ -like '*/win-x64' })[0]]
foreach ($key in @($runtimeTarget.Keys | Sort-Object)) {
    if (!$runtimeTarget[$key].runtime) { continue }
    $parts = $key -split '/'
    $components += Read-Package $parts[0] $parts[1]
}

$line = '=' * 78
$text = [Text.StringBuilder]::new()
[void]$text.Append("scrcpyUI third-party notices`n`nThis program includes the components below. Their license texts are copied unchanged`nfrom the packages used to build it. scrcpy and adb are not included; the app downloads`nthem from the official scrcpy release (Apache-2.0, https://github.com/Genymobile/scrcpy).`n`n")
foreach ($component in $components) { [void]$text.Append("- $($component.Id) $($component.Version)`n") }
foreach ($component in $components) {
    [void]$text.Append("`n$line`n$($component.Id) $($component.Version)`n")
    if ($component.Copyright) { [void]$text.Append("$($component.Copyright)`n") }
    if ($component.LicenseUrl) { [void]$text.Append("License: $($component.LicenseUrl)`n") }
    if (!$component.Texts.Count) {
        if (!$component.LicenseUrl) { throw "라이선스 원문도 주소도 없는 패키지입니다: $($component.Id)" }
        [void]$text.Append("(The package does not contain a license file. The terms are at the address above.)`n")
    }
    foreach ($file in $component.Texts) {
        [void]$text.Append("$line`n`n[$($file.Name)]`n`n")
        [void]$text.Append(([IO.File]::ReadAllText($file.FullName) -replace "`r`n", "`n").TrimEnd() + "`n")
    }
}
$result = $text.ToString()
if ($Check) {
    if (!(Test-Path -LiteralPath $target)) { throw 'THIRD-PARTY-NOTICES.txt가 없습니다. scripts\update-third-party-notices.ps1을 실행하세요.' }
    if (([IO.File]::ReadAllText($target) -replace "`r`n", "`n") -cne $result) { throw '외부 구성 요소 고지가 지금 빌드와 다릅니다. scripts\update-third-party-notices.ps1을 실행하고 바뀐 내용을 확인하세요.' }
    Write-Output '외부 구성 요소 고지가 지금 빌드와 같습니다.'
    return
}
[IO.File]::WriteAllText($target, $result, [Text.UTF8Encoding]::new($false))
Write-Output "만듦: $target"
$components | ForEach-Object { Write-Output "  $($_.Id) $($_.Version) · 원문 $($_.Texts.Count)개" }
