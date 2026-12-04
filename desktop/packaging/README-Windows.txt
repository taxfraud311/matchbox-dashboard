Matchbox Dashboard for Windows
==============================

Turns an Amazon Fire tablet (or other Android tablet) into an info display for this PC:
CPU, memory, GPU, disk and network meters, a clock, weather, scores, headlines and more.

1. Move MatchboxDashboard.exe somewhere permanent (for example a folder in Documents).
2. Double-click it. Windows SmartScreen may say "Windows protected your PC" because the
   program isn't signed: click "More info", then "Run anyway".
3. Allow it through Windows Firewall if you want tablets on Wi-Fi to connect
   (USB-only use doesn't need this).
4. The manager opens in your browser, and a flame icon appears in the system tray
   (look under the ^ arrow). Right-click the icon for the menu.

USB tablets need adb (Android SDK Platform-Tools):
    winget install Google.PlatformTools
then restart Matchbox Dashboard. On the Fire tablet, turn on Developer options › USB debugging,
plug it in and tap "Allow". Then choose "Install App on Tablet (USB)" from the tray menu.

Settings are kept in %APPDATA%\Plinth. Updates install from the tray menu (Check for Updates).
https://github.com/taxfraud311/matchbox-dashboard
