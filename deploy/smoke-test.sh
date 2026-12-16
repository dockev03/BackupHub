#!/usr/bin/env bash
# Smoke test of docker-compose.yml with an already built image (CI, or locally before a release):
# the stack becomes healthy, HTTPS answers, HTTP redirects, and the self-signed certificate (whose
# fingerprint is logged) survives a restart.
# Usage: BACKUPHUB_IMAGE=backuphub-server BACKUPHUB_VERSION=ci deploy/smoke-test.sh
set -euo pipefail
cd "$(dirname "$0")"

export DB_PASSWORD="${DB_PASSWORD:-$(openssl rand -hex 24)}"

# Key ring certificate (S5), made as docs/DEPLOYMENT.md says; world-readable here so that uid 1654 can read the
# bind-mounted secrets without sudo (a real install gives them to uid 1654 instead).
secrets=$(mktemp -d)
openssl rand -base64 32 | tr -d '\n' >"$secrets/dataprotection.password"
openssl req -x509 -newkey rsa:3072 -sha256 -days 3650 -nodes -subj "/CN=smoke key ring" \
  -keyout "$secrets/key.pem" -out "$secrets/cert.pem" 2>/dev/null
openssl pkcs12 -export -inkey "$secrets/key.pem" -in "$secrets/cert.pem" \
  -passout "file:$secrets/dataprotection.password" -out "$secrets/dataprotection.pfx"
chmod 644 "$secrets/dataprotection.pfx" "$secrets/dataprotection.password"
export BACKUPHUB_DATAPROTECTION_CERTIFICATE_FILE="$secrets/dataprotection.pfx"
export BACKUPHUB_DATAPROTECTION_PASSWORD_FILE="$secrets/dataprotection.password"

compose() { docker compose --project-name backuphub-smoke --env-file /dev/null "$@"; }
cleanup() {
  local status=$?
  if [ "$status" -ne 0 ]; then compose logs server || true; fi
  compose down --volumes >/dev/null 2>&1 || true
  rm -rf "$secrets"
  exit "$status"
}
trap cleanup EXIT

fingerprint() {
  openssl s_client -connect 127.0.0.1:8443 </dev/null 2>/dev/null \
    | openssl x509 -noout -fingerprint -sha256 | cut -d= -f2
}

compose up --detach --wait --wait-timeout 180

echo "-> HTTPS readiness"
curl --fail --silent --insecure https://127.0.0.1:8443/health/ready >/dev/null

echo "-> HTTP redirects to HTTPS"
redirect=$(curl --silent --output /dev/null --write-out '%{http_code} %{redirect_url}' http://127.0.0.1:8080/agents)
[ "$redirect" = "307 https://127.0.0.1:8443/agents" ] || { echo "unexpected redirect: $redirect"; exit 1; }

echo "-> Logged fingerprint matches the served certificate"
before=$(fingerprint)
# Logs read first: under pipefail, `grep -q` stops at the first match and the writer killed by SIGPIPE fails the pipe.
logs=$(compose logs server)
grep -q "TLS fingerprint.*$before" <<<"$logs" || { echo "fingerprint $before not found in logs"; exit 1; }

echo "-> Key ring encrypted with the certificate"
if grep -q "No XML encryptor configured\|stored unencrypted" <<<"$logs"; then echo "the key ring is not encrypted"; exit 1; fi

echo "-> Agents CA and channel keys encrypted with the certificate"
for key in ca/ca.key agents-tls/server.key; do
  compose cp "server:/app/data/$key" "$secrets/copied.key" >/dev/null
  grep -q "BEGIN ENCRYPTED PRIVATE KEY" "$secrets/copied.key" || { echo "$key is not encrypted"; exit 1; }
  if grep -q "BEGIN PRIVATE KEY" "$secrets/copied.key"; then echo "$key is in clear"; exit 1; fi
done

echo "-> Certificate kept across a restart"
compose restart server >/dev/null
compose up --detach --wait --wait-timeout 180 server >/dev/null
after=$(fingerprint)
[ "$before" = "$after" ] || { echo "certificate changed: $before -> $after"; exit 1; }

echo "Smoke test passed"
