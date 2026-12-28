#!/bin/zsh
# Pulls the latest code, builds the Mac app from clean, and puts it in /Applications, replacing the copy there.
# Usage, from anywhere in the checkout:  build/mac-update.sh [--no-pull] [--open]
#
# Clean because a stale obj folder can leave a native library whose signature no longer matches, and macOS then kills
# the app at launch ("Code Signature Invalid"). The old app is removed before the new one is copied in, never
# overwritten in place, for the same reason: macOS keeps the signature of a file it has already loaded.
set -euo pipefail

pull=true
launch=false
for arg in "$@"; do
  case $arg in
    --no-pull) pull=false ;;
    --open) launch=true ;;
    *) print -u2 "Unknown option: $arg (use --no-pull or --open)"; exit 2 ;;
  esac
done

repo=$(git -C "${0:A:h}" rev-parse --show-toplevel)
project=$repo/src/Bibliotaph.Mac
built=$project/bin/Release/net11.0-macos/osx-arm64/Bibliotaph.app
target=/Applications/Bibliotaph.app

cd "$repo"
if $pull; then
  print "Pulling $(git branch --show-current)…"
  git pull --ff-only
fi

print "Building from clean…"
rm -rf "$project/bin" "$project/obj"
dotnet build "$project" -c Release -nologo -v minimal

print "Checking the signature…"
codesign --verify --deep --strict "$built"

if pgrep -xq Bibliotaph; then
  print "Quitting Bibliotaph…"
  osascript -e 'quit app "Bibliotaph"'
  for _ in {1..30}; do pgrep -xq Bibliotaph || break; sleep 1; done
  if pgrep -xq Bibliotaph; then
    print -u2 "Bibliotaph is still running; quit it and run this again."
    exit 1
  fi
fi

print "Installing to $target…"
rm -rf "$target"
ditto "$built" "$target"

version=$(/usr/libexec/PlistBuddy -c 'Print :CFBundleShortVersionString' "$target/Contents/Info.plist")
print "Installed Bibliotaph $version ($(git rev-parse --short HEAD))."
if $launch; then open "$target"; fi
