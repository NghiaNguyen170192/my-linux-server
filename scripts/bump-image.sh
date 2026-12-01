#!/usr/bin/env bash
# Set newTag for one image in k8s/apps/<app>/kustomization.yaml.
#   scripts/bump-image.sh <app> <image-name-in-kustomization> <tag>
# Used by .github/workflows/build-deploy.yml. Inputs may come from another
# repository's dispatch payload, so every value is checked before use.
set -euo pipefail
app="${1:-}"; image="${2:-}"; tag="${3:-}"

[[ "${app}"   =~ ^[a-z0-9][a-z0-9-]{0,62}$ ]]      || { echo "bad app name: ${app}"; exit 1; }
[[ "${image}" =~ ^[a-z0-9][a-z0-9._/-]{0,127}$ ]]  || { echo "bad image name: ${image}"; exit 1; }
[[ "${tag}"   =~ ^[A-Za-z0-9_][A-Za-z0-9._-]{0,127}$ ]] || { echo "bad tag: ${tag}"; exit 1; }

file="k8s/apps/${app}/kustomization.yaml"
[[ -f "${file}" ]] || { echo "${file} not found. Create the app with scripts/new-service.ps1 first."; exit 1; }

export IMAGE="${image}" TAG="${tag}"
if [[ "$(yq '[.images[] | select(.name == strenv(IMAGE))] | length' "${file}")" != "1" ]]; then
  echo "${file} has no images: entry named ${image}"
  exit 1
fi
yq -i '(.images[] | select(.name == strenv(IMAGE))).newTag = strenv(TAG)' "${file}"
echo "${file}: ${image} -> ${tag}"
