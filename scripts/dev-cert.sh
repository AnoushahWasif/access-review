#!/usr/bin/env bash
# A self-signed certificate for https://localhost:8443, for the Compose stack only.
# The app's cookies are Secure and __Host- prefixed, and anti-forgery refuses plain HTTP, so even
# a local run needs TLS. The files land in .certs/, which is gitignored and never in an image.
set -euo pipefail
cd "$(dirname "$0")/.."
mkdir -p .certs
if [[ -f .certs/localhost.crt && "${1:-}" != "--force" ]]; then
  echo ".certs/localhost.crt exists; pass --force to make a new one."
  exit 0
fi
# MSYS_NO_PATHCONV: Git Bash on Windows would otherwise turn "/CN=..." into a file path.
MSYS_NO_PATHCONV=1 openssl req -x509 -newkey rsa:2048 -sha256 -days 90 -nodes \
  -keyout .certs/localhost.key -out .certs/localhost.crt \
  -subj "/CN=localhost" -addext "subjectAltName=DNS:localhost,IP:127.0.0.1"
# Readable by the container's non-root user. It's a throwaway key for localhost only.
chmod 644 .certs/localhost.key .certs/localhost.crt
echo "Wrote .certs/localhost.crt and .certs/localhost.key (valid 90 days)."
