# TVCast for Windows

This PC's screen and sound on an LG webOS TV.

**Download `TVCast.exe` from the [releases page](https://github.com/Htnameh50959/tv-cast/releases)** and start it. Nothing to install. Windows 10 (2004) or 11, 64-bit.

This is a first version: it has been tested with Wine on Linux, not yet on a Windows PC.

## First start

* Windows warns about programs without a paid signature: **More info → Run anyway**.
* The firewall asks once. Allow **private networks**, or the TV can't connect (port 8090).
* Pick the TV, or type its address. The TV asks once whether to allow it.
* `TVCast.exe --cast 192.168.1.20` starts casting to that TV straight away; add `--live` for no delay.
* Settings and a log are in `%LOCALAPPDATA%\TVCast`.

## Building

Needs the .NET 10 SDK, on Linux or Windows: `./build.sh`

    dotnet run -c Release --project tests/TVCast.Tests -- pair      # also: video, live (these need ffmpeg)

## FFmpeg

`TVCast.exe` contains the unmodified FFmpeg 9.1 "essentials" build from [gyan.dev](https://github.com/GyanD/codexffmpeg/releases/tag/9.1) as a separate program, under the GPL v3 ([licence](third_party/ffmpeg-LICENSE.txt)). Its source: <https://ffmpeg.org/releases/ffmpeg-9.1.tar.xz>, and the libraries in it are listed on the build's page. If you pass the program on, include the licence and these links.
