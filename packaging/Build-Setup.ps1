param(
    [string] $Dotnet = "dotnet",
    [string] $Compiler,
    [switch] $IsolatedTest
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$stage = Join-Path ([IO.Path]::GetTempPath()) ("DDMusic-Setup-" + [guid]::NewGuid().ToString("N"))
$payload = Join-Path $stage "publish"
New-Item -Path $stage -ItemType Directory | Out-Null
if (!$Compiler) {
    $package = Join-Path $stage "innosetup.nupkg"
    Invoke-WebRequest -Uri "https://api.nuget.org/v3-flatcontainer/tools.innosetup/6.7.3/tools.innosetup.6.7.3.nupkg" -OutFile $package
    if ((Get-FileHash -LiteralPath $package).Hash -ne "F780898E402FF80612CC8D9FCB8C6E02932BD1CB4C900FFDAA31F9341CFB49F4") {
        throw "Unexpected compiler package hash"
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory($package, (Join-Path $stage "inno"))
    $Compiler = Join-Path $stage "inno\tools\ISCC.exe"
}
& $Dotnet publish (Join-Path $root "CloudLitePlayer\CloudLitePlayer.csproj") -c Release -p:PublishProfile=WindowsSetup "-p:IntermediateOutputPath=$stage\obj/" "-p:OutputPath=$stage\bin/" -o $payload
if ($LASTEXITCODE -ne 0) { throw "Publish failed" }
$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$helper = Join-Path $payload "DDMusic.Update.exe"
& $csc /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 /r:System.Windows.Forms.dll "/out:$helper" (Join-Path $PSScriptRoot "UpdateHelper.cs") (Join-Path $root "CloudLitePlayer\Services\UpdatePackage.cs")
if ($LASTEXITCODE -ne 0) { throw "Update helper build failed" }
$project = [xml](Get-Content -LiteralPath (Join-Path $root "CloudLitePlayer\CloudLitePlayer.csproj") -Raw -Encoding UTF8)
$player = $project.Project.PropertyGroup.AssemblyName
foreach ($name in @("$player.exe","$player.dll","TagLibSharp.dll","coreclr.dll","installed.flag","DDMusic.Update.exe","bass.dll","e_sqlite3.dll")) {
    if (!(Test-Path -LiteralPath (Join-Path $payload $name))) { throw "Missing $name" }
}
if (Test-Path -LiteralPath (Join-Path $payload "Data")) { throw "Unexpected Data directory" }
$options = @("/Qp", "/DPayload=$payload")
if ($IsolatedTest) { $options += @("/DIsolatedTest", "/O$stage") }
& $Compiler @options (Join-Path $PSScriptRoot "DDMusic.iss")
if ($LASTEXITCODE -ne 0) { throw "Installer build failed" }
$output = if ($IsolatedTest) { $stage } else { Join-Path $root "artifacts" }
$setup = Get-Item -LiteralPath (Join-Path $output "DDMusic-Setup-win-x64.exe")
$manifest = [ordered]@{
    version = ([version]$project.Project.PropertyGroup.Version).ToString(3)
    size = $setup.Length
    sha256 = (Get-FileHash -LiteralPath $setup.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
}
[IO.File]::WriteAllText((Join-Path $output "update.json"), ($manifest | ConvertTo-Json), [Text.UTF8Encoding]::new($false))
if ($IsolatedTest) { New-Item -ItemType File -Path (Join-Path $stage "isolated-test.flag") | Out-Null }
Write-Output "Build staging: $stage"
