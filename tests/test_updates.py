"""Updates: which release is offered, and what is never installed."""
import hashlib
import io
import os
import subprocess
from pathlib import Path

import pytest

import updates


def release(version, tag="linux-v", **asset):
    name = f"tv-cast_{version}_all.deb"
    return {"tag_name": tag + version, "draft": False, "prerelease": True, "body": "notes", "html_url": "page",
            "assets": [{"name": name, "digest": "sha256:" + "a" * 64,
                        "browser_download_url": f"{updates.DOWNLOADS}{tag}{version}/{name}", **asset}]}


def test_the_newest_linux_release_is_offered():
    found = updates.pick([release("1.2.9"), release("1.2.10"), release("1.3.0", tag="windows-v"),
                          release("1.2.8")], "1.2.7")
    assert found["version"] == "1.2.10" and found["sha256"] == "a" * 64
    assert updates.pick([release("1.2.7"), release("1.2.6")], "1.2.7") is None


@pytest.mark.parametrize("bad", [
    release("9.0", digest=None),
    release("9.0", digest="md5:123"),
    release("9.0", browser_download_url="https://example.com/tv-cast_9.0_all.deb"),
    release("9.0", name="other.deb"),
    {**release("9.0"), "draft": True},
    {"tag_name": None}])
def test_strange_releases_are_left_alone(bad):
    assert updates.pick([bad], "1.0") is None
    assert updates.pick([bad, release("1.1")], "1.0")["version"] == "1.1"
    assert updates.pick({"message": "rate limit"}, "1.0") is None


def test_download_is_checked(tmp_path, monkeypatch):
    monkeypatch.setenv("HOME", str(tmp_path))
    monkeypatch.setattr(updates, "_open", lambda _url: io.BytesIO(b"package"))
    good = {"url": "x", "sha256": hashlib.sha256(b"package").hexdigest()}
    assert Path(updates.download(good)).read_bytes() == b"package"
    before = list((tmp_path / ".cache/tv-cast").iterdir())
    with pytest.raises(ValueError):
        updates.download({**good, "sha256": "0" * 64})
    monkeypatch.setattr(updates, "MAX_SIZE", 3)
    with pytest.raises(ValueError):
        updates.download(good)
    assert list((tmp_path / ".cache/tv-cast").iterdir()) == before      # nothing bad is left behind


def test_once_a_day(tmp_path, monkeypatch):
    stamp = tmp_path / "x" / "checked"
    monkeypatch.setattr(updates, "CHECKED", str(stamp))
    monkeypatch.setattr(updates, "_open", lambda _url: io.BytesIO(b"[]"))
    assert updates.due()
    assert updates.check() is None and not updates.due()
    os.utime(stamp, (1, 1))
    assert updates.due()


def test_version_and_notes():
    assert updates.current() == updates.VERSION and not updates.packaged()    # this is the source folder
    assert updates.plain("**New** `x`\n- one\n\n## Install\n\nsudo") == "New x\n• one"


def test_the_installer_refuses_to_run_as_a_normal_user():
    script = Path(updates.HERE) / "packaging" / "install-update.sh"
    if os.geteuid():
        assert subprocess.run(["bash", script, "a", "b"], capture_output=True).returncode == 1
