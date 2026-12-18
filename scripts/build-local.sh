#!/usr/bin/env bash
# Build from the committed spec bundle (external-spec/bundled/), as CI and releases do.
# To refresh the bundle from upstream first, run scripts/bundle-spec.sh (or build.sh).
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$REPO_ROOT"

echo "=== Camunda C# SDK Build (local) ==="

# Step 1: Generate C# client from the committed bundle
echo ""
echo "--- Step 1: Generate SDK ---"
dotnet run --project src/Camunda.Orchestration.Sdk.Generator

# Step 2: Format generated code
echo ""
echo "--- Step 2: Format generated code ---"
dotnet format src/Camunda.Orchestration.Sdk/Camunda.Orchestration.Sdk.csproj --no-restore

# Step 3: Build
echo ""
echo "--- Step 3: Build ---"
dotnet build --configuration Release

# Step 4: Build examples (type-check compilable code samples)
echo ""
echo "--- Step 4: Build examples ---"
dotnet build docs/examples/Examples.csproj --configuration Release

# Step 5: Check README snippet sync (does not modify README)
echo ""
echo "--- Step 5: Check README snippet sync ---"
python3 scripts/sync-readme-snippets.py --check

# Step 6: Lint check (verify formatting matches .editorconfig)
echo ""
echo "--- Step 6: Lint check ---"
dotnet format --verify-no-changes

# Step 7: Unit tests (acceptance gate — integration tests are separate)
echo ""
echo "--- Step 7: Unit tests ---"
dotnet test test/Camunda.Orchestration.Sdk.Tests --configuration Release --no-build

echo ""
echo "=== Build complete ==="
