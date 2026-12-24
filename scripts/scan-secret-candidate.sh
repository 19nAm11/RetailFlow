#!/usr/bin/env bash
# Scan publishable candidate paths with a previously verified Gitleaks executable.
set -euo pipefail
shopt -s nocasematch
scanner="$1"
: "${RUNNER_TEMP:?Missing temporary directory}"
cd "$(git rev-parse --show-toplevel)"
config="$PWD/.gitleaks.toml"
scratch="$(mktemp -d "$RUNNER_TEMP/retailflow-secret-candidate.XXXXXX")"
trap 'rm -rf -- "$scratch"' EXIT
mkdir -p "$scratch/source" "$scratch/gzip" "$scratch/archives"

# A scanner can misidentify plain text as a compressed stream. Always scan
# ordinary files without archive detection, then expand known gzip evidence.
git ls-files -z --cached --others --exclude-standard > "$scratch/paths"
has_gzip=false
has_archives=false
while IFS= read -r -d '' file; do
  if [[ -L "$file" ]]; then
    printf 'Review symbolic link before candidate scanning: %s\n' "$file" >&2
    exit 1
  fi
  [[ -f "$file" ]] || continue
  mkdir -p "$scratch/source/$(dirname -- "$file")"
  cp -- "$file" "$scratch/source/$file"
  case "$file" in
    *.tar.gz|*.tgz|*.tar|*.zip|*.7z|*.rar|*.bz2|*.xz|*.br|*.zst)
      mkdir -p "$scratch/archives/$(dirname -- "$file")"
      cp -- "$file" "$scratch/archives/$file"
      has_archives=true
      ;;
    *.gz)
      mkdir -p "$scratch/gzip/$(dirname -- "$file")"
      gzip -cd -- "$file" > "$scratch/gzip/${file%.[gG][zZ]}"
      has_gzip=true
      ;;
  esac
done < "$scratch/paths"

scan_dir() {
  local status=0 log="$scratch/scan.log"
  "$scanner" dir "$1" --config "$config" --max-archive-depth="$2" --redact=100 --no-banner --no-color 2>"$log" || status=$?
  cat "$log" >&2
  if [[ "$status" -ne 0 ]]; then
    return "$status"
  fi
  if grep -Eq '(^|[[:space:]])ERR(OR)?[[:space:]]' "$log"; then
    printf 'Candidate scan reported an incomplete read.\n' >&2
    return 2
  fi
}
scan_dir "$scratch/source" 0
if "$has_gzip"; then
  scan_dir "$scratch/gzip" 0
fi
if "$has_archives"; then
  scan_dir "$scratch/archives" 2
fi
