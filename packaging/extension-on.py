#!/usr/bin/python3 -I
"""Turns this package's GNOME extension on, once for each user: extension-on.py UUID PACKAGE

A package is installed by root, but which extensions are on is each user's own setting. So this
runs at login and when the app opens. Turning the extension off afterwards sticks."""
import fcntl
import os
import pathlib
import sys

from gi.repository import Gio

uuid, package = sys.argv[1:]
state = pathlib.Path(os.environ.get("XDG_STATE_HOME") or pathlib.Path.home() / ".local/state") / package
done = state / "extension-on"
schema = Gio.SettingsSchemaSource.get_default().lookup("org.gnome.shell", True)
if done.exists() or schema is None:     # no GNOME here (yet): try again next time
    sys.exit()
state.mkdir(parents=True, exist_ok=True)
# Other packages do the same at login; one after the other, or one would undo the other's change.
with open(pathlib.Path(os.environ.get("XDG_RUNTIME_DIR") or state) / "extension-on.lock", "w") as lock:
    fcntl.flock(lock, fcntl.LOCK_EX)
    shell = Gio.Settings.new("org.gnome.shell")
    off, on = shell.get_strv("disabled-extensions"), shell.get_strv("enabled-extensions")
    if uuid in off:
        shell.set_strv("disabled-extensions", [u for u in off if u != uuid])
    if uuid not in on:
        shell.set_strv("enabled-extensions", on + [uuid])
    Gio.Settings.sync()
done.touch()
