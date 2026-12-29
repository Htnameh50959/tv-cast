"""New versions from TV Cast's GitHub releases.

Asks GitHub for the list of releases (nothing about this computer is sent) and, when
TV Cast was installed as a package, downloads the newer .deb. install-update.sh, as
root, checks the file again and installs it.
"""
import hashlib
import json
import os
import re
import tempfile
import time
import urllib.request

VERSION = "1.1.0"                 # packaging/build-deb.sh reads it here
REPO = "Htnameh50959/tv-cast"
API = f"https://api.github.com/repos/{REPO}/releases?per_page=100"
DOWNLOADS = f"https://github.com/{REPO}/releases/download/"
HERE = os.path.dirname(os.path.abspath(__file__))
VERSION_FILE = os.path.join(HERE, "VERSION")                       # only in the package
CHECKED = os.path.expanduser("~/.cache/tv-cast/update-checked")
DAY = 24 * 3600
MAX_SIZE = 100 * 1024 * 1024


def packaged():
    """Installed from the .deb, so it can be updated from here."""
    return os.path.exists(VERSION_FILE)


def current():
    """The version of these files. (The package's own file wins, for a try-out build with another number.)"""
    try:
        with open(VERSION_FILE, encoding="utf-8") as f:
            found = re.fullmatch(r"\d+(\.\d+)*", f.read().strip())
    except OSError:
        found = None
    return found[0] if found else VERSION


def number(version):
    return tuple(int(part) for part in version.split("."))


def pick(releases, version):
    """The newest Linux release after ``version``: {version, url, sha256, notes, page}, or None."""
    best = None
    for release in releases if isinstance(releases, list) else []:
        tag = re.fullmatch(r"linux-v(\d+(?:\.\d+)*)", str(release.get("tag_name")))
        if not tag or release.get("draft") or number(tag[1]) <= number(best["version"] if best else version):
            continue
        for asset in release.get("assets") or []:
            url, digest = str(asset.get("browser_download_url")), str(asset.get("digest"))
            if (asset.get("name") == f"tv-cast_{tag[1]}_all.deb" and url.startswith(DOWNLOADS)
                    and re.fullmatch(r"sha256:[0-9a-f]{64}", digest)):
                best = {"version": tag[1], "url": url, "sha256": digest[len("sha256:"):],
                        "notes": str(release.get("body") or ""), "page": str(release.get("html_url") or "")}
    return best


def plain(notes):
    """Release notes without the install instructions and Markdown's marks."""
    text = re.split(r"^#+ *Install", notes, maxsplit=1, flags=re.M)[0]
    text = re.sub(r"\*\*|`|^#+ *", "", text, flags=re.M)
    return re.sub(r"^[-*] ", "• ", text, flags=re.M).strip()


def _open(url):
    return urllib.request.urlopen(urllib.request.Request(url, headers={"User-Agent": "TV-Cast"}), timeout=20)


def check():
    """The update there is, or None. Raises OSError or ValueError when GitHub can't be asked."""
    with _open(API) as response:
        found = pick(json.load(response), current())
    os.makedirs(os.path.dirname(CHECKED), exist_ok=True)
    with open(CHECKED, "w", encoding="utf-8"):
        pass
    return found


def due():
    """A day since the last look?"""
    try:
        return not 0 <= time.time() - os.path.getmtime(CHECKED) < DAY
    except OSError:
        return True


def download(update):
    """The update's file, checked. Raises OSError, or ValueError when it isn't what GitHub announced."""
    folder = os.path.expanduser("~/.cache/tv-cast")
    os.makedirs(folder, exist_ok=True)
    digest, size = hashlib.sha256(), 0
    fd, path = tempfile.mkstemp(prefix="tv-cast-", suffix=".deb", dir=folder)
    try:
        with os.fdopen(fd, "wb") as out, _open(update["url"]) as response:
            while block := response.read(1 << 16):
                size += len(block)
                if size > MAX_SIZE:
                    raise ValueError("the download is too large")
                digest.update(block)
                out.write(block)
        if digest.hexdigest() != update["sha256"]:
            raise ValueError("the download is damaged. Try again")
    except BaseException:
        os.unlink(path)
        raise
    return path


def install_command(path, update):
    return ["pkexec", "bash", os.path.join(HERE, "install-update.sh"), path, update["sha256"]]
