# Install (or repair) the XiaoLiScreenshot auto-restart watchdog scheduled task.
# Normally the app installs this itself on first run / from the tray menu;
# this script is only a manual fallback. Run it as the same user who will
# use the app (elevation is not required and can create the task under a
# different account). Writes install_result.txt next to this script;
# the report intentionally contains no full paths or usernames.
$ErrorActionPreference = 'Continue'
$log = Join-Path $PSScriptRoot 'install_result.txt'
$lines = New-Object System.Collections.Generic.List[string]
function Add-Line([string]$s) { $lines.Add($s) }

$candidates = @(
    (Join-Path $env:LOCALAPPDATA 'XiaoLiScreenshot\XiaoLiScreenshot.exe'),
    (Join-Path $PSScriptRoot 'XiaoLiScreenshot.exe')
)
$exe = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1

if (-not $exe) {
    Add-Line "RESULT=FAIL reason=exe-not-found (looked in %LOCALAPPDATA%\XiaoLiScreenshot and next to this script)"
    [IO.File]::WriteAllLines($log, $lines)
    exit 1
}
Add-Line "exe=XiaoLiScreenshot.exe (found)"

$taskName = 'XiaoLiScreenshot-AutoRestart'
$tr = '"' + $exe + '" --watchdog'

& schtasks /delete /tn $taskName /f *> $null
$createOut = & schtasks /create /tn $taskName /tr $tr /sc minute /mo 10 /f 2>&1
$createCode = $LASTEXITCODE
Add-Line ("create_exit=" + $createCode)
foreach ($l in $createOut) {
    # schtasks output may echo the full exe path (with username); redact it
    $clean = ("$l" -replace [regex]::Escape($env:USERPROFILE), '%USERPROFILE%') -replace [regex]::Escape($env:USERNAME), '<user>'
    Add-Line ("create> " + $clean)
}

if ($createCode -ne 0) {
    Add-Line "RESULT=FAIL reason=create-failed"
    [IO.File]::WriteAllLines($log, $lines)
    exit 1
}

& schtasks /change /tn $taskName /enable *> $null
# Clear the off/exited flags, otherwise --watchdog exits immediately and
# this manual install silently does nothing.
$stateDir = Join-Path $env:LOCALAPPDATA 'XiaoLiScreenshot'
foreach ($flag in @('watchdog_off.flag', 'user_exit.flag')) {
    $fp = Join-Path $stateDir $flag
    if (Test-Path $fp) { Remove-Item $fp -Force -ErrorAction SilentlyContinue }
}
Add-Line "flags_cleared=watchdog_off,user_exit"
Add-Line "RESULT=OK"
[IO.File]::WriteAllLines($log, $lines)
exit 0
