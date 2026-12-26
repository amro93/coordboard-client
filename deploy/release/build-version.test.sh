#!/usr/bin/env bash
# Checks build-version.sh in a throwaway repository: bash deploy/release/build-version.test.sh
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
failed=0

git_() { git -c user.name=test -c user.email=test@example.invalid -c init.defaultBranch=main "$@"; }
commit() { git_ commit -q --allow-empty -m "$1"; }

# check <what> <expected output, or "refused"> <ref>
check() {
  local what="$1" expected="$2" ref="$3" got
  got="$(GITHUB_REF="$ref" bash "$here/build-version.sh" 2>/dev/null)" || got=refused
  if [ "$got" = "$expected" ]; then echo "ok: $what"; else echo "FAILED: $what: expected $expected, got $got"; failed=1; fi
}

git_ init -q "$work/repo"
cd "$work/repo"
commit first
check "a repository without a release tag is refused" refused refs/heads/main
git_ tag v1.1.1
commit second
git_ tag v1.2.0
check "a release tag gives its own number" 1.2.0 refs/tags/v1.2.0
check "main on the release's own commit" 1.2.0.0 refs/heads/main
commit third
commit fourth
check "main counts the commits after the last release" 1.2.0.2 refs/heads/main
check "a pull request gets a number the same way" 1.2.0.2 refs/pull/7/merge
git_ tag v1.3.0-rc.1
git_ tag vnext
check "a tag that is no release does not count" 1.2.0.2 refs/heads/main
commit fifth
git_ tag v1.2.1
commit sixth
check "the next release starts the count again" 1.2.1.1 refs/heads/main
git_ clone -q --depth 1 "file://$work/repo" "$work/shallow" 2>/dev/null
cd "$work/shallow"
check "a checkout without the history is refused" refused refs/heads/main

# The workflow must use the script and fetch what it needs.
workflow="$here/../../.github/workflows/build.yml"
if grep -q 'deploy/release/build-version.sh' "$workflow" && grep -q 'fetch-depth: 0' "$workflow" && ! grep -q '"0\.0\.0"' "$workflow"; then
  echo "ok: the build workflow takes its number from build-version.sh"
else
  echo "FAILED: the build workflow does not take its number from build-version.sh"; failed=1
fi
exit "$failed"
