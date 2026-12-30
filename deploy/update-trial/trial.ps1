# One update of the client on an empty Windows computer: connect the old version to a stand-in board, press Update on its
# page, and check what runs afterwards. See README.md, "Update trial".
param(
    [Parameter(Mandatory)][ValidateSet('good', 'cant-serve', 'hangs')][string]$Case,
    [Parameter(Mandatory)][ValidateSet('folder', 'tool')][string]$Install,
    [Parameter(Mandatory)][string]$OldExe,   # the installed command of the old version
    [Parameter(Mandatory)][string]$NewZip)   # the new version as it is published
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$tmp = $env:RUNNER_TEMP
$log = Join-Path $tmp 'board.log'; $out = Join-Path $tmp 'client.out'; $err = Join-Path $tmp 'client.err'
$settings = Join-Path $env:APPDATA 'coordboard'
$pointer = Join-Path $settings 'client-build.json'
$results = [System.Collections.Generic.List[string]]::new()
$failed = $false
function Say([string]$Line) { $l = "$((Get-Date).ToUniversalTime().ToString('HH:mm:ss')) $Line"; Write-Host $l; $results.Add($l) }
function Check([bool]$Ok, [string]$What) { if ($Ok) { Say "ok    $What" } else { $script:failed = $true; Say "FAIL  $What" } }
function Need([bool]$Ok, [string]$What) { Check $Ok $What; if (-not $Ok) { throw "stopped: $What" } }
function OwnerOf([int]$Port) {
    $c = Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1
    $p = if ($c) { Get-Process -Id $c.OwningProcess -ErrorAction SilentlyContinue }
    # Read now: a process that has ended does not tell its path any more.
    if ($p -and $p.Path) { [pscustomobject]@{ Id = $p.Id; Path = $p.Path } }
}
function WaitFor([scriptblock]$What, [int]$Seconds) {
    $until = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $until) { $r = & $What; if ($r) { return $r }; Start-Sleep -Milliseconds 500 }
}
function Text([string]$File) { "$(Get-Content $File -Raw -ErrorAction SilentlyContinue)" }
function Version([string]$Exe) { (& $Exe --version | Out-String).Trim() }
function Enrolments { @(Select-String -Path $log -Pattern '^POST .*/devices/enroll').Count }

try {
    # The build the board offers: the published zip, or the same build that no longer starts as a client.
    $offered = Join-Path $tmp 'offered'; New-Item -ItemType Directory $offered | Out-Null
    $unpacked = Join-Path $tmp 'new'; Expand-Archive $NewZip $unpacked
    $new = Version (Join-Path $unpacked 'coordboard-client.exe')
    $file = Split-Path $NewZip -Leaf
    if ($Case -eq 'good') { Copy-Item $NewZip $offered }
    else {
        Rename-Item (Join-Path $unpacked 'coordboard-client.exe') 'client-real.exe'
        & "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo "/out:$unpacked\coordboard-client.exe" "$PSScriptRoot\broken.cs"
        if ($Case -eq 'hangs') { Set-Content (Join-Path $unpacked 'hang') 'yes' }
        Compress-Archive "$unpacked\*" (Join-Path $offered $file)
    }
    $zip = Get-Item (Join-Path $offered $file)
    @{ version = $new; builds = @(@{ os = 'win-x64'; file = $file; size = $zip.Length; sha256 = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLower() }) } |
        ConvertTo-Json -Depth 5 | Set-Content (Join-Path $offered 'latest.json') -Encoding ascii
    Start-Process (Get-Command python).Source -ArgumentList "`"$PSScriptRoot\board.py`" 5099 `"$offered`" `"$log`"" -WindowStyle Hidden

    $old = Version $OldExe
    Say "case '$Case', installed as '$Install': $old -> $new"
    Need ($old -ne $new) 'the two versions differ'

    # Connect once, then run the way it runs on every other day: an update must not need the sign-in again.
    # With a code: without --code it signs in through a browser, where nobody presses (CB-4186).
    Start-Process $OldExe -ArgumentList 'connect --server http://127.0.0.1:5099 --project TST --code' -RedirectStandardOutput $out -RedirectStandardError $err -WindowStyle Hidden
    Need ([bool](WaitFor { (Text $out) -match 'Signed in to project TST' } 90)) 'the old client signed in and enrolled this computer'
    $null = (Text $out) -match 'listening on http://127\.0\.0\.1:(\d+)'; $port = [int]$Matches[1]
    Stop-Process -Id (OwnerOf $port).Id -Force
    Need ([bool](WaitFor { -not (OwnerOf $port) } 30)) 'stopped it'
    $work = Join-Path $tmp 'work'; New-Item -ItemType Directory $work | Out-Null; git init --quiet $work
    $config = Join-Path $settings 'client.json'
    $json = Get-Content $config -Raw | ConvertFrom-Json -AsHashtable
    $json['agents'] = @{ 'trial-agent' = @{ workDir = $work; app = 'codex' } }
    $json | ConvertTo-Json -Depth 20 | Set-Content $config
    Start-Process $OldExe -ArgumentList 'serve' -RedirectStandardOutput $out -RedirectStandardError $err -WindowStyle Hidden
    $before = WaitFor { OwnerOf $port } 60
    Need ([bool]$before) "the old client runs (pid $($before.Id), $($before.Path))"
    Need ([bool](WaitFor { (Text $out) -match 'Open the local UI: (\S+)' } 30)) 'it printed the link to its page'
    $null = (Text $out) -match 'Open the local UI: (\S+)'; $env:TRIAL_LINK = $Matches[1]

    function Reports([string]$Of) { @(Select-String -Path $log -SimpleMatch "`"clientVersion`":`"$($Of.Replace('+', '\u002B'))`"").Count }
    $null = WaitFor { (Reports $old) -gt 0 } 60
    $oldReports = Reports $old
    $answer = Join-Path $tmp 'press.json'
    node (Join-Path $PSScriptRoot 'press.mjs') $answer
    $page = Get-Content $answer -Raw | ConvertFrom-Json
    if ($page.pressedAt) { Say "Update pressed at $($page.pressedAt.ToUniversalTime().ToString('HH:mm:ss'))" }
    if ($page.endedAt) { Say "the page said how it ended after $([int]($page.endedAt - $page.pressedAt).TotalSeconds) s: $($page.pageSays)" }
    Check ([bool]$page.endedAt) 'the page says how the update ended'
    if ($page.endedAt -and $page.neededReload) { Say 'note  the open page did not show it by itself: it was loaded again' }

    $after = WaitFor { $p = OwnerOf $port; if ($p -and $p.Id -ne $before.Id) { $p } } 60
    Check ([bool]$after) 'a client runs again without help'
    if ($after) {
        $wanted = if ($Case -eq 'good') { $new } else { $old }
        Say "now running: pid $($after.Id), $($after.Path)"
        Check ($page.after -and $page.after.version -eq $wanted) "it is $wanted"
        if ($Case -eq 'good') { Check ($after.Path -ne $before.Path) 'from a folder of its own' }
        else { Check ($after.Path -eq $before.Path) 'the program that ran before' }
        Check (-not (Get-Process -Id $before.Id -ErrorAction SilentlyContinue)) 'the old process has ended'
        $a = $page.after
        Check ($a -and $a.device.status -eq 'approved' -and $a.device.signedIn) 'the computer is approved and signed in'
        Check ($a -and $a.device.deviceId -eq $page.before.device.deviceId -and (Enrolments) -eq 1) 'with the sign-in from before: it enrolled once, before the update'
        Check ($a -and @($a.agents.handle) -contains 'trial-agent') 'its agent is there'
        Check ((Get-Content $config -Raw | ConvertFrom-Json).agents.'trial-agent'.workDir -eq $work) 'with its folder'
        $known = if ($Case -eq 'good') { 0 } else { $oldReports }
        Check ([bool](WaitFor { (Reports $wanted) -gt $known } 90)) 'it reports its version to the board again'
    }
    $said = if (Test-Path $pointer) { (Get-Content $pointer -Raw | ConvertFrom-Json).lastUpdate }
    if ($Case -eq 'good') { Check ($said -and $said.outcome -eq 'updated') 'recorded as updated' }
    else {
        Check ($said -and $said.outcome -eq 'rolled_back' -and $said.reason) 'recorded as rolled back, with a reason'
        Check ($said -and $page.pageSays -and $page.pageSays.Contains($said.reason)) 'the page names that reason'
        # The update helper is a program of the new build and watches the old client for 10 seconds before it ends (CB-3446).
        Check ([bool](WaitFor { @(Get-CimInstance Win32_Process | Where-Object { "$($_.ExecutablePath)" -like '*coordboard-cb-client-*' }).Count -eq 0 } 30)) 'nothing of the failed build runs on'
    }

    # The computer starts again, or a person starts the client that did not come back: the installed command must do.
    if ($after) { Stop-Process -Id $after.Id -Force; $null = WaitFor { -not (OwnerOf $port) } 30 }
    Start-Process $OldExe -ArgumentList 'serve' -WindowStyle Hidden
    $again = WaitFor { OwnerOf $port } 90
    $right = if ($after) { $after.Path } else { $before.Path }
    Check ($again -and $again.Path -eq $right) "started by hand, the installed command runs $right"
} catch {
    $failed = $true; Say "FAIL  $($_.Exception.Message)"
} finally {
    '--- client'; Get-Content $out, $err -ErrorAction SilentlyContinue | Where-Object { $_ -notmatch 'local UI' }
    '--- update log'; Get-Content (Join-Path $settings 'client-update.log') -ErrorAction SilentlyContinue
    '--- board'; Get-Content $log -ErrorAction SilentlyContinue | ForEach-Object { $_.Substring(0, [Math]::Min(160, $_.Length)) } | Group-Object | ForEach-Object { "$($_.Count)x $($_.Name)" }
    if ($env:GITHUB_STEP_SUMMARY) { "### $Case, $Install`: $(if ($failed) { 'FAILED' } else { 'passed' })", '```', $results, '```' | Add-Content $env:GITHUB_STEP_SUMMARY }
}
if ($failed) { exit 1 }
"PASSED ($Case, $Install)"
