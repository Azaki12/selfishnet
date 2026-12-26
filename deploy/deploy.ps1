<#
.SYNOPSIS
    Publish NetControl self-contained (single file, linux-arm64) and deploy it to a
    Raspberry Pi over SSH, then restart its systemd service.

.DESCRIPTION
    Runs from Windows PowerShell using the built-in OpenSSH client (ssh/scp) — nothing
    else to install. Steps:
      1. dotnet publish  -> one self-contained file (no .NET runtime needed on the Pi)
      2. scp the file to a staging path on the Pi
      3. install it into place, grant raw-capture capabilities, restart the service

.PARAMETER InstallService
    Also install the systemd units (the service and its GitHub update helper) and enable
    them. Use this on the FIRST deploy, and once to add the update helper to an older install.

.PARAMETER SkipPublish
    Deploy whatever is already in deploy/_build/linux-arm64 without rebuilding.

.EXAMPLE
    $env:PI_HOST = "192.168.1.50"; $env:PI_USER = "pi"
    ./deploy/deploy.ps1 -InstallService      # first time
    ./deploy/deploy.ps1                       # every time after

.NOTES
    Configure the target with environment variables (placeholders used otherwise):
      PI_HOST       Pi hostname or IP           (default: raspberrypi.local)
      PI_USER       SSH user                    (default: pi)
      SSH_PORT      SSH port                    (default: 22)
      REMOTE_DIR    install dir on the Pi       (default: /opt/netcontrol)
      SERVICE_NAME  systemd service name        (default: netcontrol)

    The remote user needs passwordless sudo for install/systemctl (standard on Pi OS
    for the default user). Verify with:  ssh pi@host "sudo -n true && echo ok"
#>
[CmdletBinding()]
param(
    [switch]$InstallService,
    [switch]$SkipPublish,
    [switch]$Headless
)

$ErrorActionPreference = 'Stop'

# ----------------------------------------------------------------------------------
# Config — override any of these via environment variables.
# ----------------------------------------------------------------------------------
function Get-EnvOrDefault($name, $default) {
    $v = [Environment]::GetEnvironmentVariable($name)
    if ([string]::IsNullOrWhiteSpace($v)) { return $default } else { return $v }
}

$PiHost      = Get-EnvOrDefault 'PI_HOST'      'levi.local'
$PiUser      = Get-EnvOrDefault 'PI_USER'      'ahmed'
$SshPort     = Get-EnvOrDefault 'SSH_PORT'     '22'
$RemoteDir   = Get-EnvOrDefault 'REMOTE_DIR'   '/opt/netcontrol'
$ServiceName = Get-EnvOrDefault 'SERVICE_NAME' 'netcontrol'

$Rid     = 'linux-arm64'
$AppName = 'NetControl'
$Remote  = "$PiUser@$PiHost"

# Resolve repo-relative paths from this script's location (deploy/).
$ScriptDir  = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot   = Split-Path -Parent $ScriptDir
$Project    = Join-Path $RepoRoot 'NetControl/NetControl.csproj'
$OutDir     = Join-Path $ScriptDir "_build/$Rid"
$Binary     = Join-Path $OutDir $AppName
$UnitFile   = Join-Path $ScriptDir 'netcontrol.service'

# Fills in a template and copies it to the Pi with LF line endings and no BOM.
function Send-Template($path, $remotePath, [scriptblock]$change = { param($t) $t }) {
    $text = [System.IO.File]::ReadAllText($path)
    $text = $text.Replace('__NC_DIR__', $RemoteDir).Replace('__NC_USER__', $PiUser).Replace('__NC_SERVICE__', $ServiceName)
    $text = & $change $text
    $tmp = Join-Path $env:TEMP ([System.IO.Path]::GetFileName($remotePath))
    [System.IO.File]::WriteAllText($tmp, ($text -replace "`r`n", "`n"), (New-Object System.Text.UTF8Encoding($false)))
    try {
        & scp -q -P $SshPort $tmp "${Remote}:$remotePath"
        if ($LASTEXITCODE -ne 0) { throw "scp of $remotePath failed (exit $LASTEXITCODE)." }
    } finally {
        Remove-Item $tmp -ErrorAction SilentlyContinue
    }
}

function Say($msg) { Write-Host "==> $msg" -ForegroundColor Cyan }

if ($PiHost -eq 'raspberrypi.local') {
    Write-Host 'Note: PI_HOST not set - using default raspberrypi.local. Set $env:PI_HOST to your Pi IP or hostname.' -ForegroundColor Yellow
}

# ----------------------------------------------------------------------------------
# 1. Publish — self-contained, single file, trimmed of debug symbols.
# ----------------------------------------------------------------------------------
if (-not $SkipPublish) {
    Say "Publishing $AppName for $Rid (self-contained, single file)..."
    $dotnet = Get-EnvOrDefault 'DOTNET_EXE' 'dotnet'
    & $dotnet publish $Project `
        -c Release -r $Rid --self-contained true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -p:DebugType=none `
        -o $OutDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit $LASTEXITCODE)." }
}

if (-not (Test-Path $Binary)) {
    throw "Published binary not found at $Binary. Run without -SkipPublish first."
}
$sizeMB = [math]::Round((Get-Item $Binary).Length / 1MB, 1)
Say "Built single file: $Binary ($sizeMB MB)"

# ----------------------------------------------------------------------------------
# 2. Copy to a staging path on the Pi (writable without sudo).
# ----------------------------------------------------------------------------------
$Stage = "/tmp/$AppName.deploy"
Say "Copying to ${Remote}:$Stage ..."
& scp -P $SshPort $Binary "${Remote}:$Stage"
if ($LASTEXITCODE -ne 0) { throw "scp of the binary failed (exit $LASTEXITCODE)." }

if ($InstallService) {
    Say "Copying systemd units (User=$PiUser) and the update helper to ${Remote}:/tmp ..."
    Send-Template $UnitFile "/tmp/$ServiceName.service" {
        param($unit)
        if (-not $Headless) { return $unit }
        $unit = $unit.Replace("ExecStart=$RemoteDir/NetControl", "ExecStart=/usr/bin/xvfb-run -a $RemoteDir/NetControl")
        $unit = $unit -replace '(?m)^Environment=DISPLAY=.*\r?\n', ''
        $unit = $unit -replace '(?m)^Environment=XAUTHORITY=.*\r?\n', ''
        $unit = $unit -replace '(?m)^Environment=DBUS_SESSION_BUS_ADDRESS=.*\r?\n', ''
        return $unit.Replace('WantedBy=graphical.target', 'WantedBy=multi-user.target')
    }
    Send-Template (Join-Path $ScriptDir 'netcontrol-update.service') "/tmp/$ServiceName-update.service"
    Send-Template (Join-Path $ScriptDir 'netcontrol-update.path')    "/tmp/$ServiceName-update.path"
    Send-Template (Join-Path $ScriptDir 'netcontrol-update.sh')      "/tmp/$ServiceName-update.sh"
}

# ----------------------------------------------------------------------------------
# 3. Install into place, set capabilities, (optionally install unit), restart.
#    The commands are written to a temp script, copied over, and run via `ssh -t`
#    (which allocates a terminal) so sudo can prompt for your password interactively.
#    If you set up passwordless sudo on the Pi, no prompt appears and it still works.
# ----------------------------------------------------------------------------------
$installUnit = ''
if ($InstallService) {
    $installUnit = @"
# --- Enable kernel IP forwarding (the Linux throttle fix) -------------------------
# On Linux, NetControl shapes traffic with kernel 'tc', which only works if the Pi
# actually FORWARDS the ARP-redirected packets. That needs net.ipv4.ip_forward=1,
# which Raspberry Pi OS defaults to 0 -- so without this, a limited device is
# black-holed (blocked) instead of throttled. Also stop sending ICMP redirects so
# the spoof holds. Written to /etc/sysctl.d so it survives reboots.
printf 'net.ipv4.ip_forward=1\nnet.ipv4.conf.all.send_redirects=0\nnet.ipv4.conf.default.send_redirects=0\n' | sudo tee /etc/sysctl.d/99-netcontrol.conf >/dev/null
sudo sysctl --system >/dev/null || true
echo "ip_forward is now: `$(cat /proc/sys/net/ipv4/ip_forward)  (expected 1)"
# --- Install the systemd unit -----------------------------------------------------
sudo install -D -m 0644 "/tmp/$ServiceName.service" "/etc/systemd/system/$ServiceName.service"
# --- Install the GitHub update helper ---------------------------------------------
command -v curl >/dev/null || sudo apt-get install -y curl
sudo install -D -m 0755 "/tmp/$ServiceName-update.sh" "/usr/local/sbin/$ServiceName-update"
sudo install -D -m 0644 "/tmp/$ServiceName-update.service" "/etc/systemd/system/$ServiceName-update.service"
sudo install -D -m 0644 "/tmp/$ServiceName-update.path" "/etc/systemd/system/$ServiceName-update.path"
rm -f "/tmp/$ServiceName.service" "/tmp/$ServiceName-update.sh" "/tmp/$ServiceName-update.service" "/tmp/$ServiceName-update.path"
sudo systemctl daemon-reload
sudo systemctl enable "$ServiceName"
sudo systemctl enable --now "$ServiceName-update.path"
"@
}

$RemoteScriptName = "$ServiceName-deploy.sh"
$remoteScript = @"
trap 'rm -f "/tmp/$RemoteScriptName"' EXIT
set -e
sudo install -D -m 0755 "/tmp/$AppName.deploy" "$RemoteDir/$AppName"
rm -f "/tmp/$AppName.deploy"
# Capabilities come from systemd's AmbientCapabilities (see the unit), NOT file caps.
# Do NOT setcap the binary: a file with file-capabilities CLEARS the ambient set on
# exec (capabilities(7): P'(ambient)=0 for a privileged file), so child 'tc' processes
# would inherit no CAP_NET_ADMIN and every shaping command fails with EPERM
# ("Operation not permitted"). Strip any file caps a previous deploy left behind so
# ambient inheritance works and 'tc' can actually shape traffic.
sudo setcap -r "$RemoteDir/$AppName" 2>/dev/null || true
$installUnit
sudo systemctl restart "$ServiceName"
sleep 1
sudo systemctl --no-pager --full status "$ServiceName" | head -n 20
"@

# Write with LF line endings and no BOM so bash on the Pi reads it cleanly.
$LocalTmp = Join-Path $env:TEMP $RemoteScriptName
[System.IO.File]::WriteAllText($LocalTmp, ($remoteScript -replace "`r`n", "`n"), (New-Object System.Text.UTF8Encoding($false)))
try {
    Say "Copying remote step to ${Remote}:/tmp/$RemoteScriptName ..."
    & scp -P $SshPort $LocalTmp "${Remote}:/tmp/$RemoteScriptName"
    if ($LASTEXITCODE -ne 0) { throw "scp of the remote step failed (exit $LASTEXITCODE)." }
} finally {
    Remove-Item $LocalTmp -ErrorAction SilentlyContinue
}

Say "Installing and restarting '$ServiceName' on $Remote (enter your sudo password if prompted)..."
& ssh -t -p $SshPort $Remote "bash /tmp/$RemoteScriptName"
if ($LASTEXITCODE -ne 0) { throw "Remote install/restart failed (exit $LASTEXITCODE)." }

Say "Done. $AppName deployed to ${Remote}:$RemoteDir and '$ServiceName' restarted."
