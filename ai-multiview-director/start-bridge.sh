#!/usr/bin/env bash
# Starts the bridge: finds the headset, serves the dashboard, opens it when the game starts. Leave this window open.
# (Unity starts the bridge by itself when the project is open, so you only need this without Unity.)
cd "$(dirname "$0")/bridge" || exit 1
command -v node >/dev/null || { echo "Node.js is not installed. Get the LTS version from https://nodejs.org"; exit 1; }
[ -f .env ] || cp .env.example .env
exec node server.js
