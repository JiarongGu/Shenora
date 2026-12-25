#!/usr/bin/env bash
# Runs tests/Shenora.Tests.Linux, the Chromium shell's Linux code, on a private Xvfb display. Extra arguments go to
# `dotnet test` (a --filter, say). `node devtools/dev.mjs linux-tests` is how it is run from Windows, through WSL.
#
# Needs dotnet, what linux-display.sh needs for the display (Xvfb, or SHENORA_LINUX_SYSROOT naming a folder of the unpacked
# packages) and, for the web panel's test, openbox, which may be in that folder too. Written: the repository's devtools/_build,
# and ~/.cache/shenora/linux-tests where the repository is on a drive WSL mounts.
set -u
[ "${SHENORA_LINUX_DISPLAY:-}" = 1 ] || exec bash "$(dirname "$0")/linux-display.sh" bash "$0" "$@"
root=$(cd "$(dirname "$0")/../.." && pwd)
cd "$root"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
[ -x "$HOME/.dotnet/dotnet" ] && PATH="$HOME/.dotnet:$PATH"
sysroot=${SHENORA_LINUX_SYSROOT:-}
scratch=$root/devtools/_build
mkdir -p "$scratch"

# The samples are kept off a drive WSL mounts, where loading CEF takes minutes and no file has permissions of its own.
builds=$scratch
[ "$(stat -f -c %T "$root")" = v9fs ] && builds=${XDG_CACHE_HOME:-$HOME/.cache}/shenora/linux-tests
mkdir -p "$builds"

# The Chromium sample, three ways, at once: each has a folder of its own. Laid out beside CEF's runtime, it needs the kit's Linux helper
# staged (`dev.mjs cef-native --rid linux-x64`, which needs a C compiler), and the first build fetches CEF. One that fails is said, and
# leaves its variable unset, which its tests then name, rather than the rest not running.
#   build:   as built, which the web panel's test runs
#   folders: published with ShenoraChromiumPublishFolders (D96)
#   screen:  with a startup screen (D103), which needs the kit's Linux starter staged too (the same command, with the X11 headers)
sample() {
  local name=$1 verb=$2 log=$scratch/linux-sample-$1.log
  shift 2
  dotnet "$verb" samples/Shenora.Sample.Chromium/Shenora.Sample.Chromium.csproj -r linux-x64 --artifacts-path "$builds/sample-$name" -v quiet "$@" >"$log" 2>&1 && return
  rm -f "$builds/sample-$name.ok"
  echo "linux-tests: the Chromium sample ($name) did not build (${log#"$root"/}); its tests will fail." >&2
}
touch "$builds/sample-build.ok" "$builds/sample-folders.ok" "$builds/sample-screen.ok"
sample build build &
sample folders publish -p:ShenoraChromiumPublishFolders=true -o "$builds/sample-folders/publish" &
sample screen publish -p:ShenoraChromiumStartupScreen="$root/src/Shenora.Launcher/tests/screen.png" -p:ShenoraChromiumStartupScreenWidth=300 \
  -p:ShenoraChromiumStartupScreenHeight=180 -p:ShenoraChromiumStartupScreenProgressBar=true -p:ShenoraChromiumStartupScreenTimeoutSeconds=60 \
  -o "$builds/sample-screen/publish" &
wait
[ -e "$builds/sample-build.ok" ] && export SHENORA_LINUX_SAMPLE=$builds/sample-build/bin/Shenora.Sample.Chromium/debug_linux-x64/Shenora.Sample.Chromium
[ -e "$builds/sample-folders.ok" ] && export SHENORA_LINUX_FOLDERS_SAMPLE=$builds/sample-folders/publish/Shenora.Sample.Chromium
[ -e "$builds/sample-screen.ok" ] && export SHENORA_LINUX_SCREEN_SAMPLE=$builds/sample-screen/publish/Shenora.Sample.Chromium
[ -n "$sysroot" ] && export SHENORA_LINUX_SYSROOT=$sysroot
dotnet test tests/Shenora.Tests.Linux/Shenora.Tests.Linux.csproj --artifacts-path "$scratch/linux-tests" "$@"
