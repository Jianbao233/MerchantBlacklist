param(
    [string]$GameDir = 'F:\Steam\steamapps\common\Slay the Spire 2',
    [string]$GodotExe = 'D:\A-Developing\tools\Godot_v4.5.1\Godot_v4.5.1\Godot_v4.5.1-stable_mono_win64.exe',
    [switch]$OtherCharacterRelics,
    [switch]$Courier,
    [switch]$Effects,
    [switch]$Rejoin,
    [switch]$RejoinInShop,
    [switch]$CombatRound,
    [switch]$CombinedRefresh,
    [switch]$ReverseLoadOrder,
    [switch]$BothInstalled,
    [switch]$DiskResume,
    [string]$PackageDir,
    [switch]$VoteProtection,
    [int]$Port = 0,
    [switch]$Fool
)
$ErrorActionPreference = 'Stop'
if ($VoteProtection -and ($Rejoin -or $RejoinInShop -or $CombatRound -or $DiskResume -or $Effects)) { throw 'Vote protection is a standalone scenario.' }
if ($RejoinInShop -and ($Rejoin -or $CombatRound -or $DiskResume)) { throw 'In-shop rejoin is a separate diagnostic; do not combine it with post-transition rejoin, resume or combat.' }
$testDir = Join-Path $PSScriptRoot 'tests\network'
$dataDir = Join-Path $GameDir 'data_sts2_windows_x86_64'
if (!$PackageDir) {
    & (Join-Path $PSScriptRoot 'build.ps1')
    $PackageDir = Join-Path $PSScriptRoot '.publish\package\MerchantBlacklist'
}
$package = (Resolve-Path -LiteralPath $PackageDir).Path
dotnet build (Join-Path $testDir 'MerchantBlacklist.NetworkTests.csproj') "-p:GameDataDir=$dataDir" --nologo -v:q
if ($LASTEXITCODE -ne 0) { throw 'Network harness build failed' }
$modDll = Join-Path $package 'MerchantBlacklist.dll'
$manifest = Get-Content -LiteralPath (Join-Path $package 'mod_manifest.json') -Raw | ConvertFrom-Json
if ($manifest.affects_gameplay -ne $false) { throw 'Single-install handshake requires the non-gameplay mod list.' }
$output = Join-Path ([IO.Path]::GetTempPath()) ('MerchantBlacklistENetTests-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $output | Out-Null
$results = @()
# Isolate the Godot executable so the real loader sees the game's version next to it.
$engine = Join-Path $output (Split-Path $GodotExe -Leaf)
Copy-Item -LiteralPath $GodotExe -Destination $engine
New-Item -ItemType Junction -Path (Join-Path $output 'GodotSharp') -Target (Join-Path (Split-Path $GodotExe -Parent) 'GodotSharp') | Out-Null
Copy-Item -LiteralPath (Join-Path $GameDir 'release_info.json') -Destination $output
foreach ($installedRole in @('host','client')) {
    $scenario = Join-Path $output ($installedRole + $(if ($BothInstalled) { '-buyer-both-installed' } else { '-only' }))
    New-Item -ItemType Directory -Path $scenario | Out-Null
    $probe = [Net.Sockets.UdpClient]::new($Port)
    $peerPort = $probe.Client.LocalEndPoint.Port
    $probe.Dispose()
    $processes = @()
    try {
        foreach ($role in @('host','client')) {
            $info = [Diagnostics.ProcessStartInfo]::new($engine)
            $info.UseShellExecute = $false
            $info.CreateNoWindow = $true
            $info.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
            foreach ($arg in @('--path',$testDir,'--headless','--audio-driver','Dummy','--log-file',(Join-Path $scenario ($role + '.log')))) { $info.ArgumentList.Add($arg) }
            $info.Environment['MERCHANTBLACKLIST_GAME_PACK'] = Join-Path $GameDir 'SlayTheSpire2.pck'
            $info.Environment['MERCHANTBLACKLIST_TEST_BIN'] = Join-Path $testDir '.godot\mono\temp\bin\Debug'
            $info.Environment.Remove('AMS_LOADER_DRYRUN') | Out-Null
            $info.Environment['MERCHANTBLACKLIST_REVERSE_LOAD'] = $ReverseLoadOrder.IsPresent.ToString()
            $info.Environment['MERCHANTBLACKLIST_REFRESH_DLL'] = $(if ($CombinedRefresh -and ($BothInstalled -or $role -eq $installedRole)) { 'D:\A-Developing\main\sts2\STS2_mod\RefreshShop\.publish\package\RefreshShop\RefreshShop.dll' } else { '' })
            $info.Environment['MERCHANTBLACKLIST_PEER_BOTH_INSTALLED'] = $BothInstalled.IsPresent.ToString()
            $info.Environment['MERCHANTBLACKLIST_PEER_DISK_RESUME'] = $DiskResume.IsPresent.ToString()
            $info.Environment['MERCHANTBLACKLIST_PEER_DIR'] = $scenario
            $info.Environment['MERCHANTBLACKLIST_PEER_ROLE'] = $role
            $info.Environment['MERCHANTBLACKLIST_PEER_PORT'] = "$peerPort"
            $info.Environment['MERCHANTBLACKLIST_PEER_INSTALLED_ROLE'] = $installedRole
            $info.Environment['MERCHANTBLACKLIST_PEER_OTHER_RELICS'] = $OtherCharacterRelics.IsPresent.ToString()
            $info.Environment['MERCHANTBLACKLIST_PEER_COURIER'] = $Courier.IsPresent.ToString()
            $info.Environment['MERCHANTBLACKLIST_PEER_EFFECTS'] = $Effects.IsPresent.ToString()
            $info.Environment['MERCHANTBLACKLIST_PEER_REJOIN'] = $Rejoin.IsPresent.ToString()
            $info.Environment['MERCHANTBLACKLIST_PEER_REJOIN_IN_SHOP'] = $RejoinInShop.IsPresent.ToString()
            $info.Environment['MERCHANTBLACKLIST_PEER_COMBAT_ROUND'] = $CombatRound.IsPresent.ToString()
            $info.Environment['MERCHANTBLACKLIST_PEER_VOTE_PROTECTION'] = $VoteProtection.IsPresent.ToString()
            $info.Environment['MERCHANTBLACKLIST_PEER_VERSION'] = (Get-Content -LiteralPath (Join-Path $GameDir 'release_info.json') -Raw | ConvertFrom-Json).version.TrimStart('v')
            $info.Environment['MERCHANTBLACKLIST_PEER_FOOL'] = $Fool.IsPresent.ToString()
            $info.Environment['MERCHANTBLACKLIST_PEER_MOD_DLL'] = $(if ($BothInstalled -or $role -eq $installedRole) { $modDll } else { '' })
            $process = [Diagnostics.Process]::Start($info)
            $processes += $process
            if ($role -eq 'host') {
                $deadline = [DateTime]::UtcNow.AddSeconds(20)
                while (!(Test-Path -LiteralPath (Join-Path $scenario 'host-listening'))) {
                    if ($process.HasExited -or [DateTime]::UtcNow -gt $deadline) { throw "Host failed to start: $scenario" }
                    Start-Sleep -Milliseconds 100
                }
            }
        }
        foreach ($process in $processes) {
            if (!$process.WaitForExit(45000)) { throw "Network test timed out: $scenario" }
            if ($process.ExitCode -ne 0) { throw "Network test failed: $scenario" }
        }
        foreach ($role in @('host','client')) {
            $result = Get-Content -LiteralPath (Join-Path $scenario ($role + '-result.json')) -Raw | ConvertFrom-Json
            if (!$result.pass) { throw "Network assertion failed: $scenario" }
            if (Select-String -LiteralPath (Join-Path $scenario ($role + '.log')) -Pattern '^(ERROR:|\[ERROR\])') { throw "Unexpected runtime errors: $scenario" }
            $results += [pscustomobject]@{ installedRole = $installedRole; result = $result }
        }
    }
    finally {
        foreach ($process in $processes) { if (!$process.HasExited) { $process.Kill() }; $process.Dispose() }
    }
}
$rejoinDiagnostics = @()
foreach ($installedRole in @('host','client')) {
    $rejoinFile = Join-Path $output ($installedRole + $(if ($BothInstalled) { '-buyer-both-installed' } else { '-only' }) + '\client-rejoin-result.json')
    if (Test-Path -LiteralPath $rejoinFile) {
        $diagnostic = Get-Content -LiteralPath $rejoinFile -Raw | ConvertFrom-Json
        $rejoinDiagnostics += [pscustomobject]@{ installedRole = $installedRole; result = $diagnostic }
    }
}
$preserved = if ($rejoinDiagnostics.Count -gt 0) { @($rejoinDiagnostics | Where-Object { $_.result.ownsPlayer -and !$_.result.ownerStatePreserved }).Count -eq 0 } else { $null }
$report = [pscustomobject]@{ pass = $true; voteProtection = $VoteProtection.IsPresent; combinedRefresh = $CombinedRefresh.IsPresent; reverseLoadOrder = $ReverseLoadOrder.IsPresent; diagnosticOnly = $RejoinInShop.IsPresent; completeOwnerStatePreserved = $preserved; rejoinDiagnostics = $rejoinDiagnostics; otherCharacterRelics = $OtherCharacterRelics.IsPresent; courier = $Courier.IsPresent; effects = $Effects.IsPresent; combatRound = $CombatRound.IsPresent; fool = $Fool.IsPresent; rejoin = $Rejoin.IsPresent; rejoinInShop = $RejoinInShop.IsPresent; gameSha256 = (Get-FileHash -LiteralPath (Join-Path $dataDir 'sts2.dll')).Hash; modSha256 = (Get-FileHash -LiteralPath $modDll).Hash; scenarios = $results }

$report | Add-Member -NotePropertyName bothInstalled -NotePropertyValue $BothInstalled.IsPresent
$report | Add-Member -NotePropertyName implementationSha256 -NotePropertyValue (Get-FileHash -LiteralPath (Join-Path $package 'bin\g0.113.0\MerchantBlacklist.Impl.dll')).Hash
$report | Add-Member -NotePropertyName diskResume -NotePropertyValue $DiskResume.IsPresent
$report | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $output 'results.json') -Encoding utf8
$report | ConvertTo-Json -Depth 10
Write-Host "Evidence: $output"
