#!/usr/bin/env bash
# Runs a command on an X display of its own (Xvfb), which nobody sees and no window manager is on, and answers its exit code:
#   bash devtools/scripts/linux-display.sh <command> [arguments…]
# `dev.mjs linux-tests` and `dev.mjs desktop-lifecycle` run under it. The command finds SHENORA_LINUX_DISPLAY=1.
#
# Needs Xvfb (the xvfb and x11-xkb-utils packages). Where there is no root to install them, point SHENORA_LINUX_SYSROOT at a
# folder holding the packages unpacked (usr/bin/Xvfb, usr/bin/xkbcomp, the libraries under usr/lib/x86_64-linux-gnu): Xvfb
# finds xkbcomp only at /usr/bin, so with no xkbcomp there it is lent one inside a user namespace, along with the folders it
# writes its compiled keymap to. The command then has a /tmp of its own, gone when it ends. Nothing outside the
# repository's devtools/_build is written.
set -u
root=$(cd "$(dirname "$0")/../.." && pwd)
[ $# -gt 0 ] || { echo "usage: linux-display.sh <command> [arguments…]" >&2; exit 2; }
sysroot=${SHENORA_LINUX_SYSROOT:-}
[ -n "$sysroot" ] && PATH="$sysroot/usr/bin:$PATH"
scratch=$root/devtools/_build
mkdir -p "$scratch"

if [ "${SHENORA_LINUX_DISPLAY_INNER:-}" != 1 ]; then
  export SHENORA_LINUX_DISPLAY_INNER=1
  if [ -z "$sysroot" ] || [ -x /usr/bin/xkbcomp ]; then exec bash "$0" "$@"; fi
  mkdir -p "$scratch/xkbcomp-lend"
  cp "$sysroot/usr/bin/xkbcomp" "$scratch/xkbcomp-lend/"
  # The overlay's first mount can fail while the kernel loads the module; a second try finds it.
  # The command then runs as the caller, in a user namespace of its own inside the first: root there, Chromium refuses to start.
  uid=$(id -u) gid=$(id -g)
  for _ in 1 2 3; do
    unshare -Urm bash -c '
      mount -t overlay overlay -o lowerdir="$1/devtools/_build/xkbcomp-lend:/usr/bin" /usr/bin || exit 97
      mount -t tmpfs tmpfs /tmp && mount -t tmpfs tmpfs /var/lib && mkdir -p /var/lib/xkb || exit 98
      uid=$2 gid=$3
      shift 3
      exec unshare --user --map-user="$uid" --map-group="$gid" -- bash "$0" "$@"' "$0" "$root" "$uid" "$gid" "$@"
    rc=$?
    [ $rc -ne 97 ] && exit $rc
    sleep 1
  done
  echo "linux-display: could not lend Xvfb an xkbcomp (an overlay mount in a user namespace)." >&2
  exit 97
fi

command -v Xvfb >/dev/null || { echo "linux-display: Xvfb is not installed (see this script's header)." >&2; exit 2; }
display=$(mktemp "$scratch/xdisplay.XXXXXX")
LD_LIBRARY_PATH="${sysroot:+$sysroot/usr/lib/x86_64-linux-gnu}" \
  Xvfb -screen 0 1280x800x24 -nolisten tcp -displayfd 5 5>"$display" >"$scratch/xvfb.log" 2>&1 &
xvfb=$!
# However this ends, the display goes with it; a signal is answered once the command has ended.
trap 'kill $xvfb 2>/dev/null; rm -f "$display"' EXIT
trap 'exit 130' INT TERM HUP
for _ in $(seq 100); do [ -s "$display" ] && break; sleep 0.1; done
if [ ! -s "$display" ]; then
  echo "linux-display: Xvfb did not start:" >&2
  cat "$scratch/xvfb.log" >&2
  exit 2
fi
export DISPLAY=:$(tr -d '[:space:]' <"$display") SHENORA_LINUX_DISPLAY=1
unset WAYLAND_DISPLAY   # the desktop's own, where a toolkit that prefers it would open its windows after all
"$@"
exit $?
