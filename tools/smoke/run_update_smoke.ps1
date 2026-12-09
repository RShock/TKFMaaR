#Requires -Version 7.4
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Package)

$ErrorActionPreference = 'Stop'
$packageRoot = (Resolve-Path -LiteralPath $Package).Path
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
# MFA rejects launches under the system temp directory. Use a clean workspace copy.
$runRoot = Join-Path $repoRoot ("build/update-smoke-" + [guid]::NewGuid().ToString('N'))
$app = Join-Path $runRoot 'app'
New-Item -ItemType Directory -Path "$app/config", "$app/resource", "$app/userdata/resource/image" -Force | Out-Null

& dotnet build "$PSScriptRoot/UpdateSmoke.csproj" --configuration Release "-p:PackageRoot=$packageRoot" --output "$runRoot/probe" --nologo
if ($LASTEXITCODE -ne 0) { throw 'Update smoke hook failed to build.' }

$files = @('MFAAvalonia.exe', 'MFAAvalonia.dll', 'MFAAvalonia.deps.json', 'MFAAvalonia.runtimeconfig.json',
    'libloader.dll', 'TkfmStartup.dll', 'libs', 'runtimes')
foreach ($name in $files) {
    Copy-Item -LiteralPath (Join-Path $packageRoot $name) -Destination $app -Recurse
}

$interface = Get-Content -LiteralPath "$packageRoot/interface.json" -Raw | ConvertFrom-Json -AsHashtable -Depth 100
foreach ($key in @('agent', 'github', 'url', 'telemetry')) { $interface.Remove($key) }
# MFA still probes its selected controller on startup. Give it no real target or tasks.
$interface.controller = @(@{
    name = 'Update smoke fixture'
    type = 'Win32'
    win32 = @{ class_regex = '(?!)'; window_regex = '(?!)' }
})
$interface.task = @()
foreach ($resource in $interface.resource) { $resource.path = @('./resource', './userdata/resource') }
$interface | ConvertTo-Json -Depth 100 | Set-Content -LiteralPath "$app/interface.json"
'{"EnableCheckVersion":false,"EnableAutoUpdateResource":false,"UI.HasCompletedFirstUseTutorial":true}' |
    Set-Content -LiteralPath "$app/config/config.json"
'{"NoAutoStart":"True","GlobalStartEnabled":"False","LinkStart":"False","HelpImproveSoftware":"False"}' |
    Set-Content -LiteralPath "$app/appsettings.json"
"# Update smoke fixture`n`n- The release notes should be visible in the update toast." |
    Set-Content -LiteralPath "$app/resource/Release.md"

$stderr = Join-Path $runRoot 'stderr.log'
$resultFile = Join-Path $app 'update-smoke.result'
$process = Start-Process -FilePath "$app/MFAAvalonia.exe" -WorkingDirectory $app -WindowStyle Hidden -PassThru `
    -Environment @{ DOTNET_STARTUP_HOOKS = "$runRoot/probe/UpdateSmoke.dll" } -RedirectStandardError $stderr
try {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while (!$process.HasExited -and $clock.Elapsed.TotalSeconds -lt 60) {
        if (Test-Path -LiteralPath $resultFile) {
            $result = (Get-Content -LiteralPath $resultFile -Raw).Trim()
            if ($result -eq 'PASS') {
                Write-Output 'Update smoke passed: the title-bar entry and release-notes toast rendered.'
                return
            }
            if ($result.StartsWith('FAIL')) { throw $result }
        }
        Start-Sleep -Milliseconds 250
    }
    if ($process.HasExited) { throw "Frontend exited before reporting the smoke result (code $($process.ExitCode))." }
    throw 'Frontend did not report the update smoke result within 60 seconds.'
} catch {
    Write-Host "Smoke logs: $runRoot"
    Get-Content -LiteralPath $stderr -Tail 30
    Get-ChildItem -LiteralPath "$app/logs" -Filter '*.log' -File -ErrorAction SilentlyContinue |
        ForEach-Object { Get-Content -LiteralPath $_.FullName -Tail 25 }
    throw
} finally {
    if (!$process.HasExited) { Stop-Process -InputObject $process -ErrorAction SilentlyContinue }
}
