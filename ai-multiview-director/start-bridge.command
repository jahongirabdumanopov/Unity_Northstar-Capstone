#!/usr/bin/env bash
# macOS: double-click this file in Finder to start the bridge (same as start-bridge.sh).
# The first time, macOS may ask: right-click > Open.
cd "$(dirname "$0")/bridge" || exit 1
export PATH="/opt/homebrew/bin:/usr/local/bin:$PATH"
command -v node >/dev/null || { echo "Node.js is not installed. Get the LTS version from https://nodejs.org"; read -r; exit 1; }
[ -f .env ] || cp .env.example .env
exec node server.js
