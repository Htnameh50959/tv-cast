#!/usr/bin/env bash
# Builds tv-cast_VERSION_all.deb (Ubuntu 24.04, Mint 22, Debian 13 and newer). No sudo needed.
#   packaging/build-deb.sh [OUTPUT_FOLDER]      default: dist/
set -euo pipefail
umask 022
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SRC="$(dirname "$HERE")"
VERSION="$(sed -n 's/^VERSION = "\([0-9.]*\)".*/\1/p' "$SRC/updates.py")"
[ -n "$VERSION" ] || { echo "No VERSION in updates.py" >&2; exit 1; }
OUT="${1:-$SRC/dist}"; mkdir -p "$OUT"
ROOT="$(mktemp -d)"; trap 'rm -rf "$ROOT"' EXIT
chmod 755 "$ROOT"
UUID=cast-no-scanout@hemanth
APP_ID=local.hemanth.TVCast
LIB="$ROOT/usr/share/tv-cast"
EXT="$ROOT/usr/share/gnome-shell/extensions/$UUID"

for f in app netcast screencast audio lg_handshake browser_cast tvs samsung chromecast hls updates; do
    install -D -m 644 "$SRC/$f.py" "$LIB/$f.py"
done
install -m 755 "$HERE/extension-on.py" "$HERE/install-update.sh" "$LIB/"
echo "$VERSION" >"$LIB/VERSION"          # tells updates.py that this is the package
install -D -m 644 -t "$EXT" "$SRC/gnome-extension/$UUID"/{extension.js,metadata.json}
install -D -m 644 "$SRC/README.md" "$ROOT/usr/share/doc/tv-cast/README.md"

mkdir -p "$ROOT/usr/bin" "$ROOT/usr/share/applications" "$ROOT/etc/xdg/autostart" "$ROOT/DEBIAN"
cat >"$ROOT/usr/bin/tv-cast" <<EOF
#!/bin/sh
# Errors go to ~/.cache/tv-cast/launch.log when started from the app menu.
/usr/share/tv-cast/extension-on.py $UUID tv-cast || true
[ -t 2 ] && exec /usr/bin/python3 /usr/share/tv-cast/app.py "\$@"
mkdir -p "\$HOME/.cache/tv-cast"
exec /usr/bin/python3 /usr/share/tv-cast/app.py "\$@" 2>>"\$HOME/.cache/tv-cast/launch.log"
EOF
chmod 755 "$ROOT/usr/bin/tv-cast"
cat >"$ROOT/usr/share/applications/$APP_ID.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=TV Cast
Comment=Show this laptop's screen on a TV over Wi-Fi
Exec=/usr/bin/tv-cast
Icon=video-display
Terminal=false
Categories=AudioVideo;Video;Network;
Keywords=tv;cast;screen;mirror;lg;webos;samsung;tizen;chromecast;
StartupWMClass=$APP_ID
EOF
cat >"$ROOT/etc/xdg/autostart/tv-cast-extension.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=TV Cast extension
Comment=Turns TV Cast's GNOME extension on, once
Exec=/usr/share/tv-cast/extension-on.py $UUID tv-cast
TryExec=/usr/share/tv-cast/extension-on.py
OnlyShowIn=GNOME;
NoDisplay=true
EOF
echo /etc/xdg/autostart/tv-cast-extension.desktop >"$ROOT/DEBIAN/conffiles"
cat >"$ROOT/DEBIAN/control" <<EOF
Package: tv-cast
Version: $VERSION
Architecture: all
Maintainer: Htnameh50959 <Htnameh50959@users.noreply.github.com>
Installed-Size: $(du -sk --exclude=DEBIAN "$ROOT" | cut -f1)
Section: video
Priority: optional
Homepage: https://github.com/Htnameh50959/tv-cast
Depends: python3, python3-gi, python3-websockets, gir1.2-gtk-4.0, gir1.2-adw-1, gir1.2-gstreamer-1.0, gir1.2-gst-plugins-base-1.0, gstreamer1.0-plugins-base, gstreamer1.0-plugins-good, gstreamer1.0-plugins-bad, gstreamer1.0-plugins-ugly, gstreamer1.0-pipewire, pulseaudio-utils, wireplumber, xdg-desktop-portal
Recommends: gstreamer1.0-pulseaudio, python3-pychromecast, pkexec, intel-media-va-driver-non-free | intel-media-va-driver
Suggests: gnome-shell, xdg-desktop-portal-gnome
Description: show this computer's screen on a TV over Wi-Fi
 Finds LG webOS TVs, Samsung Tizen TVs and Chromecasts on the home network and
 shows the screen, and optionally its sound, on them. Any other device with a
 web browser can show it too. Nothing is installed on the TV.
 .
 Needs a GNOME session: the screen is captured through GNOME's portal.
EOF
cat >"$ROOT/DEBIAN/postinst" <<'EOF'
#!/bin/sh
set -e
[ "$1" != configure ] || py3compile -p tv-cast /usr/share/tv-cast || true
EOF
cat >"$ROOT/DEBIAN/prerm" <<'EOF'
#!/bin/sh
set -e
py3clean -p tv-cast 2>/dev/null || true
rm -rf /usr/share/tv-cast/__pycache__
EOF
chmod 755 "$ROOT/DEBIAN/"{postinst,prerm}
dpkg-deb --root-owner-group -Zxz --build "$ROOT" "$OUT/tv-cast_${VERSION}_all.deb"
