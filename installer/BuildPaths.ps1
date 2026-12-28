# All staging and publish output belongs to one build. Never clear the caller's directory.
function Resolve-EsnBuildPath {
    param([Parameter(Mandatory)][string]$Path)

    $dir = [IO.DirectoryInfo]::new([IO.Path]::GetFullPath($Path))
    if (!$dir.Parent) { throw "不能使用卷根目录：$Path" }
    for ($node = $dir; $null -ne $node; $node = $node.Parent) {
        if (Test-Path -LiteralPath $node.FullName) {
            $item = Get-Item -LiteralPath $node.FullName -Force -ErrorAction Stop
            if (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw "打包路径必须是普通目录，不能包含重解析点：$node"
            }
        }
    }
    return $dir.FullName.TrimEnd('\', '/')
}

function Test-EsnPathWithin {
    param([string]$Child, [string]$Parent)
    return $Child -eq $Parent -or $Child.StartsWith($Parent + '\', [StringComparison]::OrdinalIgnoreCase)
}

function New-EsnBuildStage {
    param(
        [Parameter(Mandatory)][string]$Repository,
        [Parameter(Mandatory)][string]$Staging,
        [Parameter(Mandatory)][string]$Output
    )

    $source = Resolve-EsnBuildPath $Repository
    $base = Resolve-EsnBuildPath $Staging
    $dest = Resolve-EsnBuildPath $Output
    if ((Test-EsnPathWithin $base $dest) -or (Test-EsnPathWithin $dest $base)) {
        throw '暂存与输出目录不得相同或互相包含。'
    }
    foreach ($path in @($base, $dest)) {
        if (Test-EsnPathWithin $source $path) { throw "路径与项目根目录重叠：$path" }
        foreach ($sub in @('.git', 'src', 'gui', 'tests', 'packaging', 'tools', 'docs', 'include', 'android', 'installer')) {
            if (Test-EsnPathWithin $path (Join-Path $source $sub)) {
                if ($sub -eq 'installer' -and $path -eq $base -and
                    (Test-EsnPathWithin $path (Join-Path $source 'installer\staging'))) { continue }
                throw "路径与源码目录重叠：$path"
            }
        }
    }
    [void][IO.Directory]::CreateDirectory($base)
    $child = Join-Path $base ('esn-stage-' + [guid]::NewGuid().ToString('N'))
    # Without -Force, a collision must fail without conferring ownership.
    $created = New-Item -Path $child -ItemType Directory -ErrorAction Stop
    return [pscustomobject]@{ Base = $base; Root = $created.FullName; Output = $dest }
}

function Assert-EsnNoReparsePoints {
    param([string]$Directory)
    foreach ($entry in Get-ChildItem -LiteralPath $Directory -Force -ErrorAction Stop) {
        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "拒绝清理含有重解析点的目录：$Directory"
        }
        if ($entry.PSIsContainer) { Assert-EsnNoReparsePoints $entry.FullName }
    }
}

function Remove-EsnBuildStage {
    param([Parameter(Mandatory)]$Stage)

    $root = Resolve-EsnBuildPath $Stage.Root
    if ((Split-Path -Parent $root) -ne $Stage.Base -or
        (Split-Path -Leaf $root) -notmatch '^esn-stage-[0-9a-f]{32}$' -or
        (Resolve-Path -LiteralPath $root -ErrorAction Stop).ProviderPath -ne $root) {
        throw "不能验证本次构建暂存目录：$root"
    }
    Assert-EsnNoReparsePoints $root
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction Stop
}
