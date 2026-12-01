#!/usr/bin/env bash
# Fail if a plaintext Kubernetes Secret is about to be committed under k8s/.
#  - every *.enc.yaml must be SOPS-encrypted (sops metadata + ENC[...] values)
#  - any other YAML with `kind: Secret` must be a *.example.yaml whose values are empty
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "${ROOT}"
status=0

while IFS= read -r -d '' f; do
  if ! grep -q '^sops:' "$f" || ! grep -q 'ENC\[' "$f"; then
    echo "NOT ENCRYPTED: $f  (run: sops --encrypt --in-place $f)"
    status=1
  fi
done < <(find k8s -name '*.enc.yaml' -print0)

while IFS= read -r -d '' f; do
  case "$f" in
    *.enc.yaml) continue ;;
    *.example.yaml)
      # Example files may hold structure only. A non-empty value under a
      # password/token/key name is treated as a leak.
      if grep -nEi '^\s+[A-Z0-9_.-]*(PASSWORD|TOKEN|SECRET|KEY|connection)[A-Z0-9_.-]*:\s*"?[^"#[:space:]]+' "$f" \
          | grep -vE ':\s*""' | grep -vE 'auth":""' >/dev/null; then
        echo "VALUE IN EXAMPLE: $f"
        status=1
      fi
      ;;
    *)
      if grep -qE '^kind:\s*Secret\b' "$f"; then
        echo "PLAINTEXT SECRET: $f  (rename to secret.enc.yaml and encrypt with sops)"
        status=1
      fi
      ;;
  esac
done < <(find k8s infra -name '*.yaml' -print0 -o -name '*.yml' -print0)

[[ $status -eq 0 ]] && echo "secret check passed"
exit $status
