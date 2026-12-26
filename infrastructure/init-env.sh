#!/bin/sh
# Usage: sh infrastructure/init-env.sh relay.home.arpa 192.168.1.10 443
set -eu
host=${1:-localhost}
bind=${2:-127.0.0.1}
port=${3:-8443}
case "$host" in ''|*[!a-z0-9.-]*) echo "Use a lowercase hostname or IPv4 address" >&2; exit 1;; esac
case "$bind" in ''|*[!0-9.]*) echo "Use an IPv4 bind address" >&2; exit 1;; esac
case "$port" in ''|*[!0-9]*) exit 1;; esac
[ "$port" -gt 0 ] && [ "$port" -le 65535 ] || exit 1
origin="https://$host"
if [ "$port" != 443 ]; then origin="$origin:$port"; fi
umask 077
set -C
pg=$(openssl rand -hex 32)
app=$(openssl rand -hex 32)
auth=$(openssl rand -hex 32)
setup=$(openssl rand -hex 32)
cat > .env <<END
RELAY_HOST=$host
RELAY_BIND=$bind
RELAY_PORT=$port
RELAY_ORIGIN=$origin
POSTGRES_PASSWORD=$pg
RELAY_APP_PASSWORD=$app
BETTER_AUTH_SECRET=$auth
RELAY_SETUP_KEY=$setup
END
echo "Created .env for $origin. Keep this file private."
