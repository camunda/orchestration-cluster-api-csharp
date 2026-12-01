#!/usr/bin/env bash
# Vendor the Camunda_Contract golden traces from orchestration-cluster-api-ada at a pinned commit.
# Usage: bash scripts/sync-contract-traces.sh <commit-sha>
set -euo pipefail
sha="${1:?usage: sync-contract-traces.sh <ada-commit-sha>}"
dest="$(cd "$(dirname "$0")/.." && pwd)/test/Camunda.Orchestration.Sdk.Tests/ContractTraces"
base="https://raw.githubusercontent.com/camunda/orchestration-cluster-api-ada/${sha}/spec"
for f in slots backpressure lease rpc_gate retry http_gate; do
  curl -fsSL "${base}/traces/${f}.json" -o "${dest}/${f}.json"
done
curl -fsSL "${base}/schema.json" -o "${dest}/schema.json"
sed -i.bak -E "s#orchestration-cluster-api-ada/tree/[0-9a-f]+/spec#orchestration-cluster-api-ada/tree/${sha}/spec#" "${dest}/README.md"
rm -f "${dest}/README.md.bak"
echo "Vendored traces from ${sha}; update the PR reference in ${dest}/README.md if needed."
