param([switch]$Test)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$framework = "$env:windir\Microsoft.NET\Framework64\v4.0.30319"
$dest = Join-Path (Split-Path -Parent $PSScriptRoot) 'Portable-v2'
New-Item -ItemType Directory -Force -Path $dest | Out-Null
$deps = @(
    @('yamldotnet','https://api.nuget.org/v3-flatcontainer/yamldotnet/16.3.0/yamldotnet.16.3.0.nupkg','E068BCC1243C46C8BFDFE2F27A026BFFF03CDE7C67D9F37C2CDD70BD24A9DFD4'),
    @('newtonsoft.json','https://api.nuget.org/v3-flatcontainer/newtonsoft.json/13.0.4/newtonsoft.json.13.0.4.nupkg','F09081D457405BAF35A973FA0C50D6BF272ED683F2568C5A620A49DA952F6529'),
    @('core','https://github.com/SagerNet/sing-box/releases/download/v1.14.9/sing-box-1.14.9-windows-amd64.zip','51FE912F6B357ACA1863A747E9E521603C922FDC1557EECBEF5F1271186C76F1')
)
New-Item -ItemType Directory -Force -Path packages | Out-Null
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
foreach ($dep in $deps) {
    $dir = "packages\$($dep[0])"
    if (!(Test-Path "$dir.zip")) {
        Invoke-WebRequest -Uri $dep[1] -OutFile "$dir.zip" -UseBasicParsing
    }
    if ((Get-FileHash "$dir.zip").Hash -ne $dep[2]) { throw 'Package digest mismatch' }
    if (!(Test-Path $dir)) { Expand-Archive -LiteralPath "$dir.zip" -DestinationPath $dir }
}
$coreDir = 'packages\core\sing-box-1.14.9-windows-amd64'
Copy-Item -LiteralPath "$coreDir\sing-box.exe","$coreDir\LICENSE" -Destination $dest -Force
Copy-Item packages\yamldotnet\lib\net47\YamlDotNet.dll,packages\newtonsoft.json\lib\net45\Newtonsoft.Json.dll -Destination $dest -Force
Copy-Item packages\newtonsoft.json\LICENSE.md -Destination "$dest\Newtonsoft.LICENSE.md"
Copy-Item README.md,YamlDotNet.LICENSE.md -Destination $dest
$rules = @{
    'geosite-cn.srs' = '7A626A3BA70C7B601DBC7B0797D3D5F72F04F4E163AF6D1986CBD025BD5E9F6E'
    'geoip-cn.srs' = 'D6E50145AD38551756968453DAA4477A4B8446870DB93D4720FE1A2E5A390592'
}
foreach ($name in $rules.Keys) {
    $file = Join-Path Rules $name
    if ((Get-FileHash -LiteralPath $file).Hash -ne $rules[$name]) { throw "Rule set digest mismatch: $name" }
    Copy-Item -LiteralPath $file -Destination $dest
}
Copy-Item -LiteralPath Rules\Rules.NOTICE.md -Destination $dest
$flags = @('/nologo','/utf8output','/optimize+','/platform:x64','/codepage:65001',"/lib:$framework\WPF","/lib:$dest",
    '/r:Microsoft.CSharp.dll,System.Drawing.dll,System.Windows.Forms.dll,System.Xaml.dll,WindowsBase.dll,PresentationCore.dll,PresentationFramework.dll,System.Net.Http.dll,System.Web.dll,System.Security.dll,YamlDotNet.dll,Newtonsoft.Json.dll',
    '/resource:Shell.xaml,Shell.xaml','/resource:Luma.ico,Luma.ico','App.cs','Pages.cs','Profiles.cs','Engine.cs','Latency.cs','Startup.cs')
& "$framework\csc.exe" /target:winexe /win32icon:Luma.ico "/out:$dest\Luma.exe" @flags
if ($LASTEXITCODE) { throw 'Compilation failed' }
if ($Test) {
    New-Item -ItemType Directory -Force -Path packages\tests | Out-Null
    Copy-Item "$dest\*.dll","$dest\sing-box.exe","$dest\*-cn.srs" -Destination packages\tests
    & "$framework\csc.exe" /target:exe /main:Luma.Checks /out:packages\tests\Checks.exe @flags Checks.cs
    if ($LASTEXITCODE) { throw 'Test compilation failed' }
    & ".\packages\tests\Checks.exe"
    if ($LASTEXITCODE) { throw 'Checks failed' }
}
