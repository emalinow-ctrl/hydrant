#!/usr/bin/env bash
# Writes WinGet manifests for one Hydrant release.
# Usage: packaging/winget/generate.sh <version-without-v> <SHA256SUMS.txt> <out-dir>
# The hashes come from the release's own SHA256SUMS.txt, so the manifests always match the files.
set -euo pipefail

version="$1"; sums="$2"; out="$3"
id="emalinow-ctrl.Hydrant"
base="https://github.com/emalinow-ctrl/hydrant/releases/download/v${version}"

hash_for() {
  local name="$1" h
  h="$(awk -v n="$name" '$2 == n { print $1 }' "$sums")"
  if [[ -z "$h" ]]; then echo "no hash for $name in $sums" >&2; exit 1; fi
  echo "$h"
}

x64="$(hash_for "hydrant-v${version}-win-x64.exe")"
arm64="$(hash_for "hydrant-v${version}-win-arm64.exe")"

dir="$out/manifests/e/emalinow-ctrl/Hydrant/${version}"
mkdir -p "$dir"

cat > "$dir/${id}.yaml" <<YAML
# yaml-language-server: \$schema=https://aka.ms/winget-manifest.version.1.6.0.schema.json
PackageIdentifier: ${id}
PackageVersion: ${version}
DefaultLocale: en-US
ManifestType: version
ManifestVersion: 1.6.0
YAML

cat > "$dir/${id}.installer.yaml" <<YAML
# yaml-language-server: \$schema=https://aka.ms/winget-manifest.installer.1.6.0.schema.json
PackageIdentifier: ${id}
PackageVersion: ${version}
MinimumOSVersion: 10.0.16299.0
InstallerType: portable
Commands:
  - hydrant
Installers:
  - Architecture: x64
    InstallerUrl: ${base}/hydrant-v${version}-win-x64.exe
    InstallerSha256: ${x64^^}
  - Architecture: arm64
    InstallerUrl: ${base}/hydrant-v${version}-win-arm64.exe
    InstallerSha256: ${arm64^^}
ManifestType: installer
ManifestVersion: 1.6.0
YAML

cat > "$dir/${id}.locale.en-US.yaml" <<YAML
# yaml-language-server: \$schema=https://aka.ms/winget-manifest.defaultLocale.1.6.0.schema.json
PackageIdentifier: ${id}
PackageVersion: ${version}
PackageLocale: en-US
Publisher: emalinow-ctrl
PublisherUrl: https://github.com/emalinow-ctrl
PackageName: Hydrant
PackageUrl: https://github.com/emalinow-ctrl/hydrant
License: MIT
LicenseUrl: https://github.com/emalinow-ctrl/hydrant/blob/main/LICENSE
ShortDescription: Mount remote files as a Windows folder and download only the bytes you read.
Description: Hydrant puts HuggingFace models, remote zip and tar archives, S3 buckets and any range-capable URL into a normal Windows folder using the Cloud Files API, fetching only the byte ranges programs actually read.
Moniker: hydrant
Tags:
  - cloud-files
  - huggingface
  - s3
  - zip
  - on-demand
ReleaseNotesUrl: https://github.com/emalinow-ctrl/hydrant/releases/tag/v${version}
ManifestType: defaultLocale
ManifestVersion: 1.6.0
YAML

echo "Wrote $dir"
