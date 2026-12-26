# Updates from GitHub releases

**Why:** getting a new version onto each machine means copying files or running the deploy script.
The app should notice a new release and update itself when the user says so.

## Behaviour
- Checks `Azaki12/selfishnet` releases at launch and once a day. Can be turned off (footer version
  button, saved encrypted in `app.dat`). The request carries no personal data, only a generic client name.
- A newer release shows a bar: "Version X is available" with What's new / Update / Later. Later hides
  it until the next daily check or launch. Automatic checks fail silently; "Check now" reports.
- Update = download the build for this platform, verify it against the release's `SHA256SUMS.txt`,
  confirm it runs (`--version`), swap the file, restart. Any failure leaves the current version running.
- The replaced version stays beside the app as `NetControl.previous(.exe)`.

## How each install updates
| Install | Method |
|---|---|
| Windows single file; Linux single file run as root | App swaps its own file and restarts |
| Raspberry Pi service | App asks a root-owned systemd helper, which does the whole update itself |
| macOS, developer builds, Linux with `setcap`, older Pi installs | Notice with a link only |

The Pi app has no write access to its own binary, and giving it that would let any process of that
user gain the service's network capabilities. So the app can only *ask*: it creates a request file, and
the helper always installs the latest release of the fixed repository. Nothing in the request is read.
The helper goes back to the previous version if the new one keeps crashing.

## Approaches considered
Notify only (Pi stays manual); **one click (chosen)**; fully automatic (restarts the network control
unasked, and spreads a bad release everywhere).

## Versions
Release builds take their version from the tag. Local builds take the latest `v*` git tag, so they no
longer all claim 1.0.0. Tags with a suffix (`v1.2.0-beta`) are marked pre-release and never offered.

## Limits
Checksums come from the same release as the files: they catch damaged downloads, not a compromised
GitHub account. v1.0.0 has no updater, so the first version with it is installed by hand.
