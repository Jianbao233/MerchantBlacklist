param(
    [string]$PackageDir = (Join-Path $PSScriptRoot '.publish\package\MerchantBlacklist'),
    [string]$SdkRoot = 'D:\A-Developing\tools\sts2_sdk_by_version',
    [string]$GameDir = 'F:\Steam\steamapps\common\Slay the Spire 2',
    [string]$GodotExe = 'D:\A-Developing\tools\Godot_v4.5.1\Godot_v4.5.1\Godot_v4.5.1-stable_mono_win64.exe'
)
$ErrorActionPreference = 'Stop'
$testDir = Join-Path $PSScriptRoot 'tests\loader'
$bin = Join-Path $testDir '.godot\mono\temp\bin\Debug'
$output = Join-Path ([IO.Path]::GetTempPath()) ('MerchantBlacklistLoaderTests-' + (Get-Date -Format 'yyyyMMdd-HHmmssfff'))
New-Item -ItemType Directory -Path $output | Out-Null
# An isolated engine executable lets the unchanged production loader read each
# game's release_info.json without modifying the shared Godot installation.
$engine = Join-Path $output (Split-Path $GodotExe -Leaf)
Copy-Item -LiteralPath $GodotExe -Destination $engine
New-Item -ItemType Junction -Path (Join-Path $output 'GodotSharp') -Target (Join-Path (Split-Path $GodotExe -Parent) 'GodotSharp') | Out-Null
$cases = @(
    @{ Version='0.107.1'; Sdk='v0.107.1' },
    @{ Version='0.111.0'; Sdk='v0.111.0+build24724944' },
    @{ Version='0.111.0'; Sdk='v0.111.0' },
    @{ Version='0.113.0'; Sdk='v0.113.0+build26625880'; Shot='RAPID_SHOT' },
    @{ Version='0.114.0'; Sdk='v0.114.0+build26909018'; Shot='TWIN_SHOT'; Expected='g0.113.0' },
    @{ Version='0.115.0'; Sdk='v0.115.0+build27301894'; Shot='TWIN_SHOT'; Expected='g0.113.0' }
)
$results = @()
foreach ($case in $cases) {
    $data = Join-Path $SdkRoot $case.Sdk
    dotnet build (Join-Path $testDir 'MerchantBlacklist.LoaderTests.csproj') "-p:GameDataDir=$data" --nologo -v:q
    if ($LASTEXITCODE -ne 0) { throw 'Loader runtime harness build failed' }
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $GameDir 'data_sts2_windows_x86_64') -Filter '*.dll') {
        $destination = Join-Path $bin $file.Name
        if (!(Test-Path -LiteralPath $destination)) { Copy-Item -LiteralPath $file.FullName -Destination $destination }
    }
    Get-ChildItem -LiteralPath $data -Filter '*.dll' | Copy-Item -Destination $bin -Force
    $directory = Join-Path $output $case.Sdk
    New-Item -ItemType Directory -Path $directory | Out-Null
    @{ version=('v' + $case.Version) } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'release_info.json') -Encoding utf8
    $report = Join-Path $directory 'results.json'; $log = Join-Path $directory 'godot.log'
    $info = [Diagnostics.ProcessStartInfo]::new($engine)
    $info.UseShellExecute = $false; $info.CreateNoWindow = $true; $info.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    foreach ($argument in @('--path',$testDir,'--headless','--audio-driver','Dummy','--log-file',$log)) { $info.ArgumentList.Add($argument) }
    $info.Environment['MERCHANTBLACKLIST_TEST_BIN'] = $bin
    $info.Environment['MERCHANTBLACKLIST_GAME_PACK'] = Join-Path $GameDir 'SlayTheSpire2.pck'
    $info.Environment['MERCHANTBLACKLIST_TEST_PACKAGE'] = [IO.Path]::GetFullPath($PackageDir)
    $info.Environment['MERCHANTBLACKLIST_EXPECTED_VERSION'] = $(if ($case.Expected) { $case.Expected } else { 'g' + $case.Version })
    $info.Environment['MERCHANTBLACKLIST_EXPECTED_SHOT'] = [string]$case.Shot
    $info.Environment['MERCHANTBLACKLIST_TEST_REPORT'] = $report
    $info.Environment['SLAY_THE_SPIRE2_APPDATA'] = Join-Path $directory 'game-data'
    $info.Environment.Remove('AMS_LOADER_DRYRUN') | Out-Null
    $process = [Diagnostics.Process]::Start($info)
    try {
        if (!$process.WaitForExit(60000)) { $process.Kill(); throw "Loader runtime timed out: $log" }
        if (!(Test-Path -LiteralPath $report)) { throw "No runtime report: $log" }
        $result = Get-Content -LiteralPath $report -Raw | ConvertFrom-Json
        $result | Add-Member -NotePropertyName sdk -NotePropertyValue $case.Sdk
        $result | Add-Member -NotePropertyName gameSha256 -NotePropertyValue (Get-FileHash -LiteralPath (Join-Path $data 'sts2.dll')).Hash
        $result | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $report -Encoding utf8
        $results += $result
        $results | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $output 'results.json') -Encoding utf8
        if (!$result.pass -or $process.ExitCode -ne 0 -or (Select-String -LiteralPath $log -Pattern '^(ERROR:|\[ERROR\])')) { throw "Loader runtime failed: $log" }
        Write-Host "PASS $($case.Sdk): $($result.assertions) runtime assertions"
    } finally { if (!$process.HasExited) { $process.Kill() }; $process.Dispose() }
}
Write-Host "Evidence: $output"
