# TV Cast

Shows this laptop's screen, and optionally its sound, on a TV over the home Wi-Fi: an **LG webOS TV**, a **Samsung Tizen TV**, a **Chromecast**, or anything else with a web browser. Nothing has to be installed on the TV.

- Finds the TVs on the network by itself and remembers the last one used.
- On LG and Samsung TVs, opens the TV's own web browser remotely. The picture plays there, full screen.
- Tells you when a new version is out and installs it for you (see [Updates](#updates)).
- Two picture modes:
  - **Smooth video** for films. The TV is held exactly 2 s behind, and the sound is delayed to match.
  - **Live** for desktop work. There's no delay and text is sharp.
- Sound can play on the laptop speakers, the TV speakers, or a Bluetooth device. You can switch while casting.
- Uses Intel hardware H.264 encoding when it's available, and the CPU otherwise.
- Puts your sound settings back when the cast stops, even if the app crashes.
- Comes with an optional GNOME Shell extension that stops full-screen videos from freezing the cast.

## Setup

| | Linux | Windows | TV or phone |
|---|---|---|---|
| Needs | GNOME and PipeWire | Windows 10 (2004) or 11, 64-bit | the same network as the computer |
| Download | [.deb package](https://github.com/Htnameh50959/tv-cast/releases/download/linux-v1.1.0/tv-cast_1.1.0_all.deb) | none at the moment: build it yourself | nothing to install |

### Linux (Ubuntu 24.04, Mint 22, Debian 13 and newer)

1. Download **[tv-cast_1.1.0_all.deb](https://github.com/Htnameh50959/tv-cast/releases/download/linux-v1.1.0/tv-cast_1.1.0_all.deb)**.
2. Open a terminal in the folder it's in and run:

   ```sh
   sudo apt install ./tv-cast_1.1.0_all.deb
   ```
3. Log out and back in, so GNOME loads the extension that keeps full-screen videos from freezing on the TV.
4. If you use a firewall, let the TV in: `sudo ufw allow 8090/tcp`
5. Switch the TV on, open **TV Cast** from the app menu, pick the TV and click **Cast**.
6. GNOME asks which screen to share: choose it and click **Share**. An LG or Samsung TV asks once too: press **OK** or **Allow** on its remote.

* **Update:** click **Update** in TV Cast, or install the newer .deb.
* **Remove:** `sudo apt remove tv-cast`
* **Fedora and Arch:** use [`install.sh`](#install).

### Windows

There is no ready-made Windows download at the moment. You can build it from this folder with the .NET 10 SDK, in Git Bash or on Linux:

```sh
windows/build.sh
```

It casts to LG webOS TVs only, and has not been tested on a real Windows PC yet. First start and options: [windows/README.md](windows/README.md).

### TV

Nothing is installed on the TV. For a TV that isn't LG, Samsung or Chromecast, or for a phone or tablet, choose **Another device** and open the address TV Cast shows in its web browser.

## Requirements

- Linux with **GNOME** and **PipeWire**. The screen is captured through `xdg-desktop-portal-gnome`.
- One of the TVs below, or any device with a web browser.
- The TV and the laptop must be on the **same network**.
- Python 3, GTK 4, libadwaita and GStreamer 1.22 or newer. `install.sh` installs all of these.
- Optional: an Intel GPU, for hardware video encoding.

| TV | How it works | What you should know |
|----|--------------|----------------------|
| **LG webOS** | TV Cast opens the TV's browser | The TV asks once: press **OK**. Older LG NetCast TVs are not supported. |
| **Samsung Tizen** (2016 and newer) | TV Cast opens the TV's browser | The TV asks once: choose **Allow**. Some newer TVs don't let others open their browser. TV Cast then shows the address to open yourself. |
| **Chromecast**, and TVs with Google Cast inside | The Chromecast plays the screen as a live video | About 5 s behind, so it's for watching, not for working on the TV. Always smooth video, with the sound on the TV. Needs `python3-pychromecast`. |
| **Another device** (any TV, tablet or computer) | You open the address that TV Cast shows in its web browser | TV Cast can't control the device. Click the picture once for full screen and sound. |

Earlier versions were used with a real LG TV. Samsung and Chromecast support is new in 1.1.0 and was tested only with programs that imitate them, not with real devices.

On Debian or Ubuntu, `install.sh` runs:

```bash
sudo apt install python3 python3-gi python3-websockets \
    gir1.2-gtk-4.0 gir1.2-adw-1 gir1.2-gstreamer-1.0 gir1.2-gst-plugins-base-1.0 \
    gstreamer1.0-tools gstreamer1.0-plugins-base gstreamer1.0-plugins-good \
    gstreamer1.0-plugins-bad gstreamer1.0-plugins-ugly gstreamer1.0-pipewire \
    gstreamer1.0-pulseaudio \
    pulseaudio-utils wireplumber xdg-desktop-portal xdg-desktop-portal-gnome

# optional: Intel hardware encoding
sudo apt install intel-media-va-driver-non-free   # or intel-media-va-driver

# optional: Chromecasts
sudo apt install python3-pychromecast
```

It also knows the packages for Fedora (`dnf`) and Arch (`pacman`). On Fedora, the CPU encoder (`x264enc`) and TV sound (`voaacenc`) need RPM Fusion.

## Install

**One file:** [Install-TVCast.cmd](https://github.com/Htnameh50959/tv-cast/releases/download/linux-v1.1.0/Install-TVCast.cmd) finds the newest version for the computer it runs on, checks it and installs it. In Linux (Ubuntu, Mint, Debian, GleamOS) run `bash Install-TVCast.cmd` in its folder. There is no Windows version to download at the moment.

```bash
cd tv-cast
./install.sh
```

| Option        | Meaning                                                          |
|---------------|------------------------------------------------------------------|
| (none)        | Install the system packages (needs `sudo`), then the app        |
| `--no-deps`   | Install only the app. Use this when the packages are already there |
| `--uninstall` | Remove the app                                                   |
| `--help`      | Show the options                                                 |

It installs for your user only:

- The app goes to `~/.local/share/tv-cast/`.
- A `tv-cast` command goes to `~/.local/bin/`.
- A **TV Cast** entry appears in the app menu.
- On GNOME, it also installs the `cast-no-scanout@hemanth` extension (see below).

At the end, it checks that every GStreamer element it needs is present, and tells you what's missing.

### As a .deb package (Ubuntu 24.04, Mint 22, Debian 13 and newer)

**[⬇ Download tv-cast_1.1.0_all.deb](https://github.com/Htnameh50959/tv-cast/releases/download/linux-v1.1.0/tv-cast_1.1.0_all.deb)**, then `sudo apt install ./tv-cast_1.1.0_all.deb` in the folder it's in. Or build it yourself:

```sh
packaging/build-deb.sh          # makes dist/tv-cast_1.1.0_all.deb
sudo apt install ./dist/tv-cast_1.1.0_all.deb
```

Then log out and back in, for the GNOME extension. Remove it with `sudo apt remove tv-cast`.

Installed from this folder before? Run `./install.sh --uninstall` first: those copies in your home folder would be used instead of the package's.

## Updates

TV Cast asks GitHub once a day, when it opens, whether there's a new version. Nothing about your computer is sent. Turn it off with **Look for new versions**, or look right away with **Check now**.

When it's installed as a .deb package, **Update** downloads the new one, checks it against the fingerprint GitHub gives, asks for your password, installs it and opens TV Cast again. Otherwise, it shows the page to download it from.

Version 1.0.0 couldn't update itself: install 1.1.0 by hand once.

## Usage

Start **TV Cast** from the app menu, or run `tv-cast` in a terminal. The window takes no command-line options.

1. Switch the TV on. It appears under **Choose your TV** within a few seconds. The list refreshes every 15 s, and the refresh button searches again.
2. Pick a **Picture** mode and where the **Sound plays on**. Both are remembered.
3. Click **Cast**.
4. The first time, GNOME asks which screen to share. Choose it and click **Share**.
5. The TV's browser opens (on a Chromecast, its player) and shows your screen. For **Another device**, open the address you see in its web browser. If the browser bar is still visible, press **OK** on the TV remote once.
6. Click **Stop** to end the cast. This also closes the browser on the TV.

### Picture modes

| Mode         | Picture                                  | Delay           | Sound on the TV |
|--------------|------------------------------------------|-----------------|-----------------|
| Smooth video | 1280×720, 30 fps, H.264 at 6000 kbit/s   | 2 s behind      | Yes             |
| Live         | Up to 1920×1080 JPEG pictures, 30 fps    | None            | No              |

A Chromecast always gets smooth video, and is about 5 s behind instead of 2 s: its player waits until it has a few seconds of video.

In **Live**, sharp full-size pictures are sent while the screen is calm. While you're scrolling or playing video, smaller 1280×720 pictures are sent instead, so they arrive quickly.

### Sound

| Sound plays on  | Smooth video                                   | Live                    |
|-----------------|------------------------------------------------|-------------------------|
| Laptop speakers | Delayed 2 s to match the TV                    | Normal, no delay        |
| TV speakers     | Sent to the TV with the picture (AAC)           | Falls back to the laptop |
| Bluetooth       | The chosen device, delayed 2 s                  | The chosen device, no delay |

- On a Chromecast, sound always plays on the TV, whatever is chosen: how late it is isn't exact enough to match other speakers.
- On a Samsung TV or another device, the browser may keep the sound off until you press **OK** or click the picture once.
- The volume keys and slider keep working while the sound is delayed.
- If the TV can't play the sound, it automatically moves back to the laptop.
- Switching to or from TV speakers during a cast makes the TV picture reconnect for a moment.
- Sound routing needs `pactl`, `parec` and `pacat`, which come from `pulseaudio-utils`. Without them, the Sound section is greyed out.

### Command-line caster

`browser_cast.py` casts to an LG TV without a window. It's copied to `~/.local/share/tv-cast/`, or you can run it from the project folder:

```bash
python3 browser_cast.py            # first LG TV found, or the last one used
python3 browser_cast.py TV_IP      # a specific TV, no search
```

Press Ctrl+C to stop. It always uses Smooth video at 1920×1080, 12000 kbit/s, and it does not move or delay the sound.

## First-time pairing with the TV

The first time you click **Cast**, the TV shows a pop-up asking to allow the connection. Press **OK** on the TV remote. The TV then gives the app a pairing key, which is saved in `~/.config/tv-cast/lg-client-key`, so the TV doesn't ask again.

- If you missed the pop-up or chose no, click **Cast** again and press **OK**.
- To pair again from scratch, delete `~/.config/tv-cast/lg-client-key`.

A Samsung TV asks to allow **TV Cast** in the same way. Its token is saved in `~/.config/tv-cast/samsung-tokens.json`, readable only by you. If the TV asks every time, or you chose no by mistake, look for **Device Connection Manager** in the TV's settings: set **Access Notification** to **First time only**, or allow TV Cast in the device list.

A Chromecast doesn't ask anything.

GNOME's screen-sharing choice is remembered in the same way, in `~/.config/tv-cast/restore-token`. Delete that file to choose a different screen. Only one whole monitor can be shared.

## GNOME extension

**Cast: No Direct Scanout** (`cast-no-scanout@hemanth`) is for GNOME 46–48.

GNOME can show a full-screen window, such as a video in a browser or VLC, straight on the display ("direct scanout"). It then skips drawing the screen image that screen casts copy, so the TV is stuck on an old picture. While any screen cast or screen share is running, the extension turns direct scanout off, and it turns it back on when the cast ends.

If `install.sh` could not enable it, log out and back in, then run:

```bash
gnome-extensions enable cast-no-scanout@hemanth
```

## Troubleshooting

The window's **Technical details** section shows a live log. It's also saved to `~/.cache/tv-cast/last.log`. Errors from a launch through the app menu go to `~/.cache/tv-cast/launch.log`.

| Problem | What to do |
|---------|------------|
| TV is behind the laptop | **Smooth video** is 2 s behind on purpose, so it can stay smooth and keep sound in sync. Use **Live** for no delay. |
| Choppy picture, high CPU | If the log says `software H.264`, hardware encoding isn't working. Install the Intel media driver (see Requirements). A stronger Wi-Fi signal also helps. |
| Picture freezes during full-screen video | Enable the GNOME extension (see above). |
| TV not found | Make sure the TV is on and on the same network. The last TV used still appears with "not answering right now", and you can try it anyway. Or run `python3 browser_cast.py TV_IP` to skip the search. A firewall that drops incoming UDP can block the search answers. |
| Chromecast not found | Install `python3-pychromecast`. Speakers and speaker groups aren't shown: they have no screen. |
| "couldn't play the picture" on a Chromecast | Usually the firewall is blocking port 8090. See below. |
| Samsung TV not found, or it doesn't answer | The TV must be on the same network part (subnet) as the laptop, and made in 2016 or later. |
| TV browser doesn't open | Open `http://LAPTOP_IP:8090/` in the TV's web browser yourself. The app shows the exact address. |
| "The TV opened the page but never showed the picture" | Usually the firewall is blocking port 8090. See below. |
| "picture mode (TV can't play live video)" | The TV browser can't play the H.264 stream, so the app falls back to plain JPEG pictures. |
| Browser bar still visible on the TV | Press **OK** on the TV remote once. |
| No sound on the TV | TV sound works in **Smooth video** only. If the TV refuses it, the sound moves back to the laptop by itself, and the log says why. |
| No sound / Sound section greyed out | Install `pulseaudio-utils` (`pactl`, `parec`, `pacat`). |
| Laptop sound stuck on "TV Cast" after a crash | It is normally restored automatically. If not, start TV Cast again: it cleans up on start. |
| Cast fails to start right away | Another program may be using port 8090. |
| Cast stops by itself | It stops after the TV has been silent for 30 s, for example when the browser is closed or the TV is off. Short Wi-Fi drops just reconnect. |

### Firewall ports

| Port     | Direction                                 | Used for                                    |
|----------|-------------------------------------------|---------------------------------------------|
| 8090/tcp | TV → laptop (incoming)                    | The TV loads the page, picture and sound    |
| 3000/tcp | laptop → TV                               | Remote control of the TV (open/close the browser, pairing) |
| 8001/tcp, 8002/tcp | laptop → Samsung TV                 | Remote control of the TV                    |
| 8009/tcp, 8443/tcp | laptop → Chromecast                 | Starting and stopping its player            |
| 5353/udp | laptop ↔ 224.0.0.251 (multicast)          | Searching for Chromecasts                   |
| 1900/udp | laptop → 239.255.255.250 (multicast)      | Searching for TVs. Answers come back as UDP from the TV |

With `ufw`:

```bash
sudo ufw allow 8090/tcp
```

## Files

| Path                                | Contents                                            |
|-------------------------------------|-----------------------------------------------------|
| `~/.config/tv-cast/settings.json`   | Chosen picture mode and sound output                |
| `~/.config/tv-cast/lg-client-key`   | LG TV pairing key                                   |
| `~/.config/tv-cast/samsung-tokens.json` | Samsung TV pairing tokens                       |
| `~/.config/tv-cast/last-tv.json`    | Last TV used                                        |
| `~/.config/tv-cast/restore-token`   | GNOME's remembered screen-sharing choice            |
| `~/.cache/tv-cast/`                 | Logs, and the saved volume level while sound is delayed |

The `*.bak-*` files in the project folder are old backups. They aren't used or installed.

## Uninstall

```bash
./install.sh --uninstall
rm -rf ~/.config/tv-cast    # optional: also forget settings and the TV pairing
```

This removes the app, the `tv-cast` command, the menu entry and the GNOME extension. System packages are left installed.

## How it works

- **Finding TVs:** an SSDP search for LG and Samsung TVs, and an mDNS search for `_googlecast._tcp`. Samsung TVs are asked for their name at `http://TV:8001/api/v2/`.
- **Screen capture:** the app asks GNOME through the `org.freedesktop.portal.ScreenCast` portal and gets a PipeWire stream. GStreamer (`pipewiresrc`) reads it.
- **Smooth video:** the screen is encoded to H.264 (`vah264lpenc` on Intel, otherwise `x264enc`) and packed into fragmented MP4.
  - The app serves it over HTTP on port 8090. A web page on the TV plays it with Media Source Extensions.
  - The page syncs its clock with the laptop and keeps the picture exactly 2 s behind, so it plays smoothly through Wi-Fi hiccups.
  - TV sound is a separate AAC stream that the page lines up with the picture.
  - If the TV's browser can't play the H.264 stream, the page falls back to MJPEG.
- **Live:** the page fetches one JPEG at a time, asking for the next only after the last is on screen, so nothing queues up.
- **Controlling the TV:** LG's SSAP protocol over a WebSocket on port 3000. The app registers with a pairing prompt, opens the browser at the laptop's address, and clicks the middle of the screen with the TV's pointer to go full screen. When you stop, it closes the browser.
- **Samsung:** the same page in the TV's browser. It's opened with the message `ed.apps.launch` on the TV's remote-control WebSocket.
- **Chromecast:** the picture (H.264) and the sound (AAC) are cut into 1 s pieces and played by Google's own player as a live HLS stream. The stream has a random address for each cast, so no web page can guess it.
- **Sound:**
  - The app creates a virtual "TV Cast" speaker (a PulseAudio/PipeWire null sink), makes it the default, and moves every app's sound into it.
  - From there, the sound is either recorded and sent to the TV, or played into the real speakers or Bluetooth device 2 s later.
  - A small watcher process undoes all of this if the app exits unexpectedly.

## Tests

```sh
python3 -m pytest
```

They take about a minute and need no TV: a test picture goes through the real video pipeline, imitated Samsung and Cast devices answer, and Chrome or Chromium (if there is one) shows the page. Nothing leaves the computer.
