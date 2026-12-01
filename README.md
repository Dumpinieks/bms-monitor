# BmsMonitor

Reads a Bluetooth LE "Smart BMS" and shows a desktop notification when the battery's state of
charge drops to a threshold (default 25%). Runs on Windows (WinRT Bluetooth), Linux (BlueZ) and
macOS (CoreBluetooth).

| Project            | Platform      | What it is                                                              |
|--------------------|---------------|-------------------------------------------------------------------------|
| `BmsWidget`        | Windows       | Tray icon + taskbar panel: SOC %, power (W), estimated time left; low-battery alerts |
| `plasmoid`         | Linux / KDE   | Plasma 6 panel widget showing the same, as a native plasmoid            |
| `BmsMenuBar`       | macOS         | Menu bar item showing the same, with details in its menu                |
| `BmsMonitor`       | Windows/Linux/macOS | Console tool: `scan`, `probe`, `status`, `monitor`                |
| `BmsMonitor.Core`  | Windows/Linux/macOS | BLE discovery, BMS protocols, polling, runtime estimate           |

`BmsWidget` is WinForms plus Win32 taskbar interop and stays Windows-only. On Linux the equivalent is
the [Plasma widget](#plasma-widget-kde); see [Linux](#linux) for build and run commands. On macOS
it is a [menu bar item](#menu-bar-app); see [macOS](#macos).

## Deploy

```powershell
.\deploy.ps1              # build Release, install to %LOCALAPPDATA%\Programs\BmsWidget, register logon task, (re)start
.\deploy.ps1 -Share       # ... and share readings on the LAN (adds firewall rules, one UAC prompt)
.\deploy.ps1 -Peers       # ... and borrow readings from a sharing machine when the BMS is busy
.\deploy.ps1 -Share:$false  # stop sharing, remove the firewall rules
.\deploy.ps1 -Uninstall   # stop, remove the task, firewall rules and installed files (settings/log are kept)
```

Re-run `deploy.ps1` after changing the code: it stops the running widget cleanly (so the Bluetooth
connection is released), republishes, and starts it again. The scheduled task (`BmsWidget`) runs at
logon as the current user, without admin rights, keeps running on battery power, and is restarted up to
3 times if it crashes.

`-Share` / `-Peers` write `Share` / `UsePeers` into the widget's `settings.json`; leaving a switch out
keeps whatever is set there. Sharing needs inbound TCP 17645 (`-SharePort`) and UDP 17646, so the script
adds Windows Firewall rules (group `BmsWidget`) limited to the installed `BmsWidget.exe`, to
`-ShareRemoteAddress` (default `LocalSubnet`) and to Private/Domain networks (`-ShareProfile`) — the
endpoint is unauthenticated, so it stays closed on Public networks such as café Wi-Fi. Only changing the
rules needs elevation; borrowing (`-Peers`) needs no inbound rule.

On Linux, `./deploy.sh --share [port]` and `./deploy.sh --peers` pass the same options to the service;
open the ports in your firewall yourself (see [Sharing readings](#sharing-readings-over-the-local-network)).

## Taskbar widget

```powershell
dotnet run --project BmsWidget        # or: dotnet publish BmsWidget -c Release -o C:\Tools\BmsWidget
```

- **Taskbar panel** (Windows 11 has no taskbar widget API, so it's an always-on-top window laid over
  the taskbar): `69% 197 W` / `4h 26m left`. On a vertical (left/right) taskbar it switches to three compact lines,
  `69%` / `197W` / `4h26m`, placed above the tray. It follows the taskbar when it is moved or resized.
  Drag it along the taskbar to move it; right-click for the menu.
  It hides itself while a full-screen app or presentation is running.
- **Tray icon**: the SOC number, green > 50%, amber > threshold, red at/below threshold, grey when offline.
  Windows puts new tray icons in the overflow (^); drag it onto the taskbar to keep it visible.
  Left-click toggles the panel; the right-click menu shows full details and has *Start with Windows*.
- **Power** is shown as consumption (`197 W`), or `+50 W` while charging.
- **Time left** = remaining Ah reported by the BMS / current averaged over the last 5 minutes
  (time to full while charging). If the BMS doesn't report capacity, it is extrapolated from the SOC trend.

Settings live in `%LOCALAPPDATA%\BmsWidget\settings.json` (tray menu → *Open settings file*, then restart
the widget): `Address`, `Name`, `Threshold`, `Hysteresis`, `IntervalSeconds` (default 5),
`EstimateWindowMinutes`, `OfflineAlertMinutes`, `ShowPanel`. `LastAddress` is filled in automatically with the BMS the widget found:
from then on it only connects to that one (so a neighbour's BMS is never picked up while yours is out of range);
use tray menu → *Search for a different BMS* to search again. A log is written to `log.txt` in the same folder.

The BMS accepts one connection at a time: the widget, the console `monitor`, and the phone app exclude each other.

## Console tool

Works on all three platforms; the examples below use PowerShell, see [Linux](#linux) and
[macOS](#macos) for bash.

Supported protocols (auto-detected from GATT services):

| Vendor / app                                    | Service | Notify | Write | Typical name      |
|-------------------------------------------------|---------|--------|-------|-------------------|
| Daly ("SMART BMS")                              | FFF0    | FFF1   | FFF2  | `DL-xxxxxxxxxxxx` |
| JBD / Jiabaida / Xiaoxiang ("Smart BMS", xiaoxiang) | FF00    | FF01   | FF02  | `xiaoxiang`, `SP..S...` |

## Usage

```powershell
dotnet run --project BmsMonitor -- monitor --threshold 25 --interval 60   # finds the BMS automatically
dotnet run --project BmsMonitor -- status                                 # one reading
dotnet run --project BmsMonitor -- probe                                  # diagnostics: GATT dump + raw traffic
dotnet run --project BmsMonitor -- scan                                   # list nearby BLE devices
dotnet run --project BmsMonitor -- test-notify                            # check Windows notifications work
dotnet run --project BmsMonitor -- set-soc 100 --password 123456          # tell the BMS it is full (Daly)
```

Without `--address`, the BMS is found automatically: devices advertising a BMS-style name
(`DL-…`, `xiaoxiang…`, `JBD…`) are tried first, then paired devices with such names (a connected BMS
stops advertising), then devices that only advertise the FF00/FFF0 service. Each candidate is connected
and must answer a status request before it is accepted, since those service UUIDs are also used by
unrelated gadgets. In `monitor` mode the search repeats on every cycle until the BMS is found.
Use `--address AA:BB:CC:DD:EE:FF` or `--name <text>` to pin a specific device.

Close the phone app first: most BMS boards accept only one BLE connection at a time.

`set-soc [pct]` resets the charge level the BMS reports (default 100%), for when its count has
drifted: do it after a full charge. It reads the BMS back to check the value took. Daly boards only;
`--password` defaults to the factory `123456`. As in the Daly app, the password is checked against
the code stored in the BMS, which newer (`DL-…`) modules report; older ones have none to check, and
take the change regardless.

The alert fires once when SOC <= threshold and re-arms after SOC rises to threshold + hysteresis
(default 5%). `--offline-alert <minutes>` also notifies when the BMS stops responding.

To run it in the background at logon, publish it and create a scheduled task:

```powershell
dotnet publish BmsMonitor -c Release -o C:\Tools\BmsMonitor
schtasks /Create /TN BmsMonitor /SC ONLOGON /RL LIMITED /TR "C:\Tools\BmsMonitor\BmsMonitor.exe monitor"
```

## Linux

Needs BlueZ with `bluetoothd` running (`systemctl status bluetooth`) and a powered adapter; the app
talks to it over the D-Bus system bus. No root required, and the BMS does not need to be paired.

```bash
dotnet build BmsMonitor.Linux.slnx            # BmsWidget is Windows-only, hence a separate solution
dotnet run --project BmsMonitor -- scan
dotnet run --project BmsMonitor -- status
dotnet run --project BmsMonitor -- monitor -t 25 -i 60
```

Notifications go to the `org.freedesktop.Notifications` D-Bus service, so a desktop session has to be
running; they are sent with critical urgency so they stay up until dismissed, like the Windows toast.

Unlike Windows, BlueZ has no "connect by address": it only exposes a device it currently knows about
and discards unpaired ones again seconds after a scan ends. The Linux backend therefore keeps
discovery running across the connect, which is why connecting can take a few seconds longer than on
Windows, and why a BMS that advertises only intermittently may need a retry.

The Windows projects can be compiled (not run) from Linux with the Windows reference packs:

```bash
dotnet build BmsMonitor.slnx -p:EnableWindowsTargeting=true
```

## macOS

Uses CoreBluetooth; nothing beyond the .NET 10 SDK is needed (no Xcode). Linux and macOS share one
`net10.0` build, which picks its Bluetooth stack at run time.

```bash
dotnet build BmsMonitor.macOS.slnx            # Core, console tool and menu bar app
dotnet run --project BmsMonitor -- scan
dotnet run --project BmsMonitor -- status
dotnet run --project BmsMonitor -- monitor -t 25 -i 60
```

- **Bluetooth permission.** The first run makes macOS ask to allow Bluetooth for the app you started
  BmsMonitor from (Terminal, iTerm, your IDE). If it was denied, enable that app under System
  Settings > Privacy & Security > Bluetooth.
- **Addresses are not MAC addresses.** macOS never reveals a device's real address, only an ID it
  assigns per Mac. `scan` shows the first 48 bits of that ID in address form; it is stable on this
  Mac and works with `--address`, but it differs from the address the same BMS has on Windows, Linux,
  the phone app, or another Mac.
- **Notifications** go through `osascript`, so Notification Centre lists them under Script Editor.
  They are banners that fade after a few seconds; to keep the low-battery alert on screen until
  dismissed, set Script Editor's style to *Alerts* in System Settings > Notifications.

### Menu bar app

```bash
./deploy-macos.sh                 # build "BMS Monitor.app", install to ~/Applications, start at login
./deploy-macos.sh --share         # ... and share readings on the LAN (also --peers, -t, -i, -a; see --help)
./deploy-macos.sh --uninstall     # stop it, remove the app and its LaunchAgent (settings/log are kept)
```

The menu bar shows the battery as an icon plus `61% 34W 23h45m` (charge, power drawn — `+50W` while
charging — and time left, `▲` meaning time to full). It turns red at or below the alert threshold
and grey when the reading is stale. Click it for voltage, current, capacity, cycles, temperatures
and the BMS address, and for *Set Charge to 100%…*, *Search for a Different BMS*, *Reload Settings*,
*Open Settings File* and *Open Log*.

*Set Charge to 100%…* is `set-soc 100` (see [Usage](#usage)) after a confirmation. It uses the
`Password` setting (default `123456`); if the BMS has a different one, the app asks for it and
saves the one that works.

- **The first start asks for Bluetooth access** — click *Allow*. The app is signed ad hoc, so macOS
  may ask again after each `deploy-macos.sh`.
- Settings live in `~/Library/Application Support/BmsMonitor/settings.json`, with the same keys as
  the Windows widget (`Address`, `Threshold`, `IntervalSeconds`, `Share`, `UsePeers`, ...), plus
  `ShowIcon`, `ShowPower` and `ShowTimeLeft` to shorten the item on a crowded (notched) menu bar.
  Edit the file, then use *Reload Settings*. `LastAddress` is filled in automatically.
- The log is `~/Library/Logs/BmsMonitor/log.txt` (*Open Log* shows it in Console).
- A LaunchAgent (`org.dumpinieks.bmsmonitor`) starts it at login and restarts it if it crashes;
  *Quit* stays quit until the next login, or open *BMS Monitor* from ~/Applications.
- It holds the BMS's single Bluetooth connection, like the Windows widget: quit it before using the
  console `status`/`probe` commands or the phone app.

## Plasma widget (KDE)

A native Plasma 6 plasmoid showing `59% 66 W` / `11h 30m left` in the panel, coloured by the
current colour scheme (green / amber / red, grey when offline). Click it for a popup with voltage,
current, remaining capacity, temperatures, cycles and the BMS address.

```bash
./deploy.sh -a AA:BB:CC:DD:EE:FF     # publish, install the widget, run the poller as a user service
./deploy.sh --uninstall              # remove all three again
```

Then right-click the panel → **Add Widgets** → **Bluetooth BMS**.

The widget never speaks Bluetooth: the BMS accepts a single BLE connection, so one long-lived poller
owns it and publishes a JSON snapshot that the widget reads.

```
BmsMonitor monitor --status-file   ->   $XDG_RUNTIME_DIR/bms-monitor/status.json   ->   plasmoid
```

That means **the widget shows "no readings" until the backend runs**, and that the console
`status`/`probe` commands cannot be used while it does — stop the service first:

```bash
systemctl --user stop bms-monitor      # free the BMS for the console tool
journalctl --user -u bms-monitor -f    # what the poller is doing
```

To run the two halves by hand instead of via systemd:

```bash
dotnet run --project BmsMonitor -- monitor --status-file   # backend
kpackagetool6 --type Plasma/Applet --install plasmoid      # widget, once
```

The status file path and refresh interval are configurable in the widget's settings, so the backend
can publish somewhere else (or on another machine via a shared path).

## Sharing readings over the local network

Most BMS boards accept **one** Bluetooth connection, so a second machine (or the phone app) is
simply locked out. Instead of showing "offline", an instance can borrow readings from another
instance that does have the link:

```bash
# On the machine that reaches the BMS:
BmsMonitor monitor --status-file --share

# On every other machine:
BmsMonitor monitor --status-file --peers

BmsMonitor peers              # list instances sharing on this network
```

The Windows widget does the same through `%LOCALAPPDATA%\BmsWidget\settings.json` (tray menu →
*Open settings file*, then restart it): `Share`, `SharePort`, `UsePeers`. Both are off by default.
A widget with `UsePeers` keeps showing the battery when something else has taken the Bluetooth
connection, and marks the reading `via <name>` in its tray tooltip and details. One instance can be
both at once — it will not discover itself.

`--peers` only kicks in when the local Bluetooth read fails, so a machine in range always prefers
its own link. Borrowed readings are labelled with the instance they came from — the widget shows
`via <name>`, and the status file carries `"source"` plus the sharing machine's `address` and
`protocol`. A peer never passes on a reading it borrowed itself, so data is always one hop from the
battery, and anything older than 5 minutes is ignored rather than displayed as current.

Discovery is a UDP broadcast on **17646**; the reading is then fetched over TCP **17645** with a
plain `GET /status`. Both ports must be open between the machines. On NixOS:

```nix
networking.firewall.allowedUDPPorts = [ 17646 ];
networking.firewall.allowedTCPPorts = [ 17645 ];
```

The server is unauthenticated and answers anyone who asks, exposing the battery's charge, voltage,
current and the BMS's Bluetooth address. On a laptop that joins networks you do not control, prefer
restricting the ports to your own subnet over opening them outright:

```nix
networking.firewall.extraCommands = ''
  iptables -A nixos-fw -s 192.168.0.0/24 -p udp --dport 17646 -j nixos-fw-accept
  iptables -A nixos-fw -s 192.168.0.0/24 -p tcp --dport 17645 -j nixos-fw-accept
'';
```

Discovery relies on broadcast, so it does not traverse a VPN or a routed subnet: peers have to share
a broadcast domain.

## If your BMS isn't recognized

Capture what the Android app sends:

1. On the phone: Developer options -> enable **Bluetooth HCI snoop log**, toggle Bluetooth off/on.
2. Open the Smart BMS app, connect, wait for the SOC to show, close the app.
3. `adb bugreport bug.zip`, then open `FS/data/misc/bluetooth/logs/btsnoop_hci.log` in Wireshark,
   filter `btatt`, and look at the Write Requests/Commands and the Handle Value Notifications that follow.
4. Add a new `IBmsProtocol` implementation in `Protocols/` and register it in `BmsProtocols.CreateAll()`.
