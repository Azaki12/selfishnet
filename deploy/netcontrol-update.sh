#!/bin/bash
# Installs the latest NetControl release from GitHub, then restarts the service.
# Runs as root from netcontrol-update.service: either because the app asked (it creates the
# request file) or by hand with:  sudo systemctl start netcontrol-update
#
# The app can only ASK. What gets installed is decided here, and nothing in the request is read,
# so the service's user gains no way to run its own code with the service's network permissions.
set -euo pipefail

REPO="https://github.com/Azaki12/selfishnet"
API="https://api.github.com/repos/Azaki12/selfishnet"
DIR="${1:?install dir}"; SERVICE="${2:?service name}"; RUN_AS="${3:?user}"
APP="$DIR/NetControl"
STATUS="/run/$SERVICE-update/status"          # root-owned folder; the app shows this text
REQUEST="/run/$SERVICE/update-request"

finish() { echo "$1"; echo "$1" > "$STATUS"; }
fail()   { finish "$1"; exit 1; }
trap 'fail "The update failed. See: journalctl -u $SERVICE-update"' ERR

rm -f "$REQUEST"

case "$(uname -m)" in
    aarch64) RID=linux-arm64 ;;
    x86_64)  RID=linux-x64 ;;
    *) fail "There is no build for this computer ($(uname -m))." ;;
esac

WORK=$(mktemp -d "$DIR/.update.XXXXXX")       # same disk as the app, so the final move is atomic
trap 'rm -rf "$WORK"' EXIT
chmod 755 "$WORK"

get() { curl --proto '=https' --proto-redir '=https' -fsSL --retry 3 --connect-timeout 20 --speed-limit 1000 --speed-time 60 --max-filesize 314572800 -o "$2" "$1"; }

get "$API/releases/latest" "$WORK/release" \
    || fail "Couldn't reach GitHub. Check the internet connection and try again."
# Within a release's files, GitHub lists each name before its own SHA-256. If that ever changed, the
# check below would refuse the download rather than accept a wrong one.
FILE=$(tr -d ' \n\r' < "$WORK/release" | grep -oE "\"name\":\"NetControl-v[0-9]+\.[0-9]+\.[0-9]+-$RID\.tar\.gz\".*") \
    || fail "The latest release has no build for $RID."
NAME=${FILE#\"name\":\"}; NAME=${NAME%%\"*}
HASH=$(grep -oE '"digest":"sha256:[0-9a-f]{64}"' <<< "$FILE" | sed -n '1s/.*:\([0-9a-f]*\)"/\1/p') \
    || fail "GitHub has no fingerprint for this download, so it can't be checked. Try again later."
VERSION=${NAME#NetControl-v}; VERSION=${VERSION%-"$RID".tar.gz}

# Runs a build as the service's own user, only to ask its version.
version_of() {
    timeout 180 runuser -u "$RUN_AS" -- env HOME="$WORK/x" DOTNET_BUNDLE_EXTRACT_BASE_DIR="$WORK/x" "$1" --version 2>/dev/null || true
}
mkdir "$WORK/x"; chown "$RUN_AS" "$WORK/x"

CURRENT=$(version_of "$APP")
if [[ "$CURRENT" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] &&
   [ "$(printf '%s\n' "$CURRENT" "$VERSION" | sort -V | tail -n 1)" = "$CURRENT" ]; then
    finish "Already up to date ($CURRENT)."
    exit 0
fi

echo "Updating ${CURRENT:-unknown version} -> $VERSION"
get "$REPO/releases/download/v$VERSION/$NAME" "$WORK/$NAME" || fail "The download failed. Try again."
echo "$HASH  $WORK/$NAME" | sha256sum -c --quiet - || fail "The download was damaged, so it wasn't installed. Try again."

mkdir "$WORK/new"
tar -xzf "$WORK/$NAME" -C "$WORK/new" --no-same-owner ./NetControl || fail "The download doesn't contain the app."
NEW="$WORK/new/NetControl"
{ [ -f "$NEW" ] && [ ! -L "$NEW" ]; } || fail "The download doesn't contain the app."
chmod 755 "$WORK/new" "$NEW"
[ "$(version_of "$NEW")" = "$VERSION" ] || fail "The new version doesn't run on this computer, so it wasn't installed."

cp -p "$APP" "$WORK/previous"
mv -f "$WORK/previous" "$DIR/NetControl.previous"
mv -f "$NEW" "$APP"
systemctl restart "$SERVICE"

# The unit restarts a crashed app every few seconds. Several restarts right away mean the new
# version can't start here, so put the old one back.
sleep 25
if [ "$(systemctl show -p NRestarts --value "$SERVICE")" -ge 2 ]; then
    cp -p "$DIR/NetControl.previous" "$WORK/previous"
    mv -f "$WORK/previous" "$APP"
    systemctl restart "$SERVICE"
    fail "Version $VERSION kept crashing, so the previous version was put back."
fi
finish "Updated to $VERSION."
