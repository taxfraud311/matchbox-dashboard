#!/bin/sh
# Installs Matchbox Dashboard for the current user: ~/.local/bin, an app menu entry and an icon.
set -e
cd "$(dirname "$0")"
BIN="$HOME/.local/bin"; APPS="${XDG_DATA_HOME:-$HOME/.local/share}/applications"; ICONS="${XDG_DATA_HOME:-$HOME/.local/share}/icons/hicolor/256x256/apps"
mkdir -p "$BIN" "$APPS" "$ICONS"
pkill -x MatchboxDashboar 2>/dev/null || true
cp MatchboxDashboard "$BIN/MatchboxDashboard"; chmod 755 "$BIN/MatchboxDashboard"
cp matchbox-dashboard.png "$ICONS/matchbox-dashboard.png"
cat > "$APPS/matchbox-dashboard.desktop" <<DESKTOP
[Desktop Entry]
Type=Application
Name=Matchbox Dashboard
Comment=Serves the info display to your tablet
Exec="$BIN/MatchboxDashboard" --open-manager
Icon=matchbox-dashboard
Terminal=false
Categories=Utility;System;Monitor;
DESKTOP
echo "Installed to $BIN/MatchboxDashboard"
nohup "$BIN/MatchboxDashboard" >/dev/null 2>&1 &
