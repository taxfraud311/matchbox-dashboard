#!/bin/zsh
# Builds Matchbox Dashboard for Windows and Linux (self-contained, single-file programs) into ./build/desktop
#   ./scripts/build-desktop.sh                 Windows x64 + arm64, Linux x64 + arm64
#   ./scripts/build-desktop.sh win-x64         just one runtime
#   ./scripts/build-desktop.sh osx-arm64       a local test build of the same code on this Mac
# Needs the .NET SDK (10 or later). Expects build/MatchboxDashboard.apk from scripts/build.sh.
set -euo pipefail
ROOT="${0:A:h:h}"
OUT="$ROOT/build/desktop"
CACHE="$HOME/Library/Caches/Plinth/desktop"
VERSION=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$ROOT/desktop/MatchboxDashboard.csproj")
TABLET_VERSION=$(sed -n "s/.*versionName '\\(.*\\)'.*/\\1/p" "$ROOT/android/app/build.gradle")
RIDS=("$@"); (( ${#RIDS} )) || RIDS=(win-x64 win-arm64 linux-x64 linux-arm64)
[[ -f "$ROOT/build/MatchboxDashboard.apk" ]] || { echo "✗ build/MatchboxDashboard.apk missing — run scripts/build.sh first"; exit 1; }

# /Volumes/SSD is exFAT: build from a clean mirror without macOS ._ files.
mkdir -p "$CACHE" "$OUT"
rsync -a --delete --exclude '._*' --exclude 'bin' --exclude 'obj' --exclude 'bundle' "$ROOT/desktop/" "$CACHE/src/"
rm -rf "$CACHE/src/bundle"; mkdir -p "$CACHE/src/bundle"
rsync -a --exclude '._*' "$ROOT/web/" "$CACHE/src/bundle/web/"
cp "$ROOT/build/MatchboxDashboard.apk" "$CACHE/src/bundle/MatchboxDashboard.apk"
print -n "$TABLET_VERSION" > "$CACHE/src/bundle/tablet-version.txt"

for RID in $RIDS; do
  echo "▸ Building $RID…"
  PUB="$CACHE/publish/$RID"
  rm -rf "$PUB"
  ( cd "$CACHE/src" && dotnet publish -c Release -r "$RID" -o "$PUB" -p:Version="$VERSION" > "$CACHE/build-$RID.log" 2>&1 ) \
    || { grep -E "error" "$CACHE/build-$RID.log" | sort -u | head -20; echo "✗ build failed (log: $CACHE/build-$RID.log)"; exit 1; }
  case $RID in
    win-*)
      ARCH=${RID#win-}; NAME="Matchbox-Dashboard-$VERSION-Windows-$ARCH"
      STAGE="$CACHE/stage/$NAME"; rm -rf "$STAGE"; mkdir -p "$STAGE"
      cp "$PUB/MatchboxDashboard.exe" "$STAGE/"
      cp "$ROOT/desktop/packaging/README-Windows.txt" "$STAGE/README.txt"
      rm -f "$OUT/$NAME.zip"; ( cd "$CACHE/stage" && zip -qr -X "$OUT/$NAME.zip" "$NAME" )
      echo "✓ $OUT/$NAME.zip";;
    linux-*)
      ARCH=${RID#linux-}; NAME="Matchbox-Dashboard-$VERSION-Linux-$ARCH"
      STAGE="$CACHE/stage/$NAME"; rm -rf "$STAGE"; mkdir -p "$STAGE"
      cp "$PUB/MatchboxDashboard" "$STAGE/"; chmod 755 "$STAGE/MatchboxDashboard"
      cp "$ROOT/desktop/packaging/README-Linux.txt" "$STAGE/README.txt"
      cp "$ROOT/desktop/packaging/install.sh" "$STAGE/install.sh"; chmod 755 "$STAGE/install.sh"
      cp "$ROOT/desktop/assets/icon.png" "$STAGE/matchbox-dashboard.png"; chmod 644 "$STAGE/README.txt" "$STAGE/matchbox-dashboard.png"
      rm -f "$OUT/$NAME.tar.gz"; ( cd "$CACHE/stage" && COPYFILE_DISABLE=1 tar --no-xattrs -czf "$OUT/$NAME.tar.gz" "$NAME" )
      echo "✓ $OUT/$NAME.tar.gz";;
    *)
      echo "✓ $PUB/MatchboxDashboard";;
  esac
done
