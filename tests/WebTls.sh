#!/bin/sh
# Run from the repository root. No project, published ports or persistent volumes.
set -eu
root=$PWD
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

generate() {
    dir=$tmp/$1
    shift
    mkdir "$dir"
    (cd "$dir" && sh "$root/infrastructure/init-env.sh" "$@")
    docker compose --env-file "$dir/.env" -f "$root/compose.yaml" config --quiet
}

generate internal 192.168.1.10 192.168.1.10 8443
grep -qx 'RELAY_ORIGIN=https://192\.168\.1\.10:8443' "$dir/.env"
generate custom --proxy relay.example.test 18081 10443
grep -qx 'RELAY_PORT=18081' "$dir/.env"
grep -qx 'RELAY_ORIGIN=https://relay\.example\.test:10443' "$dir/.env"
generate proxy --proxy relay.example.test
grep -qx 'RELAY_BIND=127\.0\.0\.1' "$dir/.env"
grep -qx 'RELAY_PORT=18080' "$dir/.env"
grep -qx 'RELAY_ORIGIN=https://relay\.example\.test' "$dir/.env"
if (cd "$dir" && sh "$root/infrastructure/init-env.sh" 2>/dev/null); then exit 1; fi

# Test the shipped Caddy configuration in a container without network access.
docker run --rm --network none -i --env-file "$dir/.env" \
    -v "$root/infrastructure:/etc/caddy:ro" caddy:2-alpine sh -eu <<'SH'
start() { sh /etc/caddy/start-web.sh; }
reject() {
    if timeout 3 sh /etc/caddy/start-web.sh >/dev/null 2>&1; then exit 1; else test "$?" = 1; fi
}
RELAY_TLS_MODE=unknown reject
RELAY_BIND=0.0.0.0 reject
RELAY_ORIGIN=http://relay.example.test reject

echo 'relay test' > /srv/index.html
start >/tmp/caddy.log 2>&1 &
for i in 1 2 3 4 5; do
    if wget -Y off -qO- --header "Host: $RELAY_HOST" --header 'X-Forwarded-Proto: https' \
        http://127.0.0.1:8443/ 2>/dev/null | grep -qx 'relay test'; then break; fi
    if [ "$i" = 5 ]; then cat /tmp/caddy.log; exit 1; fi
    sleep 1
done
test ! -e /data/caddy/pki/authorities/local/root.key
for header in "Host: $RELAY_HOST" 'X-Forwarded-Proto: https'; do
    wget -Y off -SO- --header "$header" http://127.0.0.1:8443/ 2>&1 | grep -q '400 Bad Request'
done
# The original .env has no mode. It must still request the internal TLS issuer.
unset RELAY_TLS_MODE
caddy adapt --config /etc/caddy/Caddyfile | grep -q '"module":"internal"'
SH
echo 'Relay Web TLS OK'
