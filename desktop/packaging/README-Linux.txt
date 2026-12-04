Matchbox Dashboard for Linux
============================

Turns an Amazon Fire tablet (or other Android tablet) into an info display for this PC:
CPU, memory, GPU, disk and network meters, a clock, weather, scores, headlines and more.

Install (per user, no root needed):
    ./install.sh
This copies the program to ~/.local/bin, adds it to your app menu and starts it.
Or just run ./MatchboxDashboard from anywhere.

The manager opens in your browser on first start (http://localhost:8787/manager/).
The tray icon needs a desktop with StatusNotifier/AppIndicator support: KDE, Cinnamon, XFCE,
Budgie and most others have it; on GNOME install the "AppIndicator and KStatusNotifierItem
Support" extension. Without a tray, use the manager in your browser.

USB tablets need adb:  sudo apt install adb   (Fedora: sudo dnf install android-tools)
On the Fire tablet, turn on Developer options › USB debugging, plug it in and tap "Allow".
If adb can't see the tablet, add a udev rule for it (most distros' android-udev-rules package).

Optional extras it uses if present: avahi-publish-service (Wi-Fi discovery), gsettings
(dark mode, wallpaper colors), loginctl/gdbus/systemd-inhibit (sleep and lock notices),
nvidia-smi (NVIDIA GPU load).

Settings are kept in ~/.config/Plinth.
https://github.com/taxfraud311/matchbox-dashboard
