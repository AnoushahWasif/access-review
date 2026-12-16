#!/usr/bin/env bash
# Local secrets for the Compose stack only, in .certs/ (gitignored, never in an image):
# - a self-signed certificate for https://localhost:8443. The app's cookies are Secure and __Host- prefixed, and
#   anti-forgery refuses plain HTTP, so even a local run needs TLS;
# - the second-factor key that seals TOTP keys and hashes recovery codes (#29).
set -euo pipefail
cd "$(dirname "$0")/.."
mkdir -p .certs
if [[ -f .certs/localhost.crt && "${1:-}" != "--force" ]]; then
  echo ".certs/localhost.crt exists; pass --force to make a new one."
else
  # MSYS_NO_PATHCONV: Git Bash on Windows would otherwise turn "/CN=..." into a file path.
  MSYS_NO_PATHCONV=1 openssl req -x509 -newkey rsa:2048 -sha256 -days 90 -nodes \
    -keyout .certs/localhost.key -out .certs/localhost.crt \
    -subj "/CN=localhost" -addext "subjectAltName=DNS:localhost,IP:127.0.0.1"
  echo "Wrote .certs/localhost.crt and .certs/localhost.key (valid 90 days)."
fi
# Never replaced, not even with --force: a new key makes every enrolled authenticator unreadable.
if [[ ! -f .certs/second-factor.key ]]; then
  openssl rand -base64 32 > .certs/second-factor.key
  echo "Wrote .certs/second-factor.key."
fi
# Readable by the container's non-root user. These are throwaway secrets for localhost only.
chmod 644 .certs/localhost.key .certs/localhost.crt .certs/second-factor.key
