# Run after Build-Setup.ps1 -IsolatedTest.
param(
    [Parameter(Mandatory)][string] $Stage,
    [Parameter(Mandatory)][string] $Compiler
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$source = Join-Path $Stage "publish"
if (!(Test-Path -LiteralPath (Join-Path $Stage 'isolated-test.flag'))) { throw "Use an isolated test build" }
$fixture = Join-Path ([IO.Path]::GetTempPath()) ("DDMusic-UpdateTest-" + [Guid]::NewGuid().ToString("N"))
$app = Join-Path $fixture "测试 安装目录"
$payload = Join-Path $fixture "payload"
$player = "咚咚音乐.exe"
$setup = Join-Path $fixture "DDMusic-Setup-win-x64.exe"
New-Item -ItemType Directory -Path $app, $payload, (Join-Path $app "Data") | Out-Null
Write-Output "Update fixture: $fixture"
$probe = Join-Path $app "Data\probe"
[IO.File]::WriteAllText($probe, "playlist and settings")

# The old app is the real update client with a local HTTP fixture instead of a public release.
& dotnet build (Join-Path $PSScriptRoot 'ProtocolChecks\ProtocolChecks.csproj') -c Release -p:NuGetAudit=false -o $app
if ($LASTEXITCODE) { throw "Cannot build update checks" }
Copy-Item -LiteralPath (Join-Path $app "ProtocolChecks.exe") -Destination (Join-Path $app $player) -Force
Copy-Item -LiteralPath (Join-Path $source "咚咚音乐.dll") -Destination $app -Force
foreach ($file in @("installed.flag", "DDMusic.Update.exe")) {
    Copy-Item -LiteralPath (Join-Path $source $file) -Destination $app
    Copy-Item -LiteralPath (Join-Path $source $file) -Destination $payload
}

# Use a tiny replacement executable so a successful restart cannot open the real UI or touch the user's library.
$major = (Get-Item -LiteralPath (Join-Path $source $player)).VersionInfo.FileMajorPart + 1
$version = "$major.0.0"
$stub = Join-Path $fixture "RestartProbe.cs"
[IO.File]::WriteAllText($stub, @"
using System;
using System.IO;
[assembly: System.Reflection.AssemblyFileVersion("$version.0")]
class RestartProbe
{
    static void Main()
    {
        File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "restarted"), "$version");
    }
}
"@)
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /platform:x64 "/out:$payload\$player" $stub
if ($LASTEXITCODE) { throw "Cannot build restart probe" }
& $Compiler "/Q" "/DPayload=$payload" "/DIsolatedTest" "/O$fixture" (Join-Path $root "packaging\DDMusic.iss")
if ($LASTEXITCODE) { throw "Cannot create isolated setup" }

$process = Start-Process -FilePath (Join-Path $app $player) -WorkingDirectory $app -WindowStyle Hidden -PassThru -ArgumentList @('--update-stage', ('"' + $setup + '"')) -RedirectStandardError (Join-Path $fixture "error.log")
if (!$process.WaitForExit(60000) -or $process.ExitCode -ne 0) {
    Get-Content (Join-Path $fixture "error.log")
    throw "Update client did not finish verification"
}
$restart = Join-Path $app "restarted"
for ($i = 0; $i -lt 150 -and !(Test-Path -LiteralPath $restart); $i++) { Start-Sleep -Milliseconds 200 }
if ([IO.File]::ReadAllText((Join-Path $app "verified")) -ne $version -or
    [IO.File]::ReadAllText($restart) -ne $version -or
    [IO.File]::ReadAllText((Join-Path $app "Data\Updates\restart.flag")) -ne "$version.0" -or
    [IO.File]::ReadAllText($probe) -ne "playlist and settings" -or
    (Get-ChildItem -LiteralPath (Join-Path $app "Data\Updates") -Recurse -Filter "DDMusic-Setup-win-x64.exe*")) {
    throw "Unexpected restart version, changed Data or failed cleanup"
}
Write-Output "PASS tampered package, cancellation, verified handoff, silent install, restart, foreground signal and Data retention"
