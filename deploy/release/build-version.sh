#!/usr/bin/env bash
# Prints the version of this build (CB-3000), from GITHUB_REF and the release tags in the repository:
#   a release tag v1.2.3   1.2.3
#   any other build        1.2.0.7: the last release before this commit, and how many commits came after it
# The board compares these numbers: 1.2.0.7 is above 1.2.0 and below 1.2.1, so a build of main is never taken for an old
# client. It was 0.0.0 before, and the board locked the agent console as too old. The commit itself is added by the publish
# step. The whole history and the tags must be there (actions/checkout with fetch-depth: 0); without them the build stops.
set -euo pipefail

if [[ "${GITHUB_REF:-}" == refs/tags/v* ]]; then
  echo "${GITHUB_REF#refs/tags/v}"
  exit 0
fi

# Only whole releases (v1.2.3) count, not v1.3.0-rc.1.
if [ "$(git rev-parse --is-shallow-repository)" = "true" ] \
  || ! last="$(git describe --tags --abbrev=0 --match 'v[0-9]*.[0-9]*.[0-9]*' --exclude '*-*' HEAD 2>/dev/null)"; then
  echo "::error::No release tag was found before this commit: check out the whole history with its tags (fetch-depth: 0)." >&2
  exit 1
fi
echo "${last#v}.$(git rev-list --count "$last..HEAD")"
