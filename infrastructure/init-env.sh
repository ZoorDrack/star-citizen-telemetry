#!/bin/sh
# Usage: sh infrastructure/init-env.sh relay.home.arpa 192.168.1.10 443
#        sh infrastructure/init-env.sh --proxy relay.example.com [loopback-port [https-port]]
set -eu
case "${1:-}" in
    --proxy)
        [ "$#" -ge 2 ] && [ "$#" -le 4 ] || { echo "Use --proxy HOST [LOOPBACK_PORT [HTTPS_PORT]]" >&2; exit 1; }
        mode=proxy
        host=$2
        bind=127.0.0.1
        port=${3:-18080}
        https_port=${4:-443}
        ;;
    *)
        [ "$#" -le 3 ] || { echo "Use HOST BIND PORT or --proxy HOST [LOOPBACK_PORT [HTTPS_PORT]]" >&2; exit 1; }
        mode=internal
        host=${1:-localhost}
        bind=${2:-127.0.0.1}
        port=${3:-8443}
        https_port=$port
        ;;
esac
case "$host" in ''|-*|*[!a-z0-9.-]*) echo "Use a lowercase hostname or IPv4 address" >&2; exit 1;; esac
case "$bind" in ''|*[!0-9.]*) echo "Use an IPv4 bind address" >&2; exit 1;; esac
for p in "$port" "$https_port"; do
    case "$p" in ''|0*|*[!0-9]*) echo "Invalid port" >&2; exit 1;; esac
    [ "$p" -le 65535 ] || { echo "Invalid port" >&2; exit 1; }
done
origin="https://$host"
if [ "$https_port" != 443 ]; then origin="$origin:$https_port"; fi
umask 077
set -C
pg=$(openssl rand -hex 32)
app=$(openssl rand -hex 32)
auth=$(openssl rand -hex 32)
setup=$(openssl rand -hex 32)
cat > .env <<END
RELAY_TLS_MODE=$mode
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
