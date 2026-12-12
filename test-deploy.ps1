# Deployment transaction regression. All install targets are synthetic temporary
# game directories; this script never selects the real installation.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$output = Join-Path ([IO.Path]::GetTempPath()) ('MerchantBlacklistDeployTests-' + (Get-Date -Format 'yyyyMMdd-HHmmssfff'))
$game = Join-Path $output 'game'
$target = Join-Path $game 'mods\MerchantBlacklist'
New-Item -ItemType Directory -Path $target -Force | Out-Null
[IO.File]::WriteAllText((Join-Path $game 'SlayTheSpire2.exe'), 'test fixture; never executed')
[IO.File]::WriteAllText((Join-Path $target 'MerchantBlacklist.dll'), 'previous flat package')
[IO.File]::WriteAllText((Join-Path $target 'mod_manifest.json'), '{"id":"MerchantBlacklist","version":"0.3.0"}')
$settings = Join-Path $game 'mods_settings\MerchantBlacklist.json'
New-Item -ItemType Directory -Path (Split-Path $settings -Parent) -Force | Out-Null
[IO.File]::WriteAllText($settings, '{"sentinel":"preserve user configuration"}')
$neighbor = Join-Path $game 'mods\UnrelatedMod\keep.txt'
New-Item -ItemType Directory -Path (Split-Path $neighbor -Parent) -Force | Out-Null
[IO.File]::WriteAllText($neighbor, 'preserve unrelated mod')
$settingsHash = (Get-FileHash -LiteralPath $settings).Hash
$neighborHash = (Get-FileHash -LiteralPath $neighbor).Hash
$script:assertions = 0
function Check([bool]$condition, [string]$message) { $script:assertions++; if (!$condition) { throw $message } }
function Snapshot([string]$path) {
    return (@(Get-ChildItem -LiteralPath $path -Recurse -File | Sort-Object FullName | ForEach-Object {
        [IO.Path]::GetRelativePath($path,$_.FullName) + ':' + (Get-FileHash -LiteralPath $_.FullName).Hash
    }) -join '|')
}
$deploymentProbe = [pscustomobject]@{ FailCommit=$true; FailureInjected=$false; Target=$target }
function Move-Item {
    [CmdletBinding()]param([string]$LiteralPath,[string]$Destination)
    if ($deploymentProbe.FailCommit -and (Split-Path $LiteralPath -Leaf) -like '.MerchantBlacklist.incoming-*' -and $Destination -eq $deploymentProbe.Target) {
        $deploymentProbe.FailCommit = $false; $deploymentProbe.FailureInjected = $true
        throw 'Injected package replacement failure'
    }
    Microsoft.PowerShell.Management\Move-Item @PSBoundParameters
}
$before = Snapshot $target
$failure = $null
try { & (Join-Path $root 'build.ps1') -Deploy -GameDir $game *> (Join-Path $output 'rollback.log') } catch { $failure = $_.Exception.Message }
Check ($deploymentProbe.FailureInjected -and $failure -eq 'Injected package replacement failure') "Commit failure was not injected or surfaced. Original failure: $failure"
Check ((Snapshot $target) -eq $before) 'Original flat package was not restored byte-for-byte.'
Check (@(Get-ChildItem -LiteralPath (Join-Path $game 'mods') -Force -Directory -Filter '.MerchantBlacklist.*').Count -eq 0) 'Temporary swap directory remains after rollback.'
& (Join-Path $root 'build.ps1') -Deploy -GameDir $game *> (Join-Path $output 'migration.log')
$package = Join-Path $root '.publish\package\MerchantBlacklist'
Check ((Snapshot $target) -eq (Snapshot $package)) 'Legacy package did not migrate to the complete versioned package.'
& (Join-Path $root 'build.ps1') -Deploy -GameDir $game *> (Join-Path $output 'repeat.log')
Check ((Snapshot $target) -eq (Snapshot $package)) 'Repeated deployment changed package contents.'
[IO.File]::WriteAllText((Join-Path $target 'unexpected.txt'), 'preserve unknown file')
$beforeUnknown = Snapshot $target; $failure = $null
try { & (Join-Path $root 'build.ps1') -Deploy -GameDir $game *> (Join-Path $output 'unknown-file.log') } catch { $failure = $_.Exception.Message }
Check ($failure -like 'Deployment contains unrecognized files*') 'Unknown installed files were not rejected.'
Check ((Snapshot $target) -eq $beforeUnknown) 'Rejection mutated the installed package.'
$freshGame = Join-Path $output 'fresh-game'
New-Item -ItemType Directory -Path $freshGame | Out-Null
[IO.File]::WriteAllText((Join-Path $freshGame 'SlayTheSpire2.exe'), 'test fixture; never executed')
& (Join-Path $root 'build.ps1') -Deploy -GameDir $freshGame *> (Join-Path $output 'fresh-install.log')
Check ((Snapshot (Join-Path $freshGame 'mods\MerchantBlacklist')) -eq (Snapshot $package)) 'Fresh install did not preserve package contents.'
Check ((Get-FileHash -LiteralPath $settings).Hash -eq $settingsHash) 'Configuration file changed.'
Check ((Get-FileHash -LiteralPath $neighbor).Hash -eq $neighborHash) 'Unrelated mod changed.'
Check (@(Get-ChildItem -LiteralPath (Join-Path $game 'mods') -Force -Directory -Filter '.MerchantBlacklist.*').Count -eq 0) 'Temporary directory remains after successful migration.'
$report = [pscustomobject]@{ pass=$true; assertions=$script:assertions; realInstallationTouched=$false; rollbackRestoredOriginal=$true; cases=@('injected commit failure','flat-package migration','repeat deployment','unknown-file refusal','fresh install'); output=$output }
$report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $output 'results.json') -Encoding utf8
$report | ConvertTo-Json -Depth 8
