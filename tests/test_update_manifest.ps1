param([string]$ExpectedVersion = '')

$ErrorActionPreference = 'Stop'
# Load only the pure release metadata function. Never invoke the compiler or installer.
$root = Split-Path -Parent $PSScriptRoot
$scriptFile = Join-Path $root 'installer\build_installer.ps1'
$project = Join-Path $root 'gui\ESNetauthPro.Gui\ESNetauthPro.Gui.csproj'
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($scriptFile, [ref]$null, [ref]$errors)
if ($errors.Count) { throw ($errors | Out-String) }
$function = $ast.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'Get-EsnPackageInfo'
}, $false)
if (!$function) { throw 'Missing Get-EsnPackageInfo' }
$getInfo = $function.Body.GetScriptBlock()
$default = & $getInfo $project
$gui = ([xml][IO.File]::ReadAllText($project)).Project.PropertyGroup
if ($ExpectedVersion -and $default.Version -cne $ExpectedVersion) {
    throw "Expected release $ExpectedVersion, got $($default.Version)"
}
if ($default.Version -cne $gui.Version -or $default.Version -cne $gui.InformationalVersion -or
    $default.AssemblyVersion -cne $gui.AssemblyVersion -or $default.AssemblyVersion -cne $gui.FileVersion) {
    throw 'Default package and GUI versions must agree'
}
$window = [xml][IO.File]::ReadAllText((Join-Path $root 'gui\ESNetauthPro.Gui\MainWindow.axaml'))
$title = $window.SelectSingleNode('//*[@*[local-name()="Name" and .="TitleVersionText"]]')
$inno = [IO.File]::ReadAllText((Join-Path $root 'installer\ESNetauth_Pro.iss'))
if ($title.Text -cne "v$($default.Version)" -or !$inno.Contains('#define AppVersion "' + $default.Version + '"')) {
    throw 'Default installer, main window and GUI project versions must agree'
}
if ($inno -notmatch '(?m)^Filename: "\{app\}\\ESNetauth_Pro.exe"; Parameters: "--setup-hotspot-driver";[^\r\n]*skipifsilent' -or
    $inno -match '(?im)^Source: [^\r\n]*\.(msi|sys)"') {throw 'Expected online driver provisioning, no MSI or SYS in installer'}
foreach ($version in @('3.1.0', '3.1.0-rc1', '3.1.0-rc2', '3.1.0-rc3', '3.1.0-rc4', '3.1.0-rc5', '3.1.0-rc6', '3.1.0-rc7', '3.1.0-rc8', '3.1.0-rc9', '3.1.0-beta.2', '3.1.0-rc.2+local')) {
    $package = & $getInfo $project $version
    $zip = "ESNetauth_Pro-v$version-win-x64.zip"
    if ($package.Version -cne $version -or $package.AssemblyVersion -cne '3.1.0.0' -or
        $package.ZipName -cne $zip -or
        $package.RemoteUrl -cne "https://github.com/yk23311/ESNetauth_Pro/releases/download/v$version/$zip") {
        throw "Incorrect release metadata for $version"
    }
}
if ((& $getInfo $project '3.1.0.4-rc1').AssemblyVersion -cne '3.1.0.4') { throw 'Lost fourth component' }
foreach ($version in @('3.1.0-', '3.1.0-rc..1', '3.1.0.99999', '3.1.0/../beta')) {
    try { $null = & $getInfo $project $version } catch { continue }
    throw "Invalid release version accepted: $version"
}
Write-Host "PASS Release metadata, installer, main window, GUI default $($default.Version), local names, versioned GitHub links and numeric fields."
