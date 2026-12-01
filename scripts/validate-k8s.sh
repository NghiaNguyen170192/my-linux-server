#!/usr/bin/env bash
# Render every kustomization under k8s/ the way Flux would, then schema-check it.
#   scripts/validate-k8s.sh            # render + kubeconform (if installed)
#   OUT=/tmp/rendered scripts/validate-k8s.sh   # also keep the rendered YAML
#
# Apps whose secret.enc.yaml is not committed yet are rendered with their
# secret.example.yaml in its place, so the rest of the app is still checked.
# ${DOMAIN} and ${TZ} are replaced with example values, like Flux postBuild.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
WORK="$(mktemp -d)"
trap 'rm -rf "${WORK}"' EXIT
OUT="${OUT:-${WORK}/rendered}"
mkdir -p "${OUT}"

cp -r "${ROOT}/k8s" "${WORK}/k8s"

KUSTOMIZE=(kubectl kustomize)
if command -v kustomize >/dev/null 2>&1; then
  KUSTOMIZE=(kustomize build)
fi

status=0
dirs=()
while IFS= read -r -d '' file; do
  dirs+=("$(dirname "${file}")")
done < <(find "${WORK}/k8s" -name kustomization.yaml -not -path '*/templates/*' -not -path '*/components/*' -print0 | sort -z)

for dir in "${dirs[@]}"; do
  rel="${dir#"${WORK}/"}"
  if grep -qE '^\s*-\s*secret\.enc\.yaml' "${dir}/kustomization.yaml" && [[ ! -f "${dir}/secret.enc.yaml" ]]; then
    cp "${dir}/secret.example.yaml" "${dir}/secret.enc.yaml"
    echo "note: ${rel} has no secret.enc.yaml yet; rendering with secret.example.yaml"
  fi
  name="$(echo "${rel}" | tr '/' '_')"
  if ! "${KUSTOMIZE[@]}" "${dir}" > "${OUT}/${name}.yaml" 2> "${WORK}/err"; then
    echo "FAIL render ${rel}"
    cat "${WORK}/err"
    status=1
    continue
  fi
  sed -i -e 's/\${DOMAIN}/example.com/g' -e 's#\${TZ}#Etc/UTC#g' "${OUT}/${name}.yaml"
  # Drop the top-level `sops:` metadata of encrypted Secrets, as Flux does after
  # decrypting; the strict Secret schema rejects it otherwise.
  awk '/^sops:/ {skip=1; next} skip && /^[^[:space:]]/ {skip=0} !skip' "${OUT}/${name}.yaml" > "${OUT}/${name}.tmp" \
    && mv "${OUT}/${name}.tmp" "${OUT}/${name}.yaml"
  if grep -n '\${' "${OUT}/${name}.yaml" | grep -v '\$\${' >/dev/null; then
    echo "FAIL ${rel}: unknown \${VAR} left after substitution (only DOMAIN and TZ exist):"
    grep -n '\${' "${OUT}/${name}.yaml" | head -5
    status=1
  fi
  echo "ok   render ${rel}"
done

if command -v kubeconform >/dev/null 2>&1; then
  echo "kubeconform:"
  kubeconform -strict -summary \
    -ignore-missing-schemas \
    -schema-location default \
    -schema-location 'https://raw.githubusercontent.com/datreeio/CRDs-catalog/main/{{.Group}}/{{.ResourceKind}}_{{.ResourceAPIVersion}}.json' \
    "${OUT}"/*.yaml || status=1
else
  echo "kubeconform not installed; rendered only."
fi

exit "${status}"
