[CmdletBinding()]
param([switch]$Test, [switch]$UI)
$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
$fx = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$csc = Join-Path $fx 'csc.exe'
$common = @('/nologo','/platform:x64','/optimize+','/codepage:65001','/langversion:5','/warnaserror+','/utf8output','/reference:System.dll','/reference:System.Core.dll','/reference:System.Web.Extensions.dll')
$uiRefs=@('/reference:System.Xaml.dll',"/reference:$fx\WPF\WindowsBase.dll","/reference:$fx\WPF\PresentationCore.dll","/reference:$fx\WPF\PresentationFramework.dll")
$embed=@(
    '/resource:Panel.xaml,RemoteRoute.panel'
    '/resource:package\.agents\plugins\marketplace.json,RemoteRoute.marketplace'
    '/resource:package\plugins\android-remote\plugin.json,RemoteRoute.plugin'
    '/resource:package\plugins\android-remote\skills\remote-route\SKILL.md,RemoteRoute.skill'
    '/resource:package\plugins\android-remote\assets\icon.png,RemoteRoute.mark'
    '/resource:build\Guard.exe,RemoteRoute.guard'
    '/resource:package\plugins\android-remote\hooks\hooks.json,RemoteRoute.hooks'
)
$logic=@('src\State.cs','src\CCSwitch.cs','src\RouteConfig.cs','src\Info.cs')
$appSources=$logic+@('src\NativeMain.cs','src\Panel.cs','src\Flow.cs','src\Package.cs','src\Codex.cs','src\SelfTest.cs')
$apps=$common+$uiRefs
if(!(Test-Path -LiteralPath 'build')){ New-Item -ItemType Directory -Path 'build' | Out-Null }
[xml]$xaml = Get-Content -LiteralPath 'Panel.xaml' -Raw
if($xaml.DocumentElement.LocalName -ne 'Window'){throw 'Expected a Window resource'}
& $csc @common /target:exe /out:build\Guard.exe /main:RemoteRoute.Guard @logic src\Guard.cs
if($LASTEXITCODE -ne 0){throw "Could not build embedded hook"}
& $csc @apps /target:winexe /main:RemoteRoute.NativeMain /win32icon:icon.ico /win32manifest:app.manifest /out:build\PhoneLink.exe @embed @appSources
if($LASTEXITCODE -ne 0){throw "Could not build native app"}
Get-Item -LiteralPath 'build\PhoneLink.exe' | Select-Object Name,Length
if ($Test -or $UI){
    $suites=@(Get-ChildItem -LiteralPath '.\test' -File -Filter '*.cs' | ForEach-Object {$_.FullName})
    & $csc @apps /target:exe /main:RemoteRoute.TestAll /reference:System.Xml.Linq.dll /out:build\ReleaseTests.exe @embed @appSources src\Guard.cs @suites
    if ($LASTEXITCODE -ne 0){throw "Tests failed to compile"}
    if($UI){ & '.\build\ReleaseTests.exe' ui } else { & '.\build\ReleaseTests.exe' }
    if ($LASTEXITCODE -ne 0){throw "A verification case failed"}
}
