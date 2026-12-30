#!/usr/bin/env bash
# Downloads the pinned Z3 libraries, checks their checksum and unpacks them.
# Usage: fetch.sh <native folder> [<file in the archive>...]
# Writes to <native folder>/z3/<version>; without file names it unpacks everything.
set -euo pipefail

pins="$(dirname "$0")/package.json"
version="$(jq -er .version "$pins")"
url="$(jq -er .libraries.url "$pins")"
archive="$(mktemp)"
trap 'rm -f "$archive"' EXIT

echo "Downloading $url"
curl -fsSL --retry 3 --max-time 600 "$url" -o "$archive"
echo "$(jq -er .libraries.sha256 "$pins")  $archive" | sha256sum --check --strict
mkdir -p "$1/z3/$version"
unzip -qo "$archive" "${@:2}" -d "$1/z3/$version"
