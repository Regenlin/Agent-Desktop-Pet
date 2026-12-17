# Builds the desktop pet and its tests with the C# compiler that ships with Windows (.NET Framework 4.8).
# No SDK, NuGet or network access needed.
#   powershell -ExecutionPolicy Bypass -File build.ps1          # build app + tests
#   powershell -ExecutionPolicy Bypass -File build.ps1 -Test    # build, then run tests
param([switch]$Test, [string]$OutDir)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }
if (-not (Test-Path $csc)) { throw 'csc.exe (.NET Framework 4.x) not found' }

$bin = if ($OutDir) { $OutDir } else { Join-Path $root 'bin' }
New-Item -ItemType Directory -Force $bin | Out-Null

$refs = @('System.dll', 'System.Core.dll', 'System.Drawing.dll', 'System.Windows.Forms.dll',
          'System.Management.dll', 'System.Web.Extensions.dll') | ForEach-Object { "/r:$_" }
$common = @('/nologo', '/codepage:65001', '/optimize+', '/warn:4', '/platform:anycpu') + $refs

$core  = Get-ChildItem (Join-Path $root 'src\Core') -Filter *.cs | ForEach-Object { $_.FullName }
$app   = Get-ChildItem (Join-Path $root 'src\App')  -Filter *.cs | ForEach-Object { $_.FullName }
$tests = Get-ChildItem (Join-Path $root 'tests')    -Filter *.cs | ForEach-Object { $_.FullName }
$hook  = Get-ChildItem (Join-Path $root 'src\Hook') -Filter *.cs | ForEach-Object { $_.FullName }

Write-Host 'Building bin\AgentPetHook.exe (no window, called by agent hooks) ...'
& $csc @common /target:winexe "/out:$bin\AgentPetHook.exe" /main:AgentPet.Hook.HookMain @core @hook
if ($LASTEXITCODE -ne 0) { throw 'hook build failed' }

Write-Host 'Building bin\AgentPetSetup.exe (install / uninstall / status / simulated events) ...'
& $csc @common /target:exe "/out:$bin\AgentPetSetup.exe" /main:AgentPet.Hook.SetupMain @core @hook
if ($LASTEXITCODE -ne 0) { throw 'setup build failed' }

$mcp = @(Get-ChildItem (Join-Path $root 'src\Mcp') -Filter *.cs | ForEach-Object { $_.FullName })
Write-Host 'Building bin\AgentPetMcp.exe (stdio MCP server: pet_react only) ...'
& $csc @common /target:exe "/out:$bin\AgentPetMcp.exe" /main:AgentPet.Mcp.McpMain @core @mcp
if ($LASTEXITCODE -ne 0) { throw 'mcp build failed' }

$taskhost = @(Get-ChildItem (Join-Path $root 'src\Host') -Filter *.cs | ForEach-Object { $_.FullName }) + (Join-Path $root 'src\App\Connectors.cs')
Write-Host 'Building bin\AgentPetTaskHost.exe (runs chat-dialog tasks so they outlive the pet) ...'
& $csc @common /target:winexe "/out:$bin\AgentPetTaskHost.exe" /main:AgentPet.TaskHost.TaskHostMain @core @taskhost
if ($LASTEXITCODE -ne 0) { throw 'task host build failed' }

Write-Host 'Building bin\AgentDesktopPet.exe ...'
& $csc @common "/lib:$(Join-Path (Split-Path $csc) 'WPF')" /r:UIAutomationClient.dll /r:UIAutomationTypes.dll /r:WindowsBase.dll /target:winexe "/out:$bin\AgentDesktopPet.exe" @core @app
if ($LASTEXITCODE -ne 0) { throw 'app build failed' }

Write-Host 'Building bin\AgentPet.Tests.exe ...'
& $csc @common /target:exe "/out:$bin\AgentPet.Tests.exe" /main:AgentPet.Tests.TestRunner @core @hook @tests
if ($LASTEXITCODE -ne 0) { throw 'test build failed' }

if ($Test) {
    & "$bin\AgentPet.Tests.exe"
    exit $LASTEXITCODE
}
