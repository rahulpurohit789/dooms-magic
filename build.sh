#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
# A Mac with only the Command Line Tools has no SwiftUI macro plugin, which the macOS 27 SDK needs.
# Build there against the newest older SDK those tools ship. An SDKROOT set by hand always wins.
dev=$(xcode-select -p 2>/dev/null || true)
if [ -z "${SDKROOT:-}" ] && [ "$dev" = /Library/Developer/CommandLineTools ] \
   && [ -z "$(find "$dev" -name 'libSwiftUIMacros*' -print -quit 2>/dev/null)" ]; then
  default=$(xcrun --show-sdk-version 2>/dev/null || echo 0)
  if [ "${default%%.*}" -ge 27 ] 2>/dev/null; then
    older=$(ls -d "$dev"/SDKs/MacOSX[0-9]*.sdk 2>/dev/null \
      | awk -F'MacOSX|[.]sdk' '{ split($2, v, "."); if (v[1] < 27) print v[1] * 1000 + v[2], $0 }' \
      | sort -n | tail -1 | cut -d' ' -f2- || true)
    if [ -z "$older" ]; then
      echo "The Command Line Tools on this Mac cannot build SwiftUI with their macOS $default SDK. Install Xcode, or set SDKROOT to a macOS 26 SDK." >&2
      exit 1
    fi
    export SDKROOT="$older"
    echo "Building with $older: the Command Line Tools have no SwiftUI macro plugin for the macOS $default SDK."
  fi
fi
swift build -c release
bin=$(swift build -c release --show-bin-path)
app="dist/Doom's Magic.app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
# A copy that is still running keeps the file it was started from.
rm -f "$app/Contents/MacOS/DoomsMagic"
cp "$bin/DoomsMagic" "$app/Contents/MacOS/"
cp DoomsMagic.plist "$app/Contents/Info.plist"
cp DoomsMagic.icns "$app/Contents/Resources/"
# macOS ties Screen Recording and Accessibility to the app's signature. An ad hoc signature changes with every
# build, so each build is asked for them again. A development certificate keeps them. The same one is picked each
# time, and SIGN_IDENTITY, or SIGN_IDENTITY=- for ad hoc, always wins. Its owner's name is not printed.
identity=${SIGN_IDENTITY:-}
if [ -z "$identity" ]; then
  identity=$(security find-identity -v -p codesigning 2>/dev/null \
    | awk '/"Apple Development: / { print $2 }' | sort | head -1 || true)
  if [ -n "$identity" ]; then
    echo "Signing with this Mac's Apple Development certificate, so macOS keeps the app's permissions between builds."
  else
    identity=-
    echo "Signing ad hoc: macOS will ask for the app's permissions again after each build."
  fi
fi
codesign --force --sign "$identity" "$app"
codesign --verify --strict "$app"
ditto -c -k --keepParent "$app" dist/DoomsMagic-Mac.zip
