param(
    [Parameter(Mandatory = $true)][string]$WebExe,
    [Parameter(Mandatory = $true)][string]$Case
)

$ErrorActionPreference = 'Stop'

function Open-Listener($Address, $Port = 0) {
    $listener = [Net.Sockets.TcpListener]::new($Address, $Port)
    $listener.ExclusiveAddressUse = $true
    $listener.Start()
    return $listener
}

function Read-Output($Path) {
    $file = [IO.File]::Open($Path, 'Open', 'Read', 'ReadWrite')
    $reader = [IO.StreamReader]::new($file)
    try { return $reader.ReadToEnd() } finally { $reader.Dispose() }
}

function Assert-ApiOk($Address, $Path) {
    $request = [Net.HttpWebRequest]::Create("http://${Address}:$port$Path")
    $request.Proxy = $null
    $request.Headers["X-ESNetauth-Token"] = [IO.File]::ReadAllText((Join-Path $work "config.json.api-token"))
    $request.AllowAutoRedirect = $false
    $request.Timeout = 2000
    $request.ReadWriteTimeout = 2000
    $request.KeepAlive = $false
    try {
        $response = $request.GetResponse()
    } catch [Net.WebException] {
        if ($_.Exception.Response) {
            $status = [int]$_.Exception.Response.StatusCode
            $_.Exception.Response.Dispose()
            throw "GET $Path returned HTTP $status"
        }
        throw
    }
    try {
        if ($response.StatusCode -ne 200 -or $response.ContentType -cne 'application/json; charset=utf-8') {
            throw "GET $Path returned HTTP $([int]$response.StatusCode), Content-Type $($response.ContentType)"
        }
        $reader = [IO.StreamReader]::new($response.GetResponseStream())
        try {
            $body = $reader.ReadToEnd()
            if (!$body.Contains('"version"')) {
                throw "GET $Path missing version field: $body"
            }
        } finally {
            $reader.Dispose()
        }
    } finally {
        $response.Dispose()
    }
}

function Assert-NotFound($Address, $Path) {
    $request = [Net.HttpWebRequest]::Create("http://${Address}:$port$Path")
    $request.Proxy = $null
    $request.AllowAutoRedirect = $false
    $request.Timeout = 2000
    $request.ReadWriteTimeout = 2000
    $request.KeepAlive = $false
    try {
        $response = $request.GetResponse()
        $status = [int]$response.StatusCode
        $response.Dispose()
        throw "GET $Path expected 404, got HTTP $status"
    } catch [Net.WebException] {
        if (!$_.Exception.Response) { throw }
        $status = [int]$_.Exception.Response.StatusCode
        $_.Exception.Response.Dispose()
        if ($status -ne 404) { throw "GET $Path expected 404, got HTTP $status" }
    }
}

$v4 = [Net.IPAddress]::Loopback
$v6 = [Net.IPAddress]::IPv6Loopback
if ($Case -in 'dual_stack', 'ipv6_occupied') {
    try {
        $probe = Open-Listener $v6
        $probe.Stop()
    } catch {
        $cause = $_.Exception.GetBaseException()
        if ($cause -isnot [Net.Sockets.SocketException] -or $cause.NativeErrorCode -notin 10043, 10047, 10049, 10050) { throw }
        Write-Output "IPv6 loopback unavailable: WSA $($cause.NativeErrorCode) $($cause.Message)"
        exit 77
    }
}

$work = Join-Path ([IO.Path]::GetTempPath()) ('esnetauth-p5-test-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($work)
$stdout = Join-Path $work 'stdout.txt'
$stderr = Join-Path $work 'stderr.txt'
$reservation = $null
$ipv6Reservation = $null
$child = $null

try {
    $argsForWeb = @('--probe-url', 'http://127.0.0.1:1/')

    $bindConflict = 'bind[^\r\n]+WSA 100(13|48)\b'
    for ($attempt = 1; $attempt -le 3; ++$attempt) {
        $reservation = Open-Listener $v4
        $port = $reservation.LocalEndpoint.Port
        if ($Case -eq 'ipv6_occupied') {
            try {
                $ipv6Reservation = Open-Listener $v6 $port
            } catch {
                $cause = $_.Exception.GetBaseException()
                if ($attempt -eq 3 -or $cause -isnot [Net.Sockets.SocketException] -or
                    $cause.NativeErrorCode -notin 10013, 10048) { throw }
                $reservation.Stop()
                continue
            }
        }

        [IO.File]::WriteAllText((Join-Path $work 'config.json'), ('{{"web_port":{0},"enabled":false}}' -f $port))
        if ($Case -ne 'bind_failure') { $reservation.Stop() }
        $child = Start-Process -FilePath $WebExe -WorkingDirectory $work -ArgumentList $argsForWeb `
            -WindowStyle Hidden -RedirectStandardOutput $stdout -RedirectStandardError $stderr -PassThru
        if ($Case -eq 'bind_failure') { break }

        $address = "http://127.0.0.1:$port/"
        $ready = [Diagnostics.Stopwatch]::StartNew()
        do {
            $output = Read-Output $stdout
            if ($output.Contains($address) -or $child.HasExited) { break }
            Start-Sleep -Milliseconds 30
        } while ($ready.ElapsedMilliseconds -lt 5000)

        if ($child.HasExited) {
            $child.WaitForExit()
            $output = Read-Output $stdout
            if ($output -notmatch $bindConflict -or $attempt -eq 3) {
                throw "Web server exited before listening: $output $([IO.File]::ReadAllText($stderr))"
            }
        } elseif (!$output.Contains($address)) {
            throw "Web server did not announce $address"
        } elseif ($Case -ne 'dual_stack' -or $output -notmatch "警告[^\r\n]+\[::1\][^\r\n]+$bindConflict") {
            break
        } elseif ($attempt -eq 3) {
            throw "Could not reserve a dual-stack port: $output"
        }

        Write-Output "Port $port was occupied during startup. Reserving another port."
        if (!$child.HasExited) { $child.Kill() }
        $child.WaitForExit()
        $child.Dispose()
        $child = $null
        if ($ipv6Reservation) { $ipv6Reservation.Stop(); $ipv6Reservation = $null }
    }
    if ($Case -eq 'bind_failure') {
        if (!$child.WaitForExit(5000) -or $child.ExitCode -eq 0) { throw 'Expected a nonzero exit on an occupied IPv4 port' }
        $output = [IO.File]::ReadAllText($stdout)
        if ($output -notmatch 'WSA 100(13|48)[^\r\n]+：\S' -or $output -notmatch 'config\.json[^\r\n]+web_port') {
            throw "Missing Winsock details or port change instructions: $output"
        }
    } else {
        if ($Case -eq 'selfcheck') {
            if ($output -notmatch '自检通过：GET /health 返回 200（\d+ ms）') { throw $output }
            # Keep the short-lived argument check independent of ShellExecute and the
            # outer test runner's console handles. The invalid option must fail in parsing.
            $usageOut = Join-Path $work 'removed-flag-stdout.txt'
            $usageErr = Join-Path $work 'removed-flag-stderr.txt'
            $removedFlagProc = Start-Process -FilePath $WebExe -WorkingDirectory $work -ArgumentList @('--portal', 'unused') `
                -WindowStyle Hidden -RedirectStandardOutput $usageOut -RedirectStandardError $usageErr -PassThru
            try {
                if (!$removedFlagProc.WaitForExit(5000)) { throw 'Removed --portal flag did not exit' }
                $removedFlagProc.WaitForExit()
                if ($removedFlagProc.ExitCode -eq 0 -or (Read-Output $usageErr) -notmatch 'Usage: ESNetauth_Pro_web') {
                    throw 'Expected argument error when passing removed --portal flag'
                }
            } finally {
                if (!$removedFlagProc.HasExited) { $removedFlagProc.Kill() }
                $removedFlagProc.Dispose()
            }
        }
        if ($Case -eq 'dual_stack') { Assert-ApiOk '[::1]' '/api/status/sys' }
        if ($Case -eq 'ipv6_occupied' -and $output -notmatch '警告：[^\r\n]+\[::1\][^\r\n]+WSA 100(13|48)') { throw $output }
        Assert-ApiOk '127.0.0.1' '/api/status/sys'
        Assert-NotFound '127.0.0.1' '/'
        Assert-NotFound '127.0.0.1' '/assets/js/app.js'
        $output = Read-Output $stdout
        if ($Case -eq 'dual_stack' -and !$output.Contains("http://localhost:$port/")) { throw $output }
    }
    Write-Output "P5 $Case passed on port $port"
} finally {
    if ($child) {
        if (!$child.HasExited) { $child.Kill() }
        $child.WaitForExit()
        $child.Dispose()
    }
    if ($reservation) { $reservation.Stop() }
    if ($ipv6Reservation) { $ipv6Reservation.Stop() }
    $resolved = (Get-Item -LiteralPath $work).FullName
    if ($resolved -eq $work) { Remove-Item -LiteralPath $resolved -Recurse -Force }
}
