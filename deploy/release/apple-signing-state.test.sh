#!/usr/bin/env bash
# Checks apple-signing-state.sh: bash deploy/release/apple-signing-state.test.sh
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
tag=refs/tags/v1.2.3
all=(APPLE_CERTIFICATE=c APPLE_CERTIFICATE_PASSWORD=p APPLE_ID=i APPLE_APP_SPECIFIC_PASSWORD=s APPLE_TEAM_ID=t)
failed=0

# check <what> <expected output, or "refused"> <ref> [NAME=value ...]
check() {
  local what="$1" expected="$2" ref="$3" got
  shift 3
  got="$(env -i PATH="$PATH" GITHUB_REF="$ref" "$@" bash "$here/apple-signing-state.sh" 2>/dev/null)" || got=refused
  if [ "$got" = "$expected" ]; then echo "ok: $what"; else echo "FAILED: $what: expected $expected, got $got"; failed=1; fi
}

check "a tag with every secret is signed" signed "$tag" "${all[@]}"
check "a branch with every secret is signed" signed refs/heads/main "${all[@]}"
check "a tag without secrets is unsigned" unsigned "$tag"
check "a pull request without secrets is unsigned" unsigned refs/pull/1/merge
check "empty values count as not set" unsigned "$tag" APPLE_CERTIFICATE= APPLE_ID= APPLE_TEAM_ID=
check "a branch with some secrets is unsigned" unsigned refs/heads/main APPLE_ID=i
for i in "${!all[@]}"; do
  others=("${all[@]}")
  unset "others[$i]"
  check "a tag missing only ${all[$i]%%=*} is refused" refused "$tag" "${others[@]}"
done
exit "$failed"
