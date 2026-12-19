#!/usr/bin/env bash
# Vendor the Camunda_Contract golden traces from orchestration-cluster-api-ada at a pinned commit.
# Usage: bash scripts/sync-contract-traces.sh <commit-sha>
# Copies every spec/traces/*.json present at that commit, plus spec/schema.json and spec/decisions.json.
# Uses the authenticated gh CLI (raw.githubusercontent.com is not reachable for private access).
set -euo pipefail
sha="${1:?usage: sync-contract-traces.sh <ada-commit-sha>}"
repo="camunda/orchestration-cluster-api-ada"
dest="$(cd "$(dirname "$0")/.." && pwd)/test/Camunda.Orchestration.Sdk.Tests/ContractTraces"
fetch() {
  gh api -H "Accept: application/vnd.github.raw" "repos/${repo}/contents/$1?ref=${sha}" > "$2"
}
# List first, in a checked assignment: a failed listing must abort before anything is deleted.
traces="$(gh api "repos/${repo}/contents/spec/traces?ref=${sha}" --jq '.[] | select(.name | endswith(".json")) | .name')"
if [ -z "${traces}" ]; then
  echo "No traces found in spec/traces at ${sha}; refusing to empty the corpus" >&2
  exit 1
fi
rm -f "${dest}"/*.json
for f in ${traces}; do
  fetch "spec/traces/${f}" "${dest}/${f}"
done
fetch "spec/schema.json" "${dest}/schema.json"
fetch "spec/decisions.json" "${dest}/decisions.json"
sed -i.bak -E "s#orchestration-cluster-api-ada/tree/[0-9a-f]+/spec#orchestration-cluster-api-ada/tree/${sha}/spec#" "${dest}/README.md"
rm -f "${dest}/README.md.bak"
echo "Vendored traces from ${sha}; update the PR reference in ${dest}/README.md if needed."
