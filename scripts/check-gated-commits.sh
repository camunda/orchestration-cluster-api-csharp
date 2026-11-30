#!/usr/bin/env bash
# Verifies that HEAD only adds release-automation commits on top of the commit the
# security gate checked (GATED_SHA).
#
# The publish job resets to the branch tip to pick up the generate job's regenerated
# commit, and publish-with-retry.sh resets again after a push race. Either can adopt a
# commit someone merged after the gate ran, which would then be published unchecked.
# Regeneration and version-bump commits are fine: they only carry output derived from
# the gated source. Anything else means the gate did not check what is being released.
# They are recognised by author AND a `[skip ci]` subject: release automation always
# pushes with `[skip ci]`, while camunda-sdk-automation[bot] also authors squash-merged
# agent PRs, which change source and carry no `[skip ci]`.
#
# SECURITY_GATE_MODE mirrors the gate's `mode` input: `report` warns, `enforce` fails.
# The next release run, triggered by the newer commit, gates and publishes it.
set -euo pipefail

: "${GATED_SHA:?GATED_SHA must be set to the commit the security gate checked}"
MODE="${SECURITY_GATE_MODE:-enforce}"
# Authors of the commits release automation pushes: the generate job's regeneration
# commit and semantic-release's version bump.
ALLOWED_AUTHORS="${RELEASE_AUTOMATION_AUTHORS:-camunda-sdk-automation[bot]|semantic-release-bot}"

problem() {
  if [ "$MODE" = "report" ]; then
    echo "::warning::$1 (security gate in report mode; not blocking)"
  else
    echo "::error::$1"
    exit 1
  fi
}

if ! git merge-base --is-ancestor "$GATED_SHA" HEAD; then
  problem "HEAD ($(git rev-parse --short HEAD)) does not contain ${GATED_SHA}, the commit the security gate checked."
  exit 0
fi

unchecked=$(git log --format='%h %an: %s' "${GATED_SHA}..HEAD" \
  | awk -v allowed="$ALLOWED_AUTHORS" '{
      line = $0
      sub(/^[^ ]+ /, "", line)
      author = substr(line, 1, index(line, ": ") - 1)
      n = split(allowed, names, "|")
      ok = 0
      for (i = 1; i <= n; i++) if (author == names[i]) ok = 1
      if (index(line, "[skip ci]") == 0) ok = 0
      if (!ok) print $0
    }')

if [ -n "$unchecked" ]; then
  echo "Commits after ${GATED_SHA} that the security gate did not check:"
  echo "$unchecked"
  problem "the branch moved past the commit the security gate checked (${GATED_SHA}); releasing now would publish unchecked commits. The release run for the newer commit will gate and publish them."
  exit 0
fi

echo "Only release-automation commits since ${GATED_SHA}; the security gate's result covers this release."
