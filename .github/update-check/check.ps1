# A real update on an empty Windows computer: public release from the one-line installer -> Update -> new build.
param([string]$Builds, [switch]$Broken)
$ErrorActionPreference = 'Stop'
$log = Join-Path $env:RUNNER_TEMP 'board.log'
$out = Join-Path $env:RUNNER_TEMP 'client.out'; $err = Join-Path $env:RUNNER_TEMP 'client.err'
$python = (Get-Command python).Source
$version = (Get-Content "$Builds\latest.json" -Raw | ConvertFrom-Json).version
function Check([bool]$Ok, [string]$What) { if ($Ok) { "PASS - $What" } else { throw "FAIL - $What" } }
function OwnerOf([int]$Port) {
    $c = Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($c) { Get-Process -Id $c.OwningProcess -ErrorAction SilentlyContinue }
}
function WaitFor([scriptblock]$What, [int]$Seconds) {
    $until = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $until) { $r = & $What; if ($r) { return $r }; Start-Sleep -Milliseconds 500 }
}
if ($Broken) {
    # The same build, except that it does not start as a client: --version and the update helper still work.
    $file = (Get-Content "$Builds\latest.json" -Raw | ConvertFrom-Json).builds[0].file
    $dir = Join-Path $env:RUNNER_TEMP 'broken'; $offered = Join-Path $env:RUNNER_TEMP 'broken-builds'
    New-Item -ItemType Directory $offered | Out-Null
    Expand-Archive "$Builds\$file" $dir
    Rename-Item "$dir\coordboard-client.exe" 'client-real.exe'
    & "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo "/out:$dir\coordboard-client.exe" .github\update-check\broken.cs
    Compress-Archive "$dir\*" "$offered\$file"
    $size = (Get-Item "$offered\$file").Length; $sha = (Get-FileHash "$offered\$file" -Algorithm SHA256).Hash.ToLower()
    @{ version = $version; builds = @(@{ os = 'win-x64'; file = $file; size = $size; sha256 = $sha }) } | ConvertTo-Json -Depth 5 | Set-Content "$offered\latest.json" -Encoding ascii
    $Builds = $offered
}
$dotnet = @(Get-Command dotnet -All -ErrorAction SilentlyContinue).Count
"dotnet on this computer: $dotnet"
Check ($dotnet -eq 0) 'this computer has no .NET, like a new user''s'
Start-Process $python -ArgumentList ".github/update-check/board.py 5099 `"$Builds`" `"$log`"" -WindowStyle Hidden

try {
    powershell -NoProfile -ExecutionPolicy Bypass -Command "irm https://coordboard.com/install.ps1 | iex"
    $exe = Join-Path $env:LOCALAPPDATA 'Programs\coordboard-client\coordboard-client.exe'
    Check (Test-Path $exe) 'the one-line installer installed the client'
    $old = (& $exe --version | Out-String).Trim(); "installed: $old"
    Check ($old -match '1\.1\.1') 'it is the public v1.1.1'

    Start-Process $exe -ArgumentList 'connect --server http://127.0.0.1:5099 --project TST' -RedirectStandardOutput $out -RedirectStandardError $err -WindowStyle Hidden
    $port = WaitFor { if ((Get-Content $out -Raw -ErrorAction SilentlyContinue) -match 'listening on http://127\.0\.0\.1:(\d+)') { [int]$Matches[1] } } 60
    Check ([bool]$port) "the old client runs (port $port)"
    Check ([bool](WaitFor { (Get-Content $out -Raw) -match 'Signed in to project TST' } 60)) 'the old client is connected'
    $before = OwnerOf $port
    Check ($before.Path -eq $exe) "the running program is the installed one (pid $($before.Id))"

    $answer = (& $exe update 2>&1 | Out-String).Trim(); "update says: $answer (exit $LASTEXITCODE)"
    $pointer = Join-Path $env:APPDATA 'coordboard\client-build.json'
    if ($Broken) {
        Check ([bool](WaitFor { (Get-Content $pointer -Raw -ErrorAction SilentlyContinue) -match '"outcome"\s*:\s*"rolled_back"' } 240)) 'the failed update is recorded as rolled back'
        Get-Content $pointer -Raw
        $back = WaitFor { OwnerOf $port } 60
        Check ($back -and $back.Id -ne $before.Id -and $back.Path -eq $exe) "the old client runs again (pid $($back.Id), $($back.Path))"
        Check ([bool](WaitFor { @(Select-String -Path $log -Pattern '/report .*"clientVersion":"1\.1\.1').Count -ge 2 } 90)) 'the old client is connected to the board again'
        Check ((& $exe --version | Out-String) -match '1\.1\.1') 'the installed command is still 1.1.1'
        'PASS (the way back on Windows)'
        return
    }
    $after = WaitFor { $p = OwnerOf $port; if ($p -and $p.Id -ne $before.Id) { $p } } 180
    Check ([bool]$after) 'another process answers on the port'
    $newPath = $after.Path; "now running: pid $($after.Id), $newPath"
    Check ($after.Path -ne $exe) 'it runs from a new folder'
    Check (-not (Get-Process -Id $before.Id -ErrorAction SilentlyContinue)) 'the old process has ended'
    Check ([bool](WaitFor { (Get-Content $pointer -Raw -ErrorAction SilentlyContinue) -match '"outcome"\s*:\s*"updated"' } 120)) 'the update is recorded as done, no rollback'
    Get-Content $pointer -Raw
    $again = (& $exe update 2>&1 | Out-String).Trim(); "a second update says: $again"
    Check ($again -match 'up to date') 'the new client says that it is up to date'
    Check ([bool](WaitFor { Select-String -Path $log -SimpleMatch ('"clientVersion":"' + $version.Replace('+', '\u002B')) -Quiet } 90)) "the new client reports $version to the board"

    # A restart of the computer: the installed command must start the new build, not the old one.
    Stop-Process -Id $after.Id -Force
    Check ([bool](WaitFor { -not (OwnerOf $port) } 30)) 'stopped'
    Start-Process $exe -ArgumentList 'serve' -WindowStyle Hidden
    $restarted = WaitFor { OwnerOf $port } 90
    "after the restart: pid $($restarted.Id), $($restarted.Path)"
    Check ($restarted -and $newPath -and $restarted.Path -eq $newPath) 'the installed command starts the new build after a restart'
    'PASS (update on Windows)'
} finally {
    '--- client'; Get-Content $out, $err -ErrorAction SilentlyContinue | Where-Object { $_ -notmatch 'local UI' }
    '--- update log'; Get-Content (Join-Path $env:APPDATA 'coordboard\client-update.log') -ErrorAction SilentlyContinue
    '--- board'; Get-Content $log -ErrorAction SilentlyContinue | ForEach-Object { $_.Substring(0, [Math]::Min(200, $_.Length)) } | Group-Object | ForEach-Object { "$($_.Count)x $($_.Name)" }
}
