$ErrorActionPreference = 'Stop'
$installer = Join-Path $PSScriptRoot '..\..\installer'
. (Join-Path $installer 'BuildPaths.ps1')
$errors = $null
$buildFile = (Resolve-Path -LiteralPath (Join-Path $installer 'build_installer.ps1')).ProviderPath
[void][System.Management.Automation.Language.Parser]::ParseFile($buildFile, [ref]$null, [ref]$errors)
if ($errors.Count -gt 0) { throw ($errors | Out-String) }

$temp = (Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).ProviderPath.TrimEnd('\')
$testName = 'esn-stage-test-' + [guid]::NewGuid().ToString('N')
$testRoot = (New-Item -Path (Join-Path $temp $testName) -ItemType Directory).FullName
try {
    $repo = Join-Path $testRoot 'project'
    $base = Join-Path $repo 'installer\staging'
    $dest = Join-Path $repo 'output'
    $other = Join-Path $testRoot 'user [1]'
    $sentinels = @()
    foreach ($dir in @($repo, $base, $dest, $other)) {
        [void][IO.Directory]::CreateDirectory($dir)
        $sentinel = Join-Path $dir 'preserve.txt'
        [IO.File]::WriteAllText($sentinel, 'keep')
        $sentinels += $sentinel
    }

    foreach ($bad in @($repo, $testRoot, $dest, "$dest\inside", "$repo\..\project\src", [IO.Path]::GetPathRoot($repo))) {
        $rejected = $false
        try {
            $null = New-EsnBuildStage $repo $bad $dest
        } catch { $rejected = $true }
        if (!$rejected) { throw "Expected rejection of staging directory: $bad" }
    }
    foreach ($parent in @($base, $other)) {
        $a = New-EsnBuildStage $repo $parent $dest
        $b = New-EsnBuildStage $repo $parent $dest
        if ($a.Root -eq $b.Root) { throw 'Directories were reused' }
        [IO.File]::WriteAllText((Join-Path $a.Root 'artifact'), 'discard')
        Remove-EsnBuildStage $a
        if ([IO.Directory]::Exists($a.Root) -or ![IO.Directory]::Exists($b.Root)) { throw 'Cleanup affected the wrong stage' }
        Remove-EsnBuildStage $b
    }
    foreach ($file in $sentinels) {
        if ([IO.File]::ReadAllText($file) -ne 'keep') { throw "Sentinel changed: $file" }
    }
    Write-Host 'Installer path checks passed.'
} finally {
    if ((Resolve-Path -LiteralPath $testRoot).ProviderPath -eq (Join-Path $temp $testName) -and
        (Split-Path -Parent $testRoot) -eq $temp -and $testName -match '^esn-stage-test-[0-9a-f]{32}$') {
        Assert-EsnNoReparsePoints $testRoot
        Remove-Item -LiteralPath $testRoot -Recurse -Force
    }
}
