param(
    [Parameter(Mandatory = $true)][string]$ExePath
)

$ErrorActionPreference = 'Stop'

# ESNetauth_Pro.exe embeds a requireAdministrator UAC manifest; CreateProcess from a
# non-elevated shell fails with ERROR_ELEVATION_REQUIRED (740). Skip cleanly when not elevated.
$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Output "SKIP: ESNetauth_Pro.exe requires administrator elevation (UAC manifest); current process is not elevated"
    exit 77
}

if (!(Test-Path -LiteralPath $ExePath)) {
    Write-Output "SKIP: single exe not built yet at $ExePath"
    exit 77
}

$exeDir = Split-Path -Parent $ExePath
$hostDll = Join-Path $exeDir 'ESNetauthProHost.dll'
if (!(Test-Path -LiteralPath $hostDll)) {
    Write-Output "SKIP: ESNetauthProHost.dll not found alongside $ExePath"
    exit 77
}

$work = Join-Path ([IO.Path]::GetTempPath()) ('esnetauth-single-exe-test-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($work)

function Invoke-SingleExe {
    param(
        [string[]]$Arguments,
        [int]$TimeoutMs = 8000
    )
    $outFile = Join-Path $work ('out-' + [guid]::NewGuid().ToString('N') + '.txt')
    $errFile = Join-Path $work ('err-' + [guid]::NewGuid().ToString('N') + '.txt')
    $proc = Start-Process -FilePath $ExePath -ArgumentList $Arguments -WorkingDirectory $work `
        -RedirectStandardOutput $outFile -RedirectStandardError $errFile -PassThru
    $null = $proc.Handle
    try {
        if (!$proc.WaitForExit($TimeoutMs)) {
            $proc.Kill()
            $proc.WaitForExit()
            throw "ESNetauth_Pro.exe timed out (args: $($Arguments -join ' '))"
        }
        $proc.WaitForExit()
        $stdout = if (Test-Path -LiteralPath $outFile) { [IO.File]::ReadAllText($outFile) } else { '' }
        $stderr = if (Test-Path -LiteralPath $errFile) { [IO.File]::ReadAllText($errFile) } else { '' }
        return [pscustomobject]@{
            ExitCode = $proc.ExitCode
            StdOut   = $stdout
            StdErr   = $stderr
        }
    } finally {
        $proc.Dispose()
    }
}

try {
    # 1. --help (lowercase and uppercase)
    foreach ($flag in @('--help', '--HELP')) {
        $r = Invoke-SingleExe -Arguments @($flag)
        if ($r.ExitCode -ne 0 -or $r.StdOut -notmatch 'Usage:' -or $r.StdOut -notmatch '--headless') {
            throw "Unexpected result for ${flag}: rc=$($r.ExitCode) out=$($r.StdOut) err=$($r.StdErr)"
        }
    }

    # 2. --headless --help
    $r = Invoke-SingleExe -Arguments @('--headless', '--help')
    if ($r.ExitCode -ne 0 -or $r.StdOut -notmatch 'Usage:') {
        throw "Unexpected result for --headless --help: rc=$($r.ExitCode) out=$($r.StdOut) err=$($r.StdErr)"
    }

    # 3. --headless --check-config (valid / invalid / missing path)
    $validCfg = Join-Path $work 'valid-config.json'
    [IO.File]::WriteAllText($validCfg, '{"enabled":false}')
    $r = Invoke-SingleExe -Arguments @('--headless', '--check-config', $validCfg)
    if ($r.ExitCode -ne 0 -or $r.StdOut -notmatch 'Configuration OK') {
        throw "Unexpected result for valid --check-config: rc=$($r.ExitCode) out=$($r.StdOut) err=$($r.StdErr)"
    }

    $invalidCfg = Join-Path $work 'invalid-config.json'
    [IO.File]::WriteAllText($invalidCfg, '{"portal_port":-1}')
    $r = Invoke-SingleExe -Arguments @('--headless', '--check-config', $invalidCfg)
    if ($r.ExitCode -ne 1 -or $r.StdErr -notmatch 'portal_port') {
        throw "Unexpected result for invalid --check-config: rc=$($r.ExitCode) out=$($r.StdOut) err=$($r.StdErr)"
    }

    $r = Invoke-SingleExe -Arguments @('--headless', '--check-config')
    if ($r.ExitCode -ne 2 -or $r.StdErr -notmatch 'Usage:') {
        throw "Unexpected result for missing-arg --check-config: rc=$($r.ExitCode) out=$($r.StdOut) err=$($r.StdErr)"
    }

    # 4. --headless once against a local loopback HTTP 204 server
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    $stubPort = $listener.LocalEndpoint.Port
    $acceptTask = $listener.AcceptTcpClientAsync()
    try {
        $probeUrl = "http://127.0.0.1:$stubPort/generate_204"
        $outFile = Join-Path $work 'once-out.txt'
        $errFile = Join-Path $work 'once-err.txt'
        $proc = Start-Process -FilePath $ExePath `
            -ArgumentList @('--headless', 'once', '--probe-url', $probeUrl) `
            -WorkingDirectory $work `
            -RedirectStandardOutput $outFile -RedirectStandardError $errFile -PassThru
        $null = $proc.Handle
        try {
            if (!$acceptTask.Wait(5000)) { throw 'Local 204 stub did not receive probe connection' }
            $client = $acceptTask.Result
            try {
                $stream = $client.GetStream()
                $buf = New-Object byte[] 1024
                $stream.ReadTimeout = 2000
                [void]$stream.Read($buf, 0, $buf.Length)
                $resp = [Text.Encoding]::ASCII.GetBytes("HTTP/1.1 204 No Content`r`nContent-Length: 0`r`nConnection: close`r`n`r`n")
                $stream.Write($resp, 0, $resp.Length)
                $stream.Flush()
            } finally {
                $client.Dispose()
            }
            if (!$proc.WaitForExit(5000)) {
                $proc.Kill()
                $proc.WaitForExit()
                throw 'ESNetauth_Pro.exe --headless once timed out'
            }
            $proc.WaitForExit()
            $outText = [IO.File]::ReadAllText($outFile)
            if ($proc.ExitCode -ne 0 -or $outText -notmatch 'Internet available \(HTTP 204\)') {
                throw "Unexpected once result: rc=$($proc.ExitCode) out=$outText err=$([IO.File]::ReadAllText($errFile))"
            }
        } finally {
            $proc.Dispose()
        }
    } finally {
        $listener.Stop()
    }

    # 5. Redirected stdout/stderr with missing config must NOT hang in pause_if_interactive (_getch)
    $missingCfg = Join-Path $work 'auto-created.json'
    $r = Invoke-SingleExe -Arguments @('--headless', 'run', $missingCfg) -TimeoutMs 5000
    if ($r.ExitCode -ne 0 -or !(Test-Path -LiteralPath $missingCfg)) {
        throw "Redirected missing-config run failed: rc=$($r.ExitCode) out=$($r.StdOut) err=$($r.StdErr)"
    }

    # 6. Redirected stdout/stderr with corrupt config must NOT hang in pause_if_interactive (_getch)
    $corruptCfg = Join-Path $work 'corrupt.json'
    [IO.File]::WriteAllText($corruptCfg, '{not valid json')
    $r = Invoke-SingleExe -Arguments @('--headless', 'run', $corruptCfg) -TimeoutMs 5000
    if ($r.ExitCode -ne 1) {
        throw "Redirected corrupt-config run failed: rc=$($r.ExitCode) out=$($r.StdOut) err=$($r.StdErr)"
    }

    # 7. Exact cmd /c output-only redirection (stdin not redirected) must NOT hang in _getch
    $cmdMissingCfg = Join-Path $work 'cmd-created.json'
    $cmdOut = Join-Path $work 'cmd-out.txt'
    $cmdErr = Join-Path $work 'cmd-err.txt'
    $cmdLine = "/c `"`"$ExePath`" --headless run `"$cmdMissingCfg`" > `"$cmdOut`" 2> `"$cmdErr`"`""
    $cmdProc = Start-Process -FilePath 'cmd.exe' -ArgumentList $cmdLine -WorkingDirectory $work -WindowStyle Hidden -PassThru
    $null = $cmdProc.Handle
    try {
        if (!$cmdProc.WaitForExit(8000)) {
            $cmdProc.Kill()
            $cmdProc.WaitForExit()
            throw 'cmd /c redirected --headless run hung (likely in pause_if_interactive)'
        }
        $cmdProc.WaitForExit()
        if ($cmdProc.ExitCode -ne 0 -or !(Test-Path -LiteralPath $cmdMissingCfg)) {
            throw "cmd /c redirected --headless run failed: rc=$($cmdProc.ExitCode)"
        }
    } finally {
        $cmdProc.Dispose()
    }

    Write-Output "single_exe.headless_cli passed ($ExePath)"
} finally {
    $resolved = (Get-Item -LiteralPath $work).FullName
    if ($resolved -eq $work) { Remove-Item -LiteralPath $resolved -Recurse -Force }
}
