: <<'::LINUX'
@echo off
rem  TV Cast: one file for Windows and Linux. It downloads the newest version for this
rem  computer from https://github.com/Htnameh50959/tv-cast/releases, checks it and installs it.
rem    Windows: double-click this file.
rem    Linux (Ubuntu, Mint, Debian, GleamOS): open a terminal in its folder and run  bash Install-TVCast.cmd
rem  "check" after the name only downloads and checks.
setlocal
set "SELF=%~f0"
set "HOW=%~1"
powershell -NoProfile -ExecutionPolicy Bypass -Command "& ([scriptblock]::Create(([IO.File]::ReadAllText($env:SELF) -split '(?m)^::POWERSHELL\r?$')[1]))"
if errorlevel 1 (
  if not "%HOW%"=="check" pause
  exit /b 1
)
exit /b 0
::POWERSHELL
$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    Write-Host 'Looking for the newest TV Cast for Windows...'
    $found = foreach ($r in (Invoke-RestMethod 'https://api.github.com/repos/Htnameh50959/tv-cast/releases?per_page=100')) {
        if ($r.tag_name -match '^windows-v(\d+(\.\d+)+)$') {
            $v = [version]$Matches[1]
            foreach ($a in $r.assets) { if ($a.name -like '*-Setup.exe') { [pscustomobject]@{ Version = $v; Asset = $a } } }
        }
    }
    $new = $found | Sort-Object Version | Select-Object -Last 1
    if (-not $new) { throw 'There is no Windows version of TV Cast to download yet.' }
    $dir = Join-Path $env:TEMP ('install-' + [guid]::NewGuid().ToString('N')); New-Item -ItemType Directory $dir | Out-Null
    $file = Join-Path $dir $new.Asset.name
    Write-Host ('Downloading version {0} ({1:N0} MB)...' -f $new.Version, ($new.Asset.size / 1MB))
    Invoke-WebRequest $new.Asset.browser_download_url -OutFile $file -UseBasicParsing
    if ('sha256:' + (Get-FileHash $file -Algorithm SHA256).Hash.ToLower() -ne $new.Asset.digest) { throw 'The download is damaged. Try again.' }
    if ($env:HOW -eq 'check') { Write-Host ('OK: {0} {1}' -f $new.Asset.name, $new.Version); Remove-Item $dir -Recurse; exit 0 }
    Write-Host 'Opening the installer...'
    Start-Process $file -Wait
    Remove-Item $dir -Recurse -ErrorAction SilentlyContinue
} catch { Write-Host ('Could not install TV Cast: ' + $_.Exception.Message) -ForegroundColor Red; exit 1 }
exit 0
::POWERSHELL
::LINUX
set -euo pipefail
stop() { echo "Could not install TV Cast: $*" >&2; exit 1; }
command -v apt-get >/dev/null || stop "this file needs Ubuntu, Mint, Debian or GleamOS. For other systems see https://github.com/Htnameh50959/tv-cast"
command -v python3 >/dev/null || stop "python3 is missing: sudo apt install python3"
dir=$(mktemp -d); trap 'rm -rf "$dir"' EXIT
chmod 755 "$dir"        # apt reads the package as a user of its own
echo "Looking for the newest TV Cast for Linux..."
deb=$(python3 -I - "$dir" <<'PY'
import hashlib, json, re, sys, urllib.request
def get(url):
    return urllib.request.urlopen(urllib.request.Request(url, headers={"User-Agent": "installer"}), timeout=60).read()
try:
    found = []
    for r in json.loads(get("https://api.github.com/repos/Htnameh50959/tv-cast/releases?per_page=100")):
        v = re.fullmatch(r"linux-v(\d+(?:\.\d+)+)", r["tag_name"])
        for a in r["assets"] if v else ():
            if re.fullmatch(r"[a-z0-9.+_-]+\.deb", a["name"]):
                found.append(([int(n) for n in v[1].split(".")], a))
    if not found:
        sys.exit("there is no Linux package to download yet")
    version, a = max(found, key=lambda f: f[0])
    print(f"Downloading version {'.'.join(map(str, version))}...", file=sys.stderr)
    data = get(a["browser_download_url"])
    if "sha256:" + hashlib.sha256(data).hexdigest() != a["digest"]:
        sys.exit("the download is damaged. Try again")
    open(f"{sys.argv[1]}/{a['name']}", "wb").write(data)
    print(a["name"])
except OSError as e:
    sys.exit(f"no answer from GitHub ({e})")
PY
) || stop "see above"
if [ "${1:-}" = check ]; then echo "OK: $deb"; exit 0; fi
echo "Installing $deb. It asks for your password."
sudo apt-get install -y "$dir/$deb"
echo
echo "TV Cast is installed: open it from the app menu. After a first install, log out and back in once."
exit 0
