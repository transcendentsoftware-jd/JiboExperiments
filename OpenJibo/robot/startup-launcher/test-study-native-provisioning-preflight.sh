#!/bin/sh
set -eu
here=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
fixture=$(mktemp -d)
trap 'rm -rf -- "$fixture"' EXIT
proc=$fixture/proc
root=$fixture/root
mkdir -p "$proc/sys/kernel/random" "$proc/self" "$proc/42" "$proc/84" "$proc/99" "$proc/100" \
    "$proc/101" "$proc/102" "$proc/103" \
    "$root/var/jibo" "$root/usr/local/etc" "$root/usr/local/electron" "$root/usr/local/electron-x" "$fixture/bin"
printf '00000000-0000-0000-0000-000000000000\n' > "$proc/sys/kernel/random/boot_id"
printf '123.45 0.1\n' > "$proc/uptime"
printf 'v1.0.1\n' > "$root/usr/local/electron/version"
printf 'v1.4.3\nPRIVATE_FAKE_VERSION\n' > "$root/usr/local/electron-x/version"
cat > "$proc/self/mountinfo" <<'EOF'
1 0 179:1 / / ro,noatime - ext4 PRIVATE_SOURCE ro
2 1 179:4 / /usr/local rw,relatime - ext4 PRIVATE_SOURCE rw
3 1 179:5 / /var rw,relatime - ext4 PRIVATE_SOURCE rw
4 3 1:1 / /var rw,relatime - tmpfs PRIVATE_SOURCE rw
EOF

make_process() {
    printf '%s\n' "$2" > "$proc/$1/comm"
    printf '%s (comm can contain ) characters) S %s' "$1" "$3" > "$proc/$1/stat"
    i=0
    while [ "$i" -lt 17 ]; do
        printf ' 0' >> "$proc/$1/stat"
        i=$((i+1))
    done
    printf ' %s 0\n' "$4" >> "$proc/$1/stat"
    ln -s "$5" "$proc/$1/exe"
}
make_process 42 jibo-system-man 1 1234 /usr/local/bin/jibo-system-manager
make_process 84 jibo-server-ser 42 1245 /usr/local/bin/jibo-server-service
make_process 99 jibo-server-ser 42 1256 /tmp/PRIVATE_EXE
make_process 100 jibo-server-ser 42 1257 /usr/local/bin/jibo-server-service
make_process 101 electron 42 1267 /usr/local/electron/electron
make_process 102 electron 101 1292 /usr/local/electron-x/electron
make_process 103 electron 101 1293 /tmp/PRIVATE_ELECTRON
printf 'PRIVATE_ARGUMENT\n' > "$proc/42/cmdline"
printf 'PRIVATE_ELECTRON_ARGUMENT\n' > "$proc/101/cmdline"
printf 'PRIVATE_CREDENTIAL\n' > "$root/var/jibo/credentials.json"
chmod 600 "$root/var/jibo/credentials.json"
ln -s "$root/var/jibo/credentials.json" "$root/usr/local/etc/jibo-jetstream-service.json"

real_readlink=$(command -v readlink)
export real_readlink
cat > "$fixture/bin/readlink" <<'EOF'
#!/bin/sh
case "$1" in
    --fixture-probe) printf 'fixture-readlink\n'; exit 0 ;;
    */100/exe)
        process=${1%/exe}
        sed 's/ 1257 / 2222 /' "$process/stat" > "$process/changed"
        mv "$process/changed" "$process/stat"
        ;;
esac
exec "$real_readlink" "$@"
EOF
chmod 700 "$fixture/bin/readlink"
unresolved=3
# Some BusyBox shells resolve their own readlink applet before consulting
# PATH. The synthetic process-race injection needs an external readlink.
if [ "$(PATH="$fixture/bin:$PATH" sh -c 'readlink --fixture-probe 2>/dev/null || :')" != fixture-readlink ]; then
    rm -- "$proc/100/comm" "$proc/100/stat" "$proc/100/exe"
    rmdir "$proc/100"
    unresolved=2
fi
PATH="$fixture/bin:$PATH" sh "$here/study-native-provisioning-preflight.sh" --fixture "$proc" "$root" > "$fixture/receipt"
grep -Fx 'scope=fixture' "$fixture/receipt"
grep -Fx 'electronPackage=electron version=1.0.1' "$fixture/receipt"
grep -Fx 'electronPackage=electron-x version=unverified' "$fixture/receipt"
grep -Fx 'mount=/usr/local device=179:4 access=rw' "$fixture/receipt"
grep -Fx 'mount=/var exactMatch=unverified' "$fixture/receipt"
grep -Fx 'process=system-manager pid=42 state=S parentPid=1 startTicks=1234' "$fixture/receipt"
grep -Fx 'process=server-service pid=84 state=S parentPid=42 startTicks=1245' "$fixture/receipt"
grep -Fx 'process=electron pid=101 state=S parentPid=42 startTicks=1267 package=electron' "$fixture/receipt"
grep -Fx 'process=electron pid=102 state=S parentPid=101 startTicks=1292 package=electron-x' "$fixture/receipt"
grep -Fx 'electronMatches=2' "$fixture/receipt"
grep -Fx "unresolvedCandidates=$unresolved" "$fixture/receipt"
grep -F 'file=/var/jibo/credentials.json status=present mode=600' "$fixture/receipt"
grep -Fx 'file=/usr/local/etc/jibo-jetstream-service.json status=symlink' "$fixture/receipt"
grep -Fx 'file=/var/jibo/mode.json status=absent' "$fixture/receipt"
grep -Fx 'writerVerified=false' "$fixture/receipt"
grep -Fx 'credentialsRead=false' "$fixture/receipt"
grep -Fx 'writesPerformed=false' "$fixture/receipt"
if grep -q PRIVATE "$fixture/receipt"; then
    echo 'Unexpected private fixture contents in receipt.' >&2
    exit 1
fi
