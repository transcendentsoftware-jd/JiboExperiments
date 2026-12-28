#!/bin/sh
# Run a detached lab command with an independent, immutable discovery view.
set -eu

if [ "$#" -lt 4 ]; then
    printf '%s\n' 'Usage: seal-detached-startup-registry.sh SEED DETACHED_ROOT MOUNT_DIR COMMAND [ARG ...]' >&2
    exit 2
fi

seed=$(realpath -e -- "$1")
detached=$(realpath -e -- "$2")
target=$(realpath -e -- "$3")
shift 3

case "$detached" in
    /|/dev|/dev/*|/proc|/proc/*|/sys|/sys/*) exit 2 ;;
esac
case "$target" in
    "$detached"/*) ;;
    *) printf '%s\n' 'The mount point must be inside the detached root.' >&2; exit 2 ;;
esac
if [ ! -d "$target" ] || [ ! -d "$seed/jibo" ] || [ ! -d "$seed/developer" ] ||
   [ ! -f "$seed/system-manager.json" ]; then
    printf '%s\n' 'Expected a mount directory and a complete detached registry seed.' >&2
    exit 2
fi

exec unshare --mount --propagation private sh -c '
    set -eu
    seed=$1
    target=$2
    shift 2
    stage=$(mktemp -d)
    cleanup() {
        if mountpoint -q "$stage"; then umount "$stage"; fi
        rmdir "$stage"
    }
    trap cleanup EXIT
    mount -t tmpfs -o mode=0700,nosuid,nodev tmpfs "$stage"
    cp -a -- "$seed/." "$stage/"
    mount --bind "$stage" "$target"
    mount -o remount,bind,ro,nosuid,nodev "$target"
    umount "$stage"
    cleanup
    trap - EXIT
    # Commands in this namespace inherit a bounding set that cannot remount
    # the discovery view or gain that capability by executing another binary.
    exec setpriv --bounding-set=-sys_admin --inh-caps=-sys_admin \
        --ambient-caps=-sys_admin --no-new-privs -- "$@"
' seal-detached-startup-registry "$seed" "$target" "$@"
