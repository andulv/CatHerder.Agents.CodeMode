#!/usr/bin/env bash
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
dest="$root/artifacts/gemini-provider"
revision=b20fd343444e8203aec5e2df2e91132a947609e9
if [[ ! -d "$dest/.git" ]]; then
    mkdir -p "$dest"
    git -C "$dest" init -q
    git -C "$dest" remote add origin https://github.com/andulv/CatHerder.Agents.AI.Gemini.git
    git -C "$dest" fetch --depth 1 origin "$revision"
    git -C "$dest" checkout --detach FETCH_HEAD
fi
if [[ "$(git -C "$dest" rev-parse HEAD)" != "$revision" ]]; then
    echo "Unexpected Gemini revision in $dest. Use a separate checkout or remove the generated checkout." >&2
    exit 1
fi
# The upstream source project has unversioned package references and no committed
# Directory.Packages.props. Supply the benchmark's pinned MAF version in this
# disposable checkout, not in the user's original Gemini repository.
if [[ ! -f "$dest/Directory.Packages.props" ]]; then
    cat > "$dest/Directory.Packages.props" <<'EOF'
<Project>
  <PropertyGroup>
    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
  </PropertyGroup>
  <ItemGroup>
    <PackageVersion Include="Microsoft.Agents.AI" Version="1.28.0" />
    <PackageVersion Include="Microsoft.Extensions.Logging.Abstractions" Version="10.0.13" />
  </ItemGroup>
</Project>
EOF
fi
printf 'Gemini provider source: %s (%s)\n' "$dest" "$revision"
