# Deploy NetControl to a Raspberry Pi

Publishes NetControl as a **self-contained, single-file `linux-arm64`** binary (no .NET
runtime needed on the Pi) and ships it over SSH as a systemd service.

## Files
- `deploy.ps1` — publish + copy + restart (run from Windows PowerShell).
- `netcontrol.service` — systemd unit template.
- `netcontrol-update.sh`, `.service`, `.path` — the helper that installs new GitHub releases.

## One-time setup on the Pi
```bash
sudo apt-get update
sudo apt-get install -y libpcap0.8          # SharpPcap needs libpcap at runtime
# NetControl is a GUI app — it needs a display. On a Pi with a desktop, nothing more.
# Headless? See the DISPLAY notes in netcontrol.service (xvfb-run) before deploying.
```
The remote step runs `sudo` over an interactive terminal (`ssh -t`), so you'll be
**prompted for your sudo password** during deploy — no special setup needed.

Optional: to skip the prompt (e.g. for unattended/CI deploys), enable passwordless sudo
for your user on the Pi:
```bash
echo "$USER ALL=(ALL) NOPASSWD:ALL" | sudo tee /etc/sudoers.d/$USER-nopasswd
sudo chmod 440 /etc/sudoers.d/$USER-nopasswd
```

## Configure the target (PowerShell, on your Windows box)
```powershell
$env:PI_HOST     = "192.168.1.50"   # required: your Pi's IP or hostname
$env:PI_USER     = "pi"             # default: pi
$env:SSH_PORT    = "22"             # default: 22
$env:REMOTE_DIR  = "/opt/netcontrol"# default: /opt/netcontrol
$env:SERVICE_NAME= "netcontrol"     # default: netcontrol
```
Anything you don't set uses the default shown.

## Deploy
```powershell
# First deploy — also installs & enables the systemd service:
./deploy/deploy.ps1 -InstallService

# Every deploy after that (build, copy, restart):
./deploy/deploy.ps1

# Re-deploy the last build without rebuilding:
./deploy/deploy.ps1 -SkipPublish
```

## What the script does
1. `dotnet publish -r linux-arm64 --self-contained -p:PublishSingleFile=true …` →
   one file in `deploy/_build/linux-arm64/NetControl` (~45 MB).
2. `scp` it to `/tmp/NetControl.deploy` on the Pi.
3. Over SSH: `install` it into `REMOTE_DIR`, **strip any file capabilities** (caps come
   from the unit's `AmbientCapabilities` so child `tc` processes inherit them — see
   below), and — with `-InstallService` — **enable kernel IP forwarding** (see below),
   install the unit, then `systemctl restart` and print status.

## Updating from GitHub
Once a release with the updater is on the Pi, you don't need this script for new versions. When a
release is out, the app shows a bar with **Update**. Without a screen, do the same over SSH:
```bash
sudo systemctl start netcontrol-update      # install the latest release now
cat /run/netcontrol-update/status           # what happened
journalctl -u netcontrol-update             # the details
```
The helper checks the download's SHA-256, confirms the build runs on the Pi, keeps the old version
as `NetControl.previous`, and puts it back if the new one keeps crashing.

**Installed before the updater existed?** Run `./deploy/deploy.ps1 -InstallService` once more
(add `-Headless` if you used it before). Until then the app only shows a download link.

The app itself has no write access to its program file. It can only ask the root-owned helper to
install the latest release of `Azaki12/selfishnet`.

## Launching / controlling it on the Pi
The service is set to **`Restart=always`**, so NetControl relaunches on its own if it
exits for any reason — including you closing the window. Nothing to do; it comes back in
a few seconds. To drive it by hand:
```bash
sudo systemctl start netcontrol      # launch it now (if not running)
sudo systemctl restart netcontrol    # relaunch (works whether running or not)
sudo systemctl stop netcontrol       # stop it (stays down until next start/boot)
systemctl status netcontrol          # is it running?
journalctl -u netcontrol -b -f       # follow its live logs
```
Want closing the window to *stick* instead of auto-relaunching? Change `Restart=always`
to `Restart=on-failure` in `netcontrol.service`, redeploy with `-InstallService` (or edit
`/etc/systemd/system/netcontrol.service` on the Pi and `sudo systemctl daemon-reload`).

## Why limiting "blocks" on the Pi — and the fix
On **Windows**, NetControl forwards the ARP-redirected packets itself (userland) and
shapes them in the app. On **Linux** it instead relies on the **kernel** to forward the
redirected traffic and shapes it with `tc`. That kernel forwarding only happens when
`net.ipv4.ip_forward=1` — but Raspberry Pi OS **defaults it to `0`**, and nothing in the
app turns it on. So a spoofed device's packets reach the Pi and are **dropped** — which
looks exactly like a block, not a limit. (This is why it only misbehaved on the Pi.)

`deploy.ps1 -InstallService` now fixes this: it writes
`/etc/sysctl.d/99-netcontrol.conf` with `net.ipv4.ip_forward=1` (plus
`send_redirects=0` so the spoof holds) and applies it. It's persistent across reboots,
and the deploy prints `ip_forward is now: 1` so you can confirm.

Verify by hand any time:
```bash
sysctl net.ipv4.ip_forward          # must be 1; if 0, limiting will black-hole devices
```
If limiting still blocks after forwarding is on, check for shaper errors:
```bash
journalctl -u netcontrol -b --no-pager | grep -E 'TC|SPOOF|SHAPER'
```

### Why limiting did nothing even with forwarding on (capabilities)
The app shapes traffic by shelling out to `tc`, which needs `CAP_NET_ADMIN`. That
capability is granted by the unit's `AmbientCapabilities` **so it's inherited by child
processes** like `tc`. The gotcha: if the NetControl binary carries *file* capabilities
(from `setcap`), the kernel **clears the ambient set at exec** (`capabilities(7)`), so
`tc` inherits nothing and every command fails with `RTNETLINK answers: Operation not
permitted`. The app keeps running and spoofing, but shaping silently no-ops — looks like
"doesn't block, doesn't limit."

The deploy therefore **does not** `setcap` the binary and actively strips any file caps a
previous deploy left on it. **Never run `setcap` on `/opt/netcontrol/NetControl`** — if
you do, re-strip it: `sudo setcap -r /opt/netcontrol/NetControl && sudo systemctl restart
netcontrol`. Confirm shaping works by applying a limit and checking the class rate:
```bash
sudo tc -s class show dev eth0     # expect htb classes at your cap (KB/s x 8 = kbit)
```
(If `tc qdisc show dev eth0` shows `mq`/`fq_codel` instead of `htb` while a limit is set,
the caps aren't reaching `tc`.)

## Notes & caveats
- **Display:** Avalonia is a desktop GUI toolkit, so the service needs an X/Wayland
  session. The unit targets `DISPLAY=:0` / `graphical.target`; for a headless Pi use
  the `xvfb-run` variant documented inside `netcontrol.service`.
- **Capabilities vs root:** the unit grants `CAP_NET_RAW`/`CAP_NET_ADMIN` instead of
  running as root. If capture still fails, confirm `libpcap0.8` is installed.
- **Build output** (`deploy/_build/`) is git-ignored.

## Data at rest — what the encryption does and doesn't protect

NetControl encrypts everything it saves (device settings, remembered options, and the
per-day usage history) with **AES-256-GCM**. The data key is protected per platform:

- **Windows:** sealed with **DPAPI** for the current user.
- **Linux/macOS:** the key file is **owner-only (`chmod 600`)**, so the service user's
  files aren't readable by other accounts on the box.

The files also give nothing away from the outside. They sit in a per-user location derived at
runtime, with names that differ on every device and no readable header. Data from versions up to
1.1.0 is moved there on first start and the old folder is removed, so going back to one of those
versions starts with empty settings. Hidden names stop programs that look for a known path, not a
targeted one that knows this code; that is what the encryption is for.

This protects the data against **another user on the machine, a stolen or copied file, and
a copy moved to another PC** — a foreign or tampered file fails closed (loads as empty,
never as plaintext). It deliberately does **not** protect against a program already running
as the same user: that process can read the files, because the key is available to that
user by design. Closing that gap would require a password typed at every launch, which the
unattended systemd service and the scan-and-spoof-on-launch behaviour rely on not needing.
Keep the service account restricted to people who are already trusted with the captured
traffic itself.
