#!/bin/bash
# Runs practice requests in plain words with the model saved in Doom's Magic, which costs what its calls cost.
# Usage: real.sh NEWDIR [names]. EXTRA holds more launch options, such as "--provider openai --endpoint http://... --screen --actions"
# for a model other than the saved one. The model gets the practice apps only; NEWDIR keeps a copy of all it got.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cd "$here/../../.."
work=${1:?Name a new folder for this run}; names=${2:-}
# A run never clears up after another one: it needs a folder that is not there yet.
mkdir "$work"
mkdir "$work/profile"
swift build -c release --scratch-path .build/practice -Xswiftc -DPRACTICE >"$work/build.log" 2>&1 || { grep error: "$work/build.log"; exit 1; }
sign=$(security find-identity -v -p codesigning | awk '/"Apple Development: / { print $2 }' | sort | head -1)
# Always the same place: macOS asks about the screen again for every new copy of an app.
app="$PWD/.build/practice/DoomsMagic Practice.app"
mkdir -p "$app/Contents/MacOS"
cp "$(swift build -c release --scratch-path .build/practice --show-bin-path)/DoomsMagic" "$app/Contents/MacOS/"
cp DoomsMagic.plist "$app/Contents/Info.plist"
codesign --force --sign "$sign" "$app" 2>/dev/null
messenger="$work/Practice Messenger.app"
mkdir -p "$messenger/Contents/MacOS"
swiftc -O "$here/PracticeMessenger.swift" -o "$messenger/Contents/MacOS/PracticeMessenger" 2>/dev/null
plutil -create xml1 "$messenger/Contents/Info.plist"
for pair in CFBundleIdentifier=com.doomsmagic.practice.messenger CFBundleName="Practice Messenger" CFBundleExecutable=PracticeMessenger CFBundlePackageType=APPL; do
    plutil -insert "${pair%%=*}" -string "${pair#*=}" "$messenger/Contents/Info.plist"
done
port=$((20000 + RANDOM % 20000))
python3 "$here/pages.py" "$port" "$work/web.txt" & pages=$!
trap 'kill $pages 2>/dev/null; wait $pages 2>/dev/null || true' EXIT
# shellcheck disable=SC2086
python3 "$here/real.py" cases "$work" "$port" $names
# Through Launch Services, so that macOS counts the permissions as Doom's Magic's and not the terminal's.
# shellcheck disable=SC2086
open -n -W "$app" --args --practice "$work" ${EXTRA:-}
python3 "$here/real.py" check "$work"
