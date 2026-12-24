#!/bin/sh
# Starts the server without root. A container started as root first hands the world folder to the
# account that will run the server: worlds made by older images belong to root.
set -eu
server=/app/SailwindCoop.Server.dll
[ "$(id -u)" = 0 ] || exec dotnet "$server" "$@"

world=/world
config=
previous=
for argument in "$@"; do
    case "$previous" in
        --world) world=$argument ;;
        --config) config=$argument ;;
    esac
    previous=$argument
done
# With --world alone the server also writes beside the world: the backup made before a format upgrade.
folder=$world
beside=$(dirname "$world")
[ -z "$config" ] || { folder=$(dirname "$config"); beside=$folder; }

# A mounted host folder keeps its owner, so that person can still manage the files.
owner=0
group=0
[ ! -d "$folder" ] || { owner=$(stat -c %u "$folder"); group=$(stat -c %g "$folder"); }
[ "$owner" != 0 ] || { owner=$APP_UID; group=$APP_UID; }

# Only the volume itself: any other folder may hold files of other programs.
if [ -d /world ]; then
    find /world ! -uid "$owner" -exec chown -h "$owner:$group" {} + 2>/dev/null || true
fi
# As on /tmp: anyone may add files, nobody can touch those of others.
[ "$beside" != / ] || chmod 1777 / 2>/dev/null || true

can_write() { setpriv --reuid "$owner" --regid "$group" --clear-groups test -w "$1" 2>/dev/null; }
if can_write "$folder" && can_write "$beside"; then
    export HOME=/tmp
    exec setpriv --reuid "$owner" --regid "$group" --clear-groups --no-new-privs dotnet "$server" "$@"
fi
echo "[SailwindCoop.Server] WARNING: running as root, because user $owner cannot write to $folder or $beside." >&2
exec dotnet "$server" "$@"
