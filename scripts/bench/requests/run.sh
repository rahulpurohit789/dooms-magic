#!/bin/bash
# Runs whole requests against real windows: a Chrome with a throwaway profile and a practice messaging app that sends nothing.
# Needs an unlocked screen, and Accessibility and Screen Recording for the terminal. Keep hands off for about a minute.
# usage: scripts/bench/requests/run.sh ["search messaging …"]
set -eu
here=$(cd "$(dirname "$0")" && pwd); cd "$here/../../.."
work=$(mktemp -d "${TMPDIR:-/tmp}/doomsmagic-requests.XXXXXX")
app="$work/Practice Messenger.app"
mkdir -p "$app/Contents/MacOS" "$work/profile"
swiftc -O "$here/PracticeMessenger.swift" -o "$app/Contents/MacOS/PracticeMessenger" 2>/dev/null
plutil -create xml1 "$app/Contents/Info.plist"
for pair in CFBundleIdentifier=com.doomsmagic.practice.messenger CFBundleName="Practice Messenger" CFBundleExecutable=PracticeMessenger CFBundlePackageType=APPL; do
    plutil -insert "${pair%%=*}" -string "${pair#*=}" "$app/Contents/Info.plist"
done
swift build --build-tests >"$work/build.log" 2>&1 || { grep error: "$work/build.log"; exit 1; }
port=$((20000 + RANDOM % 20000))
python3 "$here/steps.py" "$port" & model=$!
trap 'kill $model 2>/dev/null; wait $model 2>/dev/null || true; rm -rf "$work"' EXIT
sleep 0.5
DOOMSMAGIC_LIVE_DIR="$work" DOOMSMAGIC_LIVE_PORT="$port" DOOMSMAGIC_LIVE_KINDS="${1:-}" \
    xcrun xctest -XCTest DoomsMagicTests.LiveRequests "$(ls -d .build/debug/DoomsMagic*.xctest | head -1)" 2>&1 | grep -aE '^RUN|error:|passed \(|failed \(' | sed 's|^/.*/Tests/|Tests/|' | cut -c1-420
