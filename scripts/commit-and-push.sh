#!/usr/bin/env bash
# Commit k8s/ changes made by CI and push to main, rebasing if main moved.
#   scripts/commit-and-push.sh "<message>"
# The push uses GITHUB_TOKEN, which does not trigger other workflows, so the
# commit cannot loop back into a build. Flux picks it up on its next poll.
set -euo pipefail
msg="$1"

git config user.name "github-actions[bot]"
git config user.email "41898282+github-actions[bot]@users.noreply.github.com"

git add k8s/
if git diff --cached --quiet; then
  echo "No manifest change (tag already set)."
  exit 0
fi
git commit -m "${msg}"

for attempt in 1 2 3 4 5; do
  if git push origin HEAD:main; then
    exit 0
  fi
  echo "Push rejected (attempt ${attempt}); rebasing on main."
  git pull --rebase origin main
  sleep $((attempt * 2))
done
echo "Could not push after 5 attempts."
exit 1
