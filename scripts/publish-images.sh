#!/usr/bin/env bash
# Builds the five images for amd64 and arm64 and pushes them to GHCR.
# Usage: scripts/publish-images.sh [version]     (default: appVersion of the Helm chart)
# Needs: docker buildx, QEMU for arm64, and `docker login ghcr.io`.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
version="${1:-$(sed -n 's/^appVersion: *"\{0,1\}\([^"]*\)"\{0,1\}$/\1/p' "$root/ledger-lite-releases/helm-chart/Chart.yaml")}"
registry="${REGISTRY:-ghcr.io/chandanteekinavar}"
platforms="${PLATFORMS:-linux/amd64,linux/arm64}"
builder="${BUILDER:-multiarch}"

docker buildx inspect "$builder" >/dev/null 2>&1 ||
  docker buildx create --name "$builder" --driver docker-container >/dev/null

for component in api worker web migrations report-cron; do
  image="$registry/ledger-lite-$component:$version"
  echo "==> $image ($platforms)"
  docker buildx build --builder "$builder" --platform "$platforms" \
    --label "org.opencontainers.image.source=https://github.com/ChandanTeekinavar/ledger-lite" \
    --label "org.opencontainers.image.version=$version" \
    -t "$image" --push "$root/$component"
done
echo "all images pushed, version $version"
