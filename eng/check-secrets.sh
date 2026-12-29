#!/usr/bin/env bash
# Fails if a tracked file is, or contains, a real Google OAuth client or refresh token.
set -euo pipefail
bad=0
if git ls-files | grep -E '(^|/)(client_secret[^/]*\.json|[^/]*\.apps\.googleusercontent\.com\.json|accounts/[^/]*\.bin)$'; then
  bad=1
fi
if git grep -InE 'GOCSPX-[A-Za-z0-9_-]{20,}|[0-9]{8,}-[a-z0-9]{32}\.apps\.googleusercontent\.com|1//[A-Za-z0-9_-]{40,}'; then
  bad=1
fi
if [ "$bad" -ne 0 ]; then
  echo "A Google client file or token is committed (see above). Remove it and revoke it." >&2
  exit 1
fi
echo "No Google client files or tokens found."
