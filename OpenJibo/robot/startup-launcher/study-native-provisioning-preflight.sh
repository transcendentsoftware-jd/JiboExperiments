#!/bin/sh
# Read-only metadata for the attended study trial. Run through existing access.
set -eu
LC_ALL=C
export LC_ALL

case $# in
    0) proc=/proc; root=''; scope=study-observation ;;
    3)
        [ "$1" = --fixture ] && [ -d "$2" ] && [ -d "$3" ] || exit 2
        proc=$2; root=${3%/}; scope=fixture
        ;;
    *) exit 2 ;;
esac

boot_id=$(cat "$proc/sys/kernel/random/boot_id")
case "$boot_id" in
    ''|*[!0-9a-f-]*) exit 2 ;;
esac
[ "${#boot_id}" -eq 36 ] || exit 2
uptime=$(awk 'NR==1 && $1 ~ /^[0-9]+\.[0-9]+$/ { print $1 }' "$proc/uptime")
[ -n "$uptime" ] || exit 2
printf 'scope=%s\nbootId=%s\nuptimeSeconds=%s\n' "$scope" "$boot_id" "$uptime"

for package in electron electron-x; do
    version_file=$root/usr/local/$package/version
    version=unverified
    if [ -f "$version_file" ] && [ ! -L "$version_file" ]; then
        size=$(stat -c '%s' "$version_file") || size=0
        case "$size" in
            ''|*[!0-9]*) size=0 ;;
        esac
        if [ "$size" -ge 5 ] && [ "$size" -le 32 ]; then
            version=$(awk '
                NR == 1 && $0 ~ /^v?[0-9]+\.[0-9]+\.[0-9]+$/ { sub(/^v/, ""); candidate = $0 }
                END { if (NR == 1 && candidate != "") print candidate; else print "unverified" }
            ' "$version_file") || version=unverified
        fi
    fi
    printf 'electronPackage=%s version=%s\n' "$package" "$version"
done

# Only fixed paths, device numbers, and the read-only/read-write bit.
awk '
    $5 == "/" || $5 == "/usr/local" || $5 == "/var" {
        count[$5]++
        if ($3 ~ /^[0-9]+:[0-9]+$/) device[$5] = $3
        if ($6 ~ /^ro(,|$)/) access[$5] = "ro"
        if ($6 ~ /^rw(,|$)/) access[$5] = "rw"
    }
    END {
        split("/ /usr/local /var", paths, " ")
        for (i=1; i<=3; i++) {
            path=paths[i]
            if (count[path] == 1 && device[path] != "" && access[path] != "")
                printf "mount=%s device=%s access=%s\n", path, device[path], access[path]
            else printf "mount=%s exactMatch=unverified\n", path
        }
    }
' "$proc/self/mountinfo"

process_identity() {
    # Remove the parenthesized comm field before selecting state, parent and
    # start ticks. The second read detects exits and PID reuse during sampling.
    awk -v pid="$1" '
        NR==1 && index($0, pid " (") == 1 {
            sub(/^.*\) /, "")
            if ($1 ~ /^[A-Za-z]$/ && $2 ~ /^[0-9]+$/ && $20 ~ /^[0-9]+$/)
                print $1, $2, $20
        }
    ' "$2/stat" 2>/dev/null
}

manager=0
server=0
electron=0
unresolved=0
for path in "$proc"/[0-9]*; do
    pid=${path##*/}
    case "$pid" in ''|*[!0-9]*) continue ;; esac
    if ! IFS= read -r name 2>/dev/null < "$path/comm"; then continue; fi
    case "$name" in
        jibo-system-man|jibo-system-manager) role=system-manager ;;
        jibo-server-ser|jibo-server-service) role=server-service ;;
        electron) role=electron ;;
        *) continue ;;
    esac
    first=$(process_identity "$pid" "$path") || first=''
    executable=$(readlink "$path/exe") || executable=''
    last=$(process_identity "$pid" "$path") || last=''
    case "$role:$executable" in
        system-manager:/usr/local/bin/jibo-system-manager|system-manager:/bin/jibo-system-manager|\
        server-service:/usr/local/bin/jibo-server-service|server-service:/bin/jibo-server-service|\
        electron:/usr/local/electron/electron|electron:/usr/local/electron-x/electron) ;;
        *) unresolved=$((unresolved+1)); continue ;;
    esac
    if [ -z "$first" ] || [ "${first#* }" != "${last#* }" ]; then
        unresolved=$((unresolved+1))
        continue
    fi
    IFS=' ' read -r state parent ticks <<EOF
$last
EOF
    printf 'process=%s pid=%s state=%s parentPid=%s startTicks=%s' "$role" "$pid" "$state" "$parent" "$ticks"
    if [ "$role" = electron ]; then
        executable_dir=${executable%/*}
        printf ' package=%s' "${executable_dir##*/}"
    fi
    printf '\n'
    case "$role" in
        system-manager) manager=$((manager+1)) ;;
        server-service) server=$((server+1)) ;;
        electron) electron=$((electron+1)) ;;
    esac
done
printf 'systemManagerMatches=%s\nserverServiceMatches=%s\nelectronMatches=%s\nunresolvedCandidates=%s\n' \
    "$manager" "$server" "$electron" "$unresolved"

for file in /var/jibo/credentials.json /var/jibo/mode.json \
    /usr/local/etc/jibo-server-service.json /usr/local/etc/jibo-jetstream-service.json
do
    path=$root$file
    if [ -L "$path" ]; then
        printf 'file=%s status=symlink\n' "$file"
    elif [ -f "$path" ]; then
        metadata=$(stat -c '%a %u %g' "$path") || exit 2
        case "$metadata" in ''|*[!0-9\ ]*) exit 2 ;; esac
        IFS=' ' read -r mode owner group <<EOF
$metadata
EOF
        printf 'file=%s status=present mode=%s uid=%s gid=%s\n' "$file" "$mode" "$owner" "$group"
    elif [ -e "$path" ]; then
        printf 'file=%s status=unsupported-type\n' "$file"
    elif [ -x "${path%/*}" ]; then
        printf 'file=%s status=absent\n' "$file"
    else
        printf 'file=%s status=unverified\n' "$file"
    fi
done

[ "$(cat "$proc/sys/kernel/random/boot_id")" = "$boot_id" ] || exit 2
printf 'writerVerified=false\ncredentialsRead=false\nwritesPerformed=false\n'
