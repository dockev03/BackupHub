#!/usr/bin/env bash
# Writes the release notes of a tag (Markdown, on standard output) from its Conventional Commits since the previous
# release tag (vX.Y.Z, pre-releases skipped), grouped by type, then how to install and verify the release.
#
#   deploy/release/release-notes.sh <tag> [--previous TAG] [--image IMAGE] [--repo-url URL] [--unsigned-msi]
#
# --image: the published server image (ghcr.io/<owner>/<repo>/server:<version>). --repo-url: links "(#NN)" to its pull
# requests. --unsigned-msi: warns that the MSIs carry no Authenticode signature. No product name is written: the
# notes are the same for every brand.
set -euo pipefail

usage() {
  sed -n '2,10p' "$0" | sed 's/^# \{0,1\}//' >&2
  exit 2
}

[ $# -ge 1 ] || usage
TAG="$1"
shift
PREVIOUS=""
IMAGE=""
REPO_URL=""
UNSIGNED_MSI=false
while [ $# -gt 0 ]; do
  case "$1" in
    --previous) [ $# -ge 2 ] || usage; PREVIOUS="$2"; shift 2 ;;
    --image) [ $# -ge 2 ] || usage; IMAGE="$2"; shift 2 ;;
    --repo-url) [ $# -ge 2 ] || usage; REPO_URL="${2%/}"; shift 2 ;;
    --unsigned-msi) UNSIGNED_MSI=true; shift ;;
    *) usage ;;
  esac
done

SEMVER='^v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z.-]+)?$'
printf '%s' "$TAG" | grep -Eq "$SEMVER" || { echo "'$TAG' is not a SemVer tag (vX.Y.Z[-pre])." >&2; exit 2; }
git rev-parse --verify --quiet "$TAG^{commit}" >/dev/null || { echo "Unknown tag '$TAG'." >&2; exit 2; }
if [ -n "$PREVIOUS" ]; then
  git rev-parse --verify --quiet "$PREVIOUS^{commit}" >/dev/null || { echo "Unknown tag '$PREVIOUS'." >&2; exit 2; }
elif git rev-parse --verify --quiet "$TAG^" >/dev/null; then
  # The closest release tag before this one; a pre-release (vX.Y.Z-rc.N) is not a release.
  PREVIOUS="$(git describe --tags --abbrev=0 --match 'v[0-9]*.[0-9]*.[0-9]*' --exclude 'v*-*' "$TAG^" 2>/dev/null || true)"
fi
RANGE="$TAG"
[ -z "$PREVIOUS" ] || RANGE="$PREVIOUS..$TAG"

# One line per commit: the subject, then the body squashed on one line (for BREAKING CHANGE), separated by a tab.
declare -a feat=() fix=() security=() perf=() docs=() other=() breaking=()
while IFS=$'\t' read -r subject body; do
  [ -n "$subject" ] || continue
  line="$subject"
  if [ -n "$REPO_URL" ]; then
    # "(#73)" at the end of a squashed pull request becomes a link.
    line="$(printf '%s' "$line" | sed -E "s|\(#([0-9]+)\)$|([#\1]($REPO_URL/pull/\1))|")"
  fi
  if [[ "$subject" =~ ^([a-z]+)(\([^\)]*\))?(!)?:[[:space:]]+(.*)$ ]]; then
    type="${BASH_REMATCH[1]}"
    bang="${BASH_REMATCH[3]}"
    text="${line#*: }"
    text="$(printf '%s' "$text" | sed -E 's/^[[:space:]]+//')"
    if [ -n "$bang" ] || [[ "$body" == *"BREAKING CHANGE"* ]]; then
      breaking+=("$text")
    fi
    case "$type" in
      feat) feat+=("$text") ;;
      fix) fix+=("$text") ;;
      security) security+=("$text") ;;
      perf) perf+=("$text") ;;
      docs) docs+=("$text") ;;
      *) other+=("$text") ;;
    esac
  elif [[ "$subject" == "Merge "* ]]; then
    # A merge commit adds nothing: the commits of its branch are listed on their own.
    continue
  else
    other+=("$line")
  fi
done < <(git log --no-merges --format='%s%x09%b%x1e' "$RANGE" | tr '\n' ' ' | tr '\036' '\n' | sed -E 's/^[[:space:]]+//')

section() {
  local title="$1"
  shift
  [ $# -gt 0 ] || return 0
  printf '### %s\n\n' "$title"
  local item
  for item in "$@"; do printf -- '- %s\n' "$item"; done
  printf '\n'
}

VERSION="${TAG#v}"
printf '## %s\n\n' "$TAG"
if [[ "$VERSION" == *-* ]]; then
  printf '> Préversion : à installer pour essai, pas en production.\n\n'
fi
if [ -n "$PREVIOUS" ]; then
  printf 'Changements depuis %s.\n\n' "$PREVIOUS"
else
  printf 'Première version publiée.\n\n'
fi

total=$(( ${#feat[@]} + ${#fix[@]} + ${#security[@]} + ${#perf[@]} + ${#docs[@]} + ${#other[@]} ))
section 'Ruptures' ${breaking[@]+"${breaking[@]}"}
section 'Nouveautés' ${feat[@]+"${feat[@]}"}
section 'Corrections' ${fix[@]+"${fix[@]}"}
section 'Sécurité' ${security[@]+"${security[@]}"}
section 'Performances' ${perf[@]+"${perf[@]}"}
section 'Documentation' ${docs[@]+"${docs[@]}"}
section 'Maintenance' ${other[@]+"${other[@]}"}
[ "$total" -gt 0 ] || printf 'Aucun changement.\n\n'

printf '### Installation\n\n'
if [ -n "$IMAGE" ]; then
  printf -- '- Serveur : `docker-compose.yml` et `env.example` de cette page (à copier en `.env`), image `%s` (linux/amd64, linux/arm64), avec `BACKUPHUB_VERSION=%s` dans `.env`.\n' "$IMAGE" "$VERSION"
fi
printf -- '- Agents : archives Linux (`.tar.gz`) et Windows (`.zip`), MSI Windows (`fr-FR`, `en-US`), binaires Linux seuls pour la mise à jour à distance.\n'
printf -- '- Procédure complète : `docs/DEPLOYMENT.md`.\n\n'
if [ "$UNSIGNED_MSI" = true ]; then
  printf '> Les MSI de cette version ne portent pas de signature Authenticode : Windows SmartScreen avertit à l'"'"'installation.\n\n'
fi

printf '### Vérification\n\n'
printf '```bash\nsha256sum --check --ignore-missing SHA256SUMS\n```\n\n'
printf 'Quand la marque a une clé de mise à jour, chaque paquet est accompagné de sa signature `.minisig` (clé hors ligne) et `SHA256SUMS.minisig` signe la liste des sommes :\n\n'
printf '```bash\nminisign -V -P <clé-publique> -m SHA256SUMS\n```\n'
