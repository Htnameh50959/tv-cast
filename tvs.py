"""All the kinds of TV that TV Cast knows.

A TV is a dict with 'kind', 'ip' and 'name', and what its own module needs:
  lg       LG webOS (netcast.py)         samsung  Samsung Tizen (samsung.py)
  cast     Google Cast (chromecast.py)   browser  anything with a web browser, opened by hand
"""
import threading

import chromecast
import netcast
import samsung

BROWSER = {"kind": "browser", "ip": None, "name": "Another device"}


def kind(tv):
    return tv.get("kind", "lg")          # TVs remembered by version 1.0 are LG


def with_last(found, last):
    """The list with the last TV used in it, also when it doesn't answer."""
    if not last:
        return found
    same = next((tv for tv in found if tv["ip"] == last["ip"]), None)
    if same is None:
        return [*found, dict(last, missing=True)]
    if kind(same) == "cast" and kind(last) != "cast":
        # Newer LG TVs answer as a Chromecast too. When only that answer came through, it's
        # still the LG that was used before.
        return [dict(last, missing=True) if tv is same else tv for tv in found]
    return found


def find(log=lambda text: None):
    """Every TV on the network. One search that fails doesn't stop the others."""
    results = {}

    def search(name, look):
        try:
            results[name] = look()
        except Exception as e:
            log(f"search failed ({name}): {e}")
    # Newer LG TVs have Google Cast too. LG comes first: its picture is the least behind.
    searches = {"LG": lambda: [dict(tv, kind="lg") for tv in netcast.find_tvs()],
                "Samsung": samsung.find, "Chromecast": chromecast.find}
    threads = [threading.Thread(target=search, args=item, daemon=True) for item in searches.items()]
    for t in threads:
        t.start()
    for t in threads:
        t.join(15)
    found = {}
    for name in searches:
        for tv in results.get(name, []):
            found.setdefault(tv["ip"], tv)
    return list(found.values())
