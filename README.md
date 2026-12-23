# Sonoff Dashboard

![The dashboard with a simulated POWR2](docs/screenshots/dashboard.png)

## Download
All files are on the [releases page](https://github.com/hardbouw/sonoff-dashboard/releases).

- **Windows 10 and 11:** [SonoffDashboard-1.3.1-windows-x64.exe](https://github.com/hardbouw/sonoff-dashboard/releases/download/v1.3.1/SonoffDashboard-1.3.1-windows-x64.exe). One program file with nothing to install. It is not signed, so SmartScreen may warn the first time: choose **More info**, then **Run anyway**. See [Windows](#windows).
- **Mac:** [Sonoff-Dashboard-1.3.1.zip](https://github.com/hardbouw/sonoff-dashboard/releases/download/v1.3.1/Sonoff-Dashboard-1.3.1.zip), or clone this repo. It runs from source with Python 3 and opens in your browser; see [Run on a Mac](#run-on-a-mac).

## What it does
A local dashboard that shows live data from a Sonoff POW R2. It works with either the **stock eWeLink firmware** or **Tasmota**.

**Live readings:** power (W), current (A), voltage (V), apparent power (VA), power factor.
With Tasmota you also get reactive power (var) and the device's own energy counters (today, yesterday and total kWh).

**Tracked by the dashboard:** peak power, peak current, surge current (the biggest jump in current between two readings), min/max voltage, energy used (kWh), and a 15-minute chart.

## Windows

![The Windows app with a simulated POWR2](docs/screenshots/windows.png)

A native app with the same features as the Mac version, without Python, a browser or a local web server. Everything below about finding devices, Tasmota, eWeLink, controls and history applies to it too, except:

- **Settings:** there are no files to edit. The eWeLink **APPID** and **APP SECRET** and the Tasmota password go in *Settings → Connections*. The Redirect URL to register is `http://127.0.0.1:8765/oauth/callback`; the app only listens there while you are signing in.
- **Recording:** closing the window keeps it running in the notification area, so energy is still recorded. Right-click its icon to quit. *Settings → General* changes this, and can start it with Windows.
- **Try it without a device:** *Settings → Devices → Show a simulated device*.
- **Your data** is in `%LOCALAPPDATA%\Sonoff Dashboard`. The sign-in, device keys and passwords are in `secrets.dat`, encrypted for your Windows account. `energy_history.json` and `devices.json` have the same format as on the Mac, so you can copy those over before the first start.
- **Firewall:** it finds devices through Windows' own mDNS service, so it needs no firewall rule.
- **Start options:** `--background` (no window), `--demo`, `--data <folder>`, and `--only 192.168.1.20,192.168.1.21` to look at those addresses instead of scanning the whole network.

To remove it, turn off *Start with Windows*, quit it, and delete the program and that folder.

**Build it yourself:** `windows/build.sh` runs the tests and builds the .exe in Docker, on a Mac or Linux. The protocols, storage and polling are in `windows/Core`, the window in `windows/App`.

## Run on a Mac

```bash
python3 -m venv .venv && .venv/bin/pip install -r requirements.txt   # first time only
.venv/bin/python server.py          # open http://127.0.0.1:8765
.venv/bin/python server.py --demo   # also adds a simulated POWR2
```

## How devices are found (automatic)

1. **mDNS:** stock Sonoff devices announce `_ewelink._tcp` on the LAN. Any that are heard are added.
2. **Network scan:** every 5 minutes, and whenever the computer changes network, the local /24 is scanned.
   - **Port 8081** = stock eWeLink firmware. Hosts that answer but haven't announced themselves appear under *Discovery & devices*.
   - **Port 80** = asked `Status 0`. Anything that answers like Tasmota is added. Tasmota devices are matched by MAC address, so a device that gets a new IP is updated, not duplicated.
3. **eWeLink cloud (optional):** once you've connected your account, every metering device in it is added, along with its name and `devicekey`.

Found devices are saved to `devices.json`. To add one by hand, open *Discovery & devices*:
- **Tasmota:** enter just its IP.
- **Stock eWeLink:** enter its Device ID.

## Tasmota

Once your POWR2 runs Tasmota:

1. In Tasmota's web page, go to Configuration → Module and choose **Sonoff Pow R2 (43)**. Without this it reports no energy readings, and the dashboard will tell you so.
2. That's it. The dashboard finds it on the next scan, or straight away if you click *Scan network*.
   - It polls `http://<ip>/cm?cmnd=Status 8` every 2 seconds. Change this with `tasmota_poll_interval` in `config.json`.
3. If you set a web admin password in Tasmota, put it in `config.json` under `"tasmota": {"user": "admin", "password": "..."}`.

For accurate readings, calibrate it once in the Tasmota console with a known resistive load:

```
PowerSet <watts>
VoltageSet <volts>
CurrentSet <milliamps>
```

## Stock eWeLink firmware: connecting your eWeLink account

Stock firmware encrypts its LAN broadcasts with AES. The key is the device's `devicekey`, which is set when the device is paired and is only available from the eWeLink cloud. Once the dashboard has the key, it decodes local broadcasts directly.

The dashboard also uses the cloud to:
- poll power, voltage and current when no fresh LAN data is arriving;
- send `uiActive` every 50 seconds, which tells the POWR2 to keep pushing real-time readings.

### 1. Create the app at <https://dev.ewelink.cc>

| Field | Value |
|---|---|
| App Name | `POWR2 Dashboard` |
| App Profile | `Personal dashboard that reads power usage from my own Sonoff POWR2 on my home network.` |
| App Type / Role | OAuth2.0 / Standard Role (fixed) |
| Redirect URL | `http://127.0.0.1:8765/oauth/callback` |

### 2. Add the keys

```bash
cp config.example.json config.json
```

Put the app's **APPID** and **APP SECRET** into `config.json`. Keep `redirect_url` exactly the same as the Redirect URL you registered. If you run the dashboard on another port, change both.

### 3. Connect

Restart `server.py` and open the dashboard.
1. Click **Connect eWeLink account**. It's on the device's warning, or under *Discovery & devices*.
2. Sign in on eWeLink's own page.

eWeLink sends you back to the dashboard. The dashboard saves the access tokens in `ewelink_tokens.json` (readable only by you) and refreshes them automatically. Your eWeLink password never goes into this app. *Disconnect* under *Discovery & devices* deletes the tokens.

## Controls, history and settings

- **On/off:** the toggle under each device's name switches its relay.
  - Stock eWeLink devices are switched directly over your network first, with the eWeLink cloud as backup. Tasmota devices use their own HTTP API.
  - Turning a device **off** always asks you to confirm.
- **Lock:** 🔓 Lock disables the toggle for that device, for things that must never be switched off by accident, like a freezer. The lock is saved in `devices.json`.
- **Daily energy history:** the dashboard records each device's kWh per day in `energy_history.json` and keeps 400 days. The *Daily energy* chart shows the last 30 days.
  - Only time while the dashboard is running is counted, so faded bars mark days that weren't fully recorded. Hover a bar to see how many hours were recorded.
  - Stock POWR2s keep their own 100-day history, but eWeLink doesn't give it to developer apps. That's why the dashboard records its own.
- **Settings (⚙︎):** everything is saved in `settings.json` and applies without a restart. Changes preview live while the modal is open; *Cancel* throws them away. *Reset this tab* restores the defaults for the tab you're on.
  - **General:** the page heading and refresh intervals (eWeLink readings, Tasmota readings, how often device names are reloaded, how often the network is scanned).
  - **Layout:**
    - *Side by side*: full panels next to each other.
    - *Stacked*: full panels, full width.
    - *One at a time*: tabs.
    - *Compact*: small summary cards.
    - Plus the number of columns. The layout can also be switched from the dropdown in the header.
  - **Appearance:** light, dark or system theme, font sizes (body, heading, device names, big numbers, tile numbers), and colours for the accent, power, current, voltage, the "on" switch, the daily bars, background, cards and text. *Default* returns a colour to the theme's.
  - **Devices:** for each device, show or hide it, and choose which parts it shows: switch, info line, live values, each stat tile, the Tasmota meter, and both charts. Hidden devices keep recording energy history.

## Notes

- **Surge current:** the POWR2's meter chip (CSE7766) reports averaged values roughly once a second. It does not measure true inrush. "Surge current" here is the largest step-up between consecutive readings.
- **Energy (kWh):** *Since reset* counts from when the dashboard starts, and *Reset peaks* clears it along with the peaks. *Today* comes from the daily history. On Tasmota, the device's Today/Yesterday/Total counters are kept on the device and survive restarts.

## About
Sonoff Dashboard is a free app by Hardus Bouwer. It is not made by or connected to Sonoff or eWeLink.

- **Support my work:** a small gift keeps these apps free. Pay any amount with PayShap (ShapID `0723755590@fnb`), or e-mail for bank details.
- **Get in touch:** [apps@hbit.co.za](mailto:apps@hbit.co.za) · [hbit.co.za](https://hbit.co.za). Questions, ideas or a bug? No sign-up, it goes straight to me.
- **Built with Claude:** designed and directed by Hardus Bouwer; the code was written with Claude Code by Anthropic.
- **More apps:** Free: [Disk Scout](https://github.com/hardbouw/diskscout), [DroidDeck](https://github.com/hardbouw/droiddeck), [Photo Measure](https://github.com/hardbouw/photo-measure), [ImagePrinter](https://github.com/hardbouw/ImagePrinter), [PhotoMark](https://github.com/hardbouw/photomark), [ReaderDeck](https://github.com/hardbouw/readerdeck), [Sonoff Dashboard](https://github.com/hardbouw/sonoff-dashboard), [ScanDeck](https://github.com/hardbouw/scandeck), [CodeDeck](https://github.com/hardbouw/codedeck), [SpeedDeck](https://github.com/hardbouw/speeddeck), [Keyboard Cleaner](https://github.com/hardbouw/keyboard-cleaner), WatchDesk, YoutubeDeck. For businesses: ServiceDeck, Toolify, MailDeck.
- **Need a custom app?** [E-mail me](mailto:apps@hbit.co.za?subject=I%20need%20a%20custom%20app).
- **Changelog:** in the dashboard’s About page (`about-page.json`).

## Licence
[MIT](LICENSE). Third-party software it uses or includes keeps its own licences, listed on the app's About page, with texts in [licenses/](licenses/).

## Author
Hardus Bouwer ([hardbouw](https://github.com/hardbouw)).
