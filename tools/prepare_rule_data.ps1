[CmdletBinding()]
param([string]$SourceDirectory = '', [string]$OutputDirectory = '')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$pin = [IO.File]::ReadAllText((Join-Path $root 'packaging\rule-data.json')) | ConvertFrom-Json
if (!$OutputDirectory) { $OutputDirectory = Join-Path $root 'build' }
[void][IO.Directory]::CreateDirectory($OutputDirectory)
$OutputDirectory = (Resolve-Path -LiteralPath $OutputDirectory).Path

function Install-RuleFile([string]$Name, [long]$Id, [string]$Expected) {
    $file = Join-Path $OutputDirectory $Name
    if ((Test-Path -LiteralPath $file -PathType Leaf) -and (Get-FileHash -LiteralPath $file).Hash -eq $Expected) {
        Write-Host "Verified $Name"
        return
    }
    $temp = $file + '.' + [guid]::NewGuid().ToString('N')
    try {
        if ($SourceDirectory) {
            Copy-Item -LiteralPath (Join-Path $SourceDirectory $Name) -Destination $temp
        } else {
            $uri = "https://api.github.com/repos/MetaCubeX/meta-rules-dat/releases/assets/$Id"
            Invoke-WebRequest -Uri $uri -Headers @{Accept='application/octet-stream'} -OutFile $temp -UseBasicParsing
        }
        if ((Get-FileHash -LiteralPath $temp).Hash -ne $Expected) { throw "$Name SHA-256 不匹配，已停止。" }
        Move-Item -LiteralPath $temp -Destination $file -Force
        Write-Host "Verified $Name"
    } finally {
        if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Force }
    }
}

Install-RuleFile 'GeoSite.dat' $pin.DomainId $pin.DomainSha256
Install-RuleFile 'geoip.metadb' $pin.IpId $pin.IpSha256
