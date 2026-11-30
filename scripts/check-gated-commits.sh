#!/usr/bin/env bash
# Verifies that HEAD adds nothing on top of the commit the security gate checked
# (GATED_SHA) except commits this release run made itself (ALLOWED_SHAS).
#
# The publish job resets to the branch tip to pick up the generate job's regeneration
# commit, and publish-with-retry.sh resets again after a push race. Either can adopt a
# commit merged after the gate ran, which would then be published unchecked.
#
# Automation commits are identified by SHA, recorded by the job that pushed them, never
# by author or subject: both are caller-controlled metadata that anyone with push access
# can set.
#
# SECURITY_GATE_MODE mirrors the gate's `mode` input: `report` warns, `enforce` fails.
# Every failure, including the check itself failing, goes through problem(), so report
# mode never blocks a release. The run for the newer commit gates and publishes it.
set -uo pipefail

MODE="${SECURITY_GATE_MODE:-enforce}"
ALLOWED=" $(echo "${ALLOWED_SHAS:-}" | tr -s '[:space:],' ' ') "

problem() {
  if [ "$MODE" = "report" ]; then
    echo "::warning::$1 (security gate in report mode; not blocking)"
    exit 0
  fi
  echo "::error::$1"
  exit 1
}

if [ -z "${GATED_SHA:-}" ]; then
  problem "GATED_SHA is not set, so the release cannot be tied to the commit the security gate checked."
fi

if ! git merge-base --is-ancestor "$GATED_SHA" HEAD 2>/dev/null; then
  problem "HEAD ($(git rev-parse --short HEAD 2>/dev/null)) does not contain ${GATED_SHA}, the commit the security gate checked."
fi

if ! commits=$(git rev-list "${GATED_SHA}..HEAD"); then
  problem "could not list the commits after ${GATED_SHA}, the commit the security gate checked."
fi

unchecked=""
for commit in $commits; do
  case "$ALLOWED" in
    *" ${commit} "*) ;;
    *) unchecked+="$(git log -1 --format='%h %an: %s' "$commit" 2>/dev/null || echo "$commit")"$'\n' ;;
  esac
done

if [ -n "$unchecked" ]; then
  echo "Commits after ${GATED_SHA} that the security gate did not check:"
  printf '%s' "$unchecked"
  problem "the branch moved past the commit the security gate checked (${GATED_SHA}); releasing now would publish unchecked commits. The release run for the newer commit will gate and publish them."
fi

echo "Only this run's own commits since ${GATED_SHA}; the security gate's result covers this release."
