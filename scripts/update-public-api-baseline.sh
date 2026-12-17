#!/usr/bin/env bash
# Rewrites test/Camunda.Orchestration.Sdk.Tests/PublicApi.shipped.txt from the built
# SDK, then checks the rewritten baseline passes. Run after a Release build.
#
# The Spec sync workflow and backports run this as part of `regenerate`
# (.github/backport.yml): the baseline follows the generated code, and the change
# shows up for review in their pull request. PublicApiSurfaceTests refuses to rewrite
# the baseline when CI=true, so this sets CI=false for its own run.
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$REPO_ROOT"

TESTS=test/Camunda.Orchestration.Sdk.Tests
FILTER='FullyQualifiedName~PublicApiSurfaceTests'

# The test fails on purpose after rewriting, so its exit status says nothing here.
CI=false UPDATE_PUBLIC_API_BASELINE=1 dotnet test "$TESTS" --configuration Release --no-build \
  --framework net8.0 --filter "$FILTER" >/dev/null || true

dotnet test "$TESTS" --configuration Release --no-build --framework net8.0 --filter "$FILTER"
