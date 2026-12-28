#!/usr/bin/env bash
# Builds dist/TVCast.exe. Works on Linux and on Windows (Git Bash). Needs the .NET 10 SDK.
set -euo pipefail
cd "$(dirname "$0")"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
DOTNET=$(command -v dotnet || echo "$HOME/.dotnet/dotnet")
if [ ! -f third_party/ffmpeg.exe.gz ]; then      # 39 MB, so it is on the release page and not in git
  curl -fL --retry 3 -o third_party/ffmpeg.tmp https://github.com/Htnameh50959/tv-cast/releases/download/windows-v1.0.0/ffmpeg.exe.gz
  echo "98daee51ed19249c10beec8757527afc2673e6cf68de46e832d13a689b21b4ba  third_party/ffmpeg.tmp" | sha256sum -c -
  mv third_party/ffmpeg.tmp third_party/ffmpeg.exe.gz
fi
mkdir -p dist
"$DOTNET" publish src/TVCast/TVCast.csproj -c Release -v q -o src/TVCast/bin/publish
cp src/TVCast/bin/publish/TVCast.exe dist/
ls -lh dist/TVCast.exe
