#!/usr/bin/env bash
# Install TV Cast (show this laptop's screen on a TV) for the current user.
#
#   ./install.sh               install the needed system packages, then the app
#   ./install.sh --no-deps     install only the app (packages already installed)
#   ./install.sh --uninstall   remove the app
#
# The app goes to ~/.local/share/tv-cast, with a "TV Cast" entry in the app menu
# and a `tv-cast` command in ~/.local/bin. Only the system packages need sudo.
set -euo pipefail

APP_NAME="TV Cast"
APP_ID="local.hemanth.TVCast"
SRC="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
DEST="${XDG_DATA_HOME:-$HOME/.local/share}/tv-cast"
BIN="$HOME/.local/bin"
APPS="${XDG_DATA_HOME:-$HOME/.local/share}/applications"
EXT_UUID="cast-no-scanout@hemanth"
EXT_DEST="${XDG_DATA_HOME:-$HOME/.local/share}/gnome-shell/extensions/$EXT_UUID"
FILES=(app.py netcast.py screencast.py audio.py lg_handshake.py browser_cast.py
       tvs.py samsung.py chromecast.py hls.py updates.py)

say()  { printf '\033[1;34m==>\033[0m %s\n' "$*"; }
warn() { printf '\033[1;33mwarning:\033[0m %s\n' "$*" >&2; }
die()  { printf '\033[1;31merror:\033[0m %s\n' "$*" >&2; exit 1; }

# Older "TV Cast" menu entries (made by hand or by an earlier setup) show up as a
# second icon. Move them out of the menu into a backup folder; nothing is deleted.
remove_old_launchers() {
    local backup="${XDG_DATA_HOME:-$HOME/.local/share}/tv-cast-old-launchers" f moved=0
    [ -d "$APPS" ] || return 0
    for f in "$APPS"/*.desktop; do
        [ -f "$f" ] || continue
        [ "$(basename "$f")" = "$APP_ID.desktop" ] && continue
        if grep -qiE '^Name=TV ?Cast|tv-cast/app\.py|tv-cast.*app\.py|import app|TVCast' "$f"; then
            mkdir -p "$backup"
            mv -f "$f" "$backup/"
            say "Moved old menu entry $(basename "$f") to $backup"
            moved=1
        fi
    done
    if [ "$moved" -eq 1 ] && command -v update-desktop-database >/dev/null 2>&1; then
        update-desktop-database "$APPS" >/dev/null 2>&1 || true
    fi
    for f in /usr/share/applications/*.desktop /usr/local/share/applications/*.desktop; do
        [ -f "$f" ] || continue
        if grep -qiE '^Name=TV ?Cast' "$f"; then
            warn "Another TV Cast menu entry is installed system-wide: $f"
            warn "  Remove it with:  sudo rm '$f'"
        fi
    done
}

# ------------------------------------------------------------------ uninstall
uninstall() {
    say "Removing $APP_NAME"
    if command -v gnome-extensions >/dev/null 2>&1; then
        gnome-extensions disable "$EXT_UUID" >/dev/null 2>&1 || true
    fi
    rm -rf "$DEST" "$EXT_DEST"
    rm -f "$BIN/tv-cast" "$APPS/$APP_ID.desktop"
    remove_old_launchers
    command -v update-desktop-database >/dev/null 2>&1 && update-desktop-database "$APPS" >/dev/null 2>&1 || true
    say "Done. Your settings and TV pairing key are kept in ~/.config/tv-cast (delete it to forget the TV)."
}

# ------------------------------------------------------------------ packages
install_deps() {
    local NO_CAST="PyChromecast not installed: TV Cast works, but can't find Chromecasts."
    [ "$(id -u)" -eq 0 ] && SUDO="" || SUDO="sudo"
    if command -v apt-get >/dev/null 2>&1; then
        say "Installing packages (Debian/Ubuntu)"
        $SUDO apt-get update
        $SUDO apt-get install -y \
            python3 python3-gi python3-websockets \
            gir1.2-gtk-4.0 gir1.2-adw-1 gir1.2-gstreamer-1.0 gir1.2-gst-plugins-base-1.0 \
            gstreamer1.0-tools gstreamer1.0-plugins-base gstreamer1.0-plugins-good \
            gstreamer1.0-plugins-bad gstreamer1.0-plugins-ugly gstreamer1.0-pipewire \
            gstreamer1.0-pulseaudio \
            pulseaudio-utils wireplumber xdg-desktop-portal xdg-desktop-portal-gnome
        # Intel hardware video encoding (optional: without it the app uses the CPU)
        $SUDO apt-get install -y intel-media-va-driver-non-free 2>/dev/null \
            || $SUDO apt-get install -y intel-media-va-driver 2>/dev/null \
            || warn "Intel video driver not installed: video is encoded on the CPU instead."
        $SUDO apt-get install -y python3-pychromecast 2>/dev/null || warn "$NO_CAST"
    elif command -v dnf >/dev/null 2>&1; then
        say "Installing packages (Fedora)"
        $SUDO dnf install -y \
            python3 python3-gobject python3-websockets gtk4 libadwaita \
            gstreamer1 gstreamer1-plugins-base gstreamer1-plugins-good gstreamer1-plugins-bad-free \
            gstreamer1-plugins-bad-free-extras pipewire-gstreamer \
            pulseaudio-utils wireplumber xdg-desktop-portal xdg-desktop-portal-gnome
        # x264enc (CPU encoder) and voaacenc (TV sound) come from RPM Fusion
        $SUDO dnf install -y gstreamer1-plugins-ugly gstreamer1-plugins-bad-freeworld intel-media-driver 2>/dev/null \
            || warn "RPM Fusion packages not installed: enable RPM Fusion for the CPU video encoder and TV sound."
        $SUDO dnf install -y python3-chromecast 2>/dev/null || warn "$NO_CAST"
    elif command -v pacman >/dev/null 2>&1; then
        say "Installing packages (Arch)"
        $SUDO pacman -S --needed --noconfirm \
            python python-gobject python-websockets gtk4 libadwaita \
            gstreamer gst-plugins-base gst-plugins-good gst-plugins-bad gst-plugins-ugly \
            gst-plugin-pipewire gst-plugin-va \
            libpulse wireplumber xdg-desktop-portal xdg-desktop-portal-gnome
        $SUDO pacman -S --needed --noconfirm intel-media-driver 2>/dev/null \
            || warn "Intel video driver not installed: video is encoded on the CPU instead."
        $SUDO pacman -S --needed --noconfirm python-pychromecast 2>/dev/null || warn "$NO_CAST"
    else
        warn "Unknown Linux distribution: install these yourself, then run ./install.sh --no-deps"
        warn "  Python 3 with PyGObject and websockets, GTK 4, libadwaita, GStreamer 1.22+"
        warn "  (base, good, bad, ugly, pipewire plugins), pactl/parec/pacat, wpctl, xdg-desktop-portal-gnome"
        exit 1
    fi
}

# ------------------------------------------------------------------ checks
check() {
    local py=/usr/bin/python3
    [ -x "$py" ] || py="$(command -v python3)" || die "python3 not found"
    PY="$py"
    local missing
    missing="$("$PY" - <<'EOF' 2>&1
import importlib, sys
bad = []
try:
    import gi
    for ns, v in (("Gtk", "4.0"), ("Adw", "1"), ("Gst", "1.0"), ("GstVideo", "1.0")):
        try:
            gi.require_version(ns, v)
            importlib.import_module("gi.repository." + ns)
        except Exception:
            bad.append(f"{ns} {v} (GObject introspection)")
except ImportError:
    bad.append("python3 gi (PyGObject)")
try:
    import websockets  # noqa: F401
except ImportError:
    bad.append("python3 websockets")
if not bad:
    from gi.repository import Gst
    Gst.init(None)
    for e in ("pipewiresrc", "jpegenc", "mp4mux", "h264parse", "appsink", "videoconvertscale"):
        if not Gst.ElementFactory.find(e):
            bad.append(f"GStreamer element {e}")
    if not (Gst.ElementFactory.find("vah264lpenc") or Gst.ElementFactory.find("x264enc")):
        bad.append("an H.264 encoder (vah264lpenc or x264enc)")
print("\n".join(bad))
EOF
)" || true
    if [ -n "$missing" ]; then
        warn "Still missing:"
        printf '%s\n' "$missing" | sed 's/^/  - /' >&2
        die "Install the missing parts (or run ./install.sh without --no-deps), then run it again."
    fi
    for tool in pactl parec pacat; do
        command -v "$tool" >/dev/null 2>&1 || warn "'$tool' not found: sound to the TV / Bluetooth won't work."
    done
}

# ------------------------------------------------------------------ app
install_app() {
    for f in "${FILES[@]}"; do
        [ -f "$SRC/$f" ] || die "$f is missing next to install.sh"
    done
    say "Copying the app to $DEST"
    rm -rf "$DEST"
    mkdir -p "$DEST" "$BIN" "$APPS"
    for f in "${FILES[@]}"; do
        install -m 644 "$SRC/$f" "$DEST/$f"
    done

    cat >"$BIN/tv-cast" <<EOF
#!/bin/sh
# Start $APP_NAME. Use the system Python: it has GTK and GStreamer.
# Errors go to ~/.cache/tv-cast/launch.log when started from the app menu.
if [ -t 2 ]; then
    exec "$PY" "$DEST/app.py" "\$@"
fi
mkdir -p "\$HOME/.cache/tv-cast"
exec "$PY" "$DEST/app.py" "\$@" 2>>"\$HOME/.cache/tv-cast/launch.log"
EOF
    chmod 755 "$BIN/tv-cast"

    remove_old_launchers
    cat >"$APPS/$APP_ID.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=$APP_NAME
Comment=Show this laptop's screen on a TV over Wi-Fi
Exec=$BIN/tv-cast
Icon=video-display
Terminal=false
Categories=AudioVideo;Video;Network;
Keywords=tv;cast;screen;mirror;lg;webos;samsung;tizen;chromecast;
StartupWMClass=$APP_ID
EOF
    command -v update-desktop-database >/dev/null 2>&1 && update-desktop-database "$APPS" >/dev/null 2>&1 || true
}

# Optional GNOME Shell extension: stops full-screen videos from freezing the cast.
install_extension() {
    [ -d "$SRC/gnome-extension/$EXT_UUID" ] || return 0
    if ! command -v gnome-shell >/dev/null 2>&1; then
        say "Not GNOME: skipping the GNOME extension"
        return 0
    fi
    say "Installing the GNOME extension ($EXT_UUID)"
    rm -rf "$EXT_DEST"
    mkdir -p "$EXT_DEST"
    cp -r "$SRC/gnome-extension/$EXT_UUID/." "$EXT_DEST/"
    local ver
    ver="$(gnome-shell --version 2>/dev/null | grep -oE '[0-9]+' | head -1 || true)"
    if [ -n "$ver" ] && ! grep -q "\"$ver\"" "$EXT_DEST/metadata.json"; then
        warn "The extension is made for GNOME 46-48; you have GNOME $ver, so it may not load."
    fi
    if gnome-extensions enable "$EXT_UUID" >/dev/null 2>&1; then
        say "Extension enabled"
    elif /usr/bin/python3 - "$EXT_UUID" <<'PY'
import ast, subprocess, sys
get = ["gsettings", "get", "org.gnome.shell", "enabled-extensions"]
on = ast.literal_eval(subprocess.check_output(get, text=True).replace("@as ", "").strip())
if sys.argv[1] not in on:
    subprocess.check_call(["gsettings", "set", "org.gnome.shell", "enabled-extensions", str(on + [sys.argv[1]])])
PY
    then
        say "The extension starts when you log out and back in"    # GNOME only finds new ones at login
    else
        EXT_LATER=1
    fi
}

main() {
    local deps=1
    case "${1:-}" in
        --uninstall) uninstall; exit 0 ;;
        --no-deps) deps=0 ;;
        -h|--help) sed -n '2,10p' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
        "") ;;
        *) die "unknown option: $1 (try --help)" ;;
    esac
    [ "$(id -u)" -ne 0 ] || [ -n "${SUDO_USER:-}" ] || warn "Running as root: the app is installed for root only."

    if [ "$deps" -eq 1 ]; then install_deps; fi
    check
    install_app
    EXT_LATER=0
    install_extension
    if ! "$PY" -c "import ast,sys; t=ast.parse(open(sys.argv[1]).read()); sys.exit(0 if any(isinstance(n, ast.If) and '__main__' in ast.dump(n.test) for n in t.body) else 1)" "$DEST/app.py"; then
        die "app.py has no start code (if __name__ == \"__main__\": main()), so it would not open."
    fi

    echo
    say "$APP_NAME is installed."
    echo "    Start it from the app menu (\"$APP_NAME\") or run: tv-cast"
    case ":$PATH:" in *":$BIN:"*) ;; *) echo "    ($BIN is not in your PATH; log out and in, or run $BIN/tv-cast)";; esac
    if [ "$EXT_LATER" -eq 1 ]; then
        echo "    Log out and back in, then run:  gnome-extensions enable $EXT_UUID"
    fi
    echo "    The TV and the laptop must be on the same Wi-Fi. The first time, press OK (or Allow) on the TV remote."
}

main "$@"
