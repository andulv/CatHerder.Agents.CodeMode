#!/usr/bin/env bash
set -euo pipefail

# Download the published WASM artifact; do not install or run npm package code.
version=0.3.1
root="$(cd "$(dirname "$0")/.." && pwd)"
dest="$root/artifacts/djs"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT

curl --fail --silent --show-error --location \
    "https://registry.npmjs.org/@earendil-works/djs/-/djs-${version}.tgz" \
    --output "$tmp/djs.tgz"
tar -xzf "$tmp/djs.tgz" -C "$tmp" \
    package/wasm/djs.wasm package/LICENSE-MIT package/LICENSE-APACHE
mkdir -p "$dest"
install -m 0644 "$tmp/package/wasm/djs.wasm" "$dest/djs.wasm"
install -m 0644 "$tmp/package/LICENSE-MIT" "$tmp/package/LICENSE-APACHE" "$dest/"
printf '%s\n' "$version" > "$dest/version.txt"
printf 'djs %s: %s/djs.wasm\n' "$version" "$dest"
