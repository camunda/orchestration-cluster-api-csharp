#!/usr/bin/env bash
# Tests for check-gated-commits.sh superseded classification. Run: bash scripts/test-check-gated-commits.sh
set -uo pipefail
SCRIPT="$(cd "$(dirname "$0")" && pwd)/check-gated-commits.sh"
tmp=$(mktemp -d); trap 'rm -rf "$tmp"' EXIT
fail=0
run() { # name expected-exit msg...
  local name=$1 want=$2; shift 2
  rm -rf "$tmp/r"; git init -q "$tmp/r"; cd "$tmp/r"
  git -c user.name=t -c user.email=t@t commit -q --allow-empty -m base
  local gated; gated=$(git rev-parse HEAD)
  for m in "$@"; do git -c user.name=t -c user.email=t@t commit -q --allow-empty -m "$m"; done
  GATED_SHA=$gated SECURITY_GATE_MODE=enforce bash "$SCRIPT" >/dev/null 2>&1; local got=$?
  cd - >/dev/null
  if [ "$got" != "$want" ]; then echo "FAIL $name: want $want got $got"; fail=1; else echo "ok $name"; fi
}
run "no new commits" 0
run "plain commit supersedes" 78 "feat: x"
for marker in "[skip ci]" "[ci skip]" "[no ci]" "[skip actions]" "[actions skip]" "[SKIP CI]"; do
  run "marker $marker not superseded" 1 "chore: x $marker"
done
run "skip-checks trailer not superseded" 1 $'chore: x\n\nskip-checks: true'
run "push tip skipped, earlier not" 1 "feat: a" "chore: b [skip ci]"
run "push tip releasing, earlier skipped" 1 "chore: a [skip ci]" "feat: b"
run "two plain commits supersede" 78 "feat: a" "fix: b"
# Marker early in a message far larger than a pipe buffer: grep -q exits at the first
# match, so a `printf | grep -q` under pipefail would report SIGPIPE (141) as "no marker".
big=$(head -c 100000 /dev/zero | tr '\0' 'x')
run "marker before huge body not superseded" 1 "chore: x [skip ci]"$'\n\n'"$big"
run "trailer before huge body not superseded" 1 $'chore: x\n\nskip-checks: true\n'"$big"
exit $fail
