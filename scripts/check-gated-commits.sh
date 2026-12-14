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
#
# Exit 78 means "superseded": commits merged after the gate ran, and at least one of
# none of them carries a GitHub skip-ci marker, so a newer release run gates and publishes everything.
# Callers stand down without publishing and without failing the run.
set -uo pipefail

MODE="${SECURITY_GATE_MODE:-enforce}"
ALLOWED=" $(echo "${ALLOWED_SHAS:-}" | tr -s '[:space:],' ' ') "
SUPERSEDED_EXIT=78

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

# GitHub skips a whole push's workflows when a commit message in it carries any of these
# markers (case-insensitive) or a `skip-checks: true` trailer.
skips_ci() {
  local msg
  msg=$(git log -1 --format='%B' "$1" 2>/dev/null) || return 1
  printf '%s\n' "$msg" | grep -qiE '\[(skip ci|ci skip|no ci|skip actions|actions skip)\]' && return 0
  printf '%s\n' "$msg" | grep -qiE '^skip-checks: *true[[:space:]]*$'
}

unchecked=""
skipped=""
# Conservative: a skip marker on ANY unchecked commit may have suppressed the push's
# release run (GitHub skips the whole push if a commit in it is marked), and we cannot
# tell push boundaries apart here. Only claim "superseded" when none is marked, so every
# push after the gate necessarily started its own release run.
for commit in $commits; do
  case "$ALLOWED" in
    *" ${commit} "*) ;;
    *)
      unchecked+="$(git log -1 --format='%h %an: %s' "$commit" 2>/dev/null || echo "$commit")"$'\n'
      skips_ci "$commit" && skipped=true
      ;;
  esac
done
releasing=""
if [ -n "$unchecked" ] && [ -z "$skipped" ]; then
  releasing=true
fi

if [ -n "$unchecked" ]; then
  echo "Commits after ${GATED_SHA} that the security gate did not check:"
  printf '%s' "$unchecked"
  if [ -n "$releasing" ]; then
    echo "::notice::Release superseded: the branch moved past ${GATED_SHA} during this run. Not publishing; the release run for the newer commit will gate and publish everything."
    exit "$SUPERSEDED_EXIT"
  fi
  problem "the branch moved past the commit the security gate checked (${GATED_SHA}); releasing now would publish unchecked commits. The release run for the newer commit will gate and publish them."
fi

echo "Only this run's own commits since ${GATED_SHA}; the security gate's result covers this release."
