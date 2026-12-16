#!/usr/bin/env bash
# Builds the agent package of one runtime (W05): the self-contained single-file agent, the install script(s)
# rendered for the brand (W04) and, on Linux, the systemd unit, in a tar.gz (Linux) or a zip (Windows).
#
#   deploy/agent/package.sh <linux-x64|linux-arm64|win-x64> <output-dir> [--brand NAME] [--version X.Y.Z] [--raw-binary]
#
# The archive is <binaryName>-<version>-<rid>.tar.gz|zip, holding one folder of the same name. --raw-binary (Linux)
# also leaves the single-file agent as <binaryName>-<version>-<rid>: the package of a remote update (F41). Needs the
# .NET SDK and, for a Windows package, zip.
set -euo pipefail

usage() {
  sed -n '2,10p' "$0" | sed 's/^# \{0,1\}//' >&2
  exit 2
}

[ $# -ge 2 ] || usage
RID="$1"
OUT="$2"
shift 2
BRAND=default
VERSION=0.0.0-dev
RAW_BINARY=false
while [ $# -gt 0 ]; do
  case "$1" in
    --brand) [ $# -ge 2 ] || usage; BRAND="$2"; shift 2 ;;
    --version) [ $# -ge 2 ] || usage; VERSION="$2"; shift 2 ;;
    --raw-binary) RAW_BINARY=true; shift ;;
    *) usage ;;
  esac
done

case "$RID" in linux-x64 | linux-arm64 | win-x64) ;; *) echo "Unknown runtime '$RID'." >&2; usage ;; esac
# The remote update of a Windows agent installs the MSI, not the bare executable.
[ "$RAW_BINARY" = false ] || [ "$RID" != win-x64 ] || { echo "--raw-binary is for Linux: a Windows agent is updated with its MSI." >&2; exit 2; }
printf '%s' "$BRAND" | grep -Eq '^[a-z0-9][a-z0-9-]*$' || { echo "--brand must be a folder name under branding/ (a-z, 0-9, -)." >&2; exit 2; }
printf '%s' "$VERSION" | grep -Eq '^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$' || { echo "--version must be SemVer (x.y.z or x.y.z-pre)." >&2; exit 2; }

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
PROJECT="$ROOT/deploy/agent/Agent.Distribution.proj"
mkdir -p "$OUT"
OUT="$(cd "$OUT" && pwd)"

# Validates the brand (the build fails on an invalid one) and gives the name of the binary.
BINARY="$(dotnet msbuild "$PROJECT" -nologo -getProperty:AgentBinaryName -p:Brand="$BRAND")"
[ -n "$BINARY" ] || { echo "Invalid or missing branding/$BRAND/agent-brand.json." >&2; exit 1; }

NAME="$BINARY-$VERSION-$RID"
WORK="$OUT/work-$RID"
PACKAGE="$WORK/$NAME"
rm -rf -- "$WORK"
mkdir -p "$PACKAGE"

dotnet publish "$ROOT/src/BackupHub.Agent/BackupHub.Agent.csproj" \
  --configuration Release --runtime "$RID" --self-contained \
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:DebugType=none \
  -p:Brand="$BRAND" -p:Version="$VERSION" \
  --output "$WORK/publish"

EXE="$BINARY"
[ "$RID" = win-x64 ] && EXE="$BINARY.exe"
[ -f "$WORK/publish/$EXE" ] || { echo "$EXE was not produced." >&2; exit 1; }
cp -- "$WORK/publish/$EXE" "$PACKAGE/$EXE"

dotnet msbuild "$PROJECT" -nologo -target:Render -p:Rid="$RID" -p:Brand="$BRAND" -p:StageDir="$PACKAGE"

if [ "$RID" = win-x64 ]; then
  command -v zip >/dev/null 2>&1 || { echo "zip is required for a Windows package." >&2; exit 1; }
  rm -f -- "$OUT/$NAME.zip"
  (cd "$WORK" && zip -qr "$OUT/$NAME.zip" "$NAME")
  ARCHIVE="$OUT/$NAME.zip"
else
  chmod 0755 "$PACKAGE/$EXE" "$PACKAGE/install.sh"
  if [ "$RAW_BINARY" = true ]; then
    install -m 0755 -- "$PACKAGE/$EXE" "$OUT/$NAME"
    echo "$OUT/$NAME"
  fi
  ARCHIVE="$OUT/$NAME.tar.gz"
  tar --owner=0 --group=0 --numeric-owner --sort=name -C "$WORK" -czf "$ARCHIVE" "$NAME"
fi
rm -rf -- "$WORK"
echo "$ARCHIVE"
