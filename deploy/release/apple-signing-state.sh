#!/usr/bin/env bash
# Prints how this build treats macOS signing, from the APPLE_* secrets in the environment (CB-1567, CB-2360):
#   signed    all required secrets are set: sign, notarize and verify
#   unsigned  none is set (or, outside a release tag, only some): build unsigned macOS zips
# A release tag (refs/tags/v*) with only some of them set fails: signing was meant to happen, so nothing is published.
set -euo pipefail

required=(APPLE_CERTIFICATE APPLE_CERTIFICATE_PASSWORD APPLE_ID APPLE_APP_SPECIFIC_PASSWORD APPLE_TEAM_ID)
missing=()
for name in "${required[@]}"; do
  if [ -z "${!name:-}" ]; then missing+=("$name"); fi
done

if [ "${#missing[@]}" -eq 0 ]; then
  echo signed
  exit 0
fi

if [ "${#missing[@]}" -lt "${#required[@]}" ] && [[ "${GITHUB_REF:-}" == refs/tags/v* ]]; then
  echo "::error::Apple signing is only partly configured in this repository, missing: ${missing[*]}. Set them all to publish a signed release, or remove them all to publish unsigned macOS zips." >&2
  exit 1
fi

echo "::notice::Apple signing secrets are not configured: the macOS zips in this build are unsigned." >&2
echo unsigned
