param(
    [string]$PackageDir = (Join-Path $PSScriptRoot '.publish\package\MerchantBlacklist'),
    [string]$SdkRoot = 'D:\A-Developing\tools\sts2_sdk_by_version',
    [string]$GameDir = 'F:\Steam\steamapps\common\Slay the Spire 2'
)
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'tests\package\MerchantBlacklist.PackageTests.csproj'
dotnet build $project -c Release --nologo -v:q
if ($LASTEXITCODE -ne 0) { throw 'Package test build failed' }
$bin = Join-Path $PSScriptRoot 'tests\package\bin\Release\net9.0'
$output = Join-Path ([IO.Path]::GetTempPath()) ('MerchantBlacklistPackageTests-' + (Get-Date -Format 'yyyyMMdd-HHmmssfff'))
New-Item -ItemType Directory -Path $output | Out-Null
$cases = @(
    @{ Version='v0.107.1'; Sdk='v0.107.1'; Expected='g0.107.1' },
    @{ Version='v0.111.0'; Sdk='v0.111.0+build24724944'; Expected='g0.111.0' },
    @{ Version='v0.111.0'; Sdk='v0.111.0'; Expected='g0.111.0' },
    @{ Version='v0.113.0'; Sdk='v0.113.0+build26625880'; Expected='g0.113.0' },
    @{ Version='v0.114.0'; Sdk='v0.114.0+build26909018'; Expected='g0.113.0' },
    @{ Version='v0.115.0'; Sdk='v0.115.0+build27301894'; Expected='g0.113.0' },
    @{ Version='v0.111.5'; Sdk='v0.111.0+build24724944'; Expected='g0.111.0' },
    @{ Version='v0.106.0'; Sdk='v0.107.1'; Expected='none'; Log='no usable implementation' },
    @{ Version='v0.113.0'; Sdk='v0.113.0+build26625880'; Expected='none'; Mutation='missing'; Log='no implementation found' },
    @{ Version='v0.113.0'; Sdk='v0.113.0+build26625880'; Expected='none'; Mutation='corrupt'; Log='BadImageFormatException' },
    @{ Version='v0.113.0'; Sdk='v0.113.0+build26625880'; Expected='g0.111.0'; Mutation='missing-exact'; Log='g0.111.0' }
)
$results = @()
foreach ($case in $cases) {
    $directory = Join-Path $output ($case.Version + '-' + $case.Sdk + $case.Mutation)
    New-Item -ItemType Directory -Path $directory | Out-Null
    Get-ChildItem -LiteralPath $bin -File | Copy-Item -Destination $directory
    @{ version=$case.Version } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $directory 'release_info.json') -Encoding utf8
    $casePackage = $PackageDir
    if ($case.Mutation) {
        $casePackage = Join-Path $directory 'package'
        New-Item -ItemType Directory -Path $casePackage | Out-Null
        foreach ($name in @('MerchantBlacklist.dll','mod_manifest.json')) { Copy-Item -LiteralPath (Join-Path $PackageDir $name) -Destination $casePackage }
        if ($case.Mutation -ne 'missing') {
            New-Item -ItemType Directory -Path (Join-Path $casePackage 'bin') | Out-Null
            foreach ($name in @('g0.107.1','g0.111.0')) { Copy-Item -LiteralPath (Join-Path $PackageDir "bin\$name") -Destination (Join-Path $casePackage 'bin') -Recurse }
        }
        if ($case.Mutation -eq 'corrupt') {
            $badDirectory = Join-Path $casePackage 'bin\g0.113.0'
            New-Item -ItemType Directory -Path $badDirectory | Out-Null
            [IO.File]::WriteAllBytes((Join-Path $badDirectory 'MerchantBlacklist.Impl.dll'), [byte[]]@(0,1,2,3))
        }
    }
    $lines = & (Join-Path $directory 'MerchantBlacklist.PackageTests.exe') $casePackage (Join-Path $SdkRoot $case.Sdk) (Join-Path $GameDir 'data_sts2_windows_x86_64') $case.Expected 2>&1
    $code = $LASTEXITCODE
    $lines | Set-Content -LiteralPath (Join-Path $directory 'loader.log') -Encoding utf8
    if ($code -ne 0) { $lines | Write-Output; throw "Package loading failed: $directory" }
    $result = $lines | ForEach-Object { $_.ToString() } | Where-Object { $_.StartsWith('{"pass":') } | Select-Object -Last 1 | ConvertFrom-Json
    if (!$result.pass) { throw "No successful package report: $directory" }
    if ($case.Log -and (($lines -join "`n") -notmatch [regex]::Escape($case.Log))) { throw "Missing expected loader diagnostic: $directory" }
    $result | Add-Member -NotePropertyName mutation -NotePropertyValue $case.Mutation
    $results += $result
}
$report = [pscustomobject]@{ pass=$true; cases=$results; assertions=($results | Measure-Object assertions -Sum).Sum; files=@(Get-ChildItem -LiteralPath $PackageDir -Recurse -File | ForEach-Object { @{ path=[IO.Path]::GetRelativePath($PackageDir,$_.FullName); sha256=(Get-FileHash -LiteralPath $_.FullName).Hash } }) }
$report | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $output 'results.json') -Encoding utf8
$report | ConvertTo-Json -Depth 10
Write-Host "Evidence: $output"
