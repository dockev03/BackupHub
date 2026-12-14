#!/usr/bin/env bash
# Signs an agent package for the remote updates (F41, ADR-0011) with the brand's offline minisign key, writing
# <package>.minisig next to it with the trusted comment the agent checks: product=<serviceName> version=X.Y.Z rid=<rid>.
#
#   deploy/agent/sign-package.sh <package> <linux-x64|linux-arm64|win-x64> <X.Y.Z> [--brand NAME] [--key FILE]
#
# Run it on the offline machine that holds the secret key (default: ~/.minisign/minisign.key); minisign asks for its
# password. Needs minisign 0.11 or later (pre-hashed signatures, the only ones the agent accepts).
set -euo pipefail

usage() {
  sed -n '2,9p' "$0" | sed 's/^# \{0,1\}//' >&2
  exit 2
}

[ $# -ge 3 ] || usage
PACKAGE="$1"
RID="$2"
VERSION="$3"
shift 3
BRAND=default
KEY="${HOME}/.minisign/minisign.key"
while [ $# -gt 0 ]; do
  case "$1" in
    --brand) [ $# -ge 2 ] || usage; BRAND="$2"; shift 2 ;;
    --key) [ $# -ge 2 ] || usage; KEY="$2"; shift 2 ;;
    *) usage ;;
  esac
done

[ -f "$PACKAGE" ] || { echo "Package '$PACKAGE' not found." >&2; exit 2; }
[ -f "$KEY" ] || { echo "Secret key '$KEY' not found (minisign -G creates one)." >&2; exit 2; }
case "$RID" in linux-x64 | linux-arm64 | win-x64) ;; *) echo "Unknown runtime '$RID'." >&2; usage ;; esac
printf '%s' "$BRAND" | grep -Eq '^[a-z0-9][a-z0-9-]*$' || { echo "--brand must be a folder name under branding/ (a-z, 0-9, -)." >&2; exit 2; }
# A release version only: the agent compares X.Y.Z and refuses a suffix.
printf '%s' "$VERSION" | grep -Eq '^(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})$' \
  || { echo "The version must be X.Y.Z without a leading zero or a suffix." >&2; exit 2; }
command -v minisign >/dev/null 2>&1 || { echo "minisign is not installed (https://jedisct1.github.io/minisign/)." >&2; exit 2; }

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
BRAND_FILE="$ROOT/branding/$BRAND/agent-brand.json"
[ -f "$BRAND_FILE" ] || { echo "Brand file '$BRAND_FILE' not found." >&2; exit 2; }
# Same closed pattern as build/AgentBrand.targets: the product is the brand's service name.
PRODUCT="$(sed -n 's/^[[:space:]]*"serviceName"[[:space:]]*:[[:space:]]*"\([a-z][a-z0-9-]\{1,40\}\)".*/\1/p' "$BRAND_FILE")"
[ -n "$PRODUCT" ] || { echo "No valid serviceName in '$BRAND_FILE'." >&2; exit 2; }

COMMENT="product=$PRODUCT version=$VERSION rid=$RID"
minisign -S -s "$KEY" -m "$PACKAGE" -x "$PACKAGE.minisig" -t "$COMMENT"

# The server announces this checksum with the package; the agent checks both.
if command -v sha256sum >/dev/null 2>&1; then
  sha256sum "$PACKAGE"
else
  shasum -a 256 "$PACKAGE"
fi
echo "Signed: $PACKAGE.minisig ($COMMENT)"
