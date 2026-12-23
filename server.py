#!/usr/bin/env python3
"""
Sonoff POWR2 dashboard server (stock eWeLink or Tasmota firmware).

Data sources, used together:
  * Tasmota - flashed devices are found by scanning the subnet's port 80 and polled over HTTP
           (/cm?cmnd=Status 8). No keys or cloud needed.
  * LAN  - auto-discovers devices via mDNS (_ewelink._tcp) and a TCP:8081 subnet scan.
           Stock firmware encrypts LAN payloads (AES-128-CBC, key = MD5(devicekey)).
  * Cloud - optional eWeLink v2 API via an OAuth2.0 app (config.json + "Connect eWeLink"). Supplies each device's devicekey
           (so LAN data can be decrypted), device names, and live power/voltage/current.
           It also sends `uiActive` so the POWR2 keeps pushing real-time readings.
  * Demo - `--demo` adds a simulated POWR2 for trying the UI without hardware.

Run:  .venv/bin/python server.py [--port 8765] [--demo]
"""
import argparse
import asyncio
import base64
import hashlib
import hmac
import ipaddress
import json
import logging
import math
import random
import re
import signal
import socket
import time
from collections import deque
from datetime import date, datetime, timedelta
from pathlib import Path
from urllib.parse import urlencode

from aiohttp import ClientSession, ClientTimeout, web
from Crypto.Cipher import AES
from Crypto.Util.Padding import pad, unpad
from zeroconf import ServiceStateChange
from zeroconf.asyncio import AsyncServiceBrowser, AsyncServiceInfo, AsyncZeroconf

ROOT = Path(__file__).parent
CONFIG_FILE = ROOT / "config.json"
DEVICES_FILE = ROOT / "devices.json"
TOKENS_FILE = ROOT / "ewelink_tokens.json"
SETTINGS_FILE = ROOT / "settings.json"
ENERGY_FILE = ROOT / "energy_history.json"
READINGS_DIR = ROOT / "data" / "readings"   # every raw reading: <device id>/<YYYY-MM>.csv
MDNS_TYPE = "_ewelink._tcp.local."
LAN_PORT = 8081
HISTORY_SECONDS = 15 * 60
# Longest gap between two readings that still counts towards daily kWh (trapezoid over the gap).
# Readings can pause for a couple of minutes between cloud "uiActive" bursts, see Cloud below.
MAX_ENERGY_GAP = 300

log = logging.getLogger("powr2")


# ---------------------------------------------------------------- helpers
def now() -> float:
    return time.time()


def to_float(v):
    try:
        return float(v)
    except (TypeError, ValueError):
        return None


def is_device_id(v) -> bool:
    """Ids come from the network and become folder names, so only plain characters are allowed."""
    return isinstance(v, str) and re.fullmatch(r"[A-Za-z0-9_-]{1,64}", v) is not None


def local_ipv4() -> str:
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    try:
        s.connect(("10.255.255.255", 1))
        return s.getsockname()[0]
    except OSError:
        return "127.0.0.1"
    finally:
        s.close()


def lan_decrypt(data_b64: str, iv_b64: str, devicekey: str) -> dict:
    key = hashlib.md5(devicekey.encode()).digest()
    cipher = AES.new(key, AES.MODE_CBC, iv=base64.b64decode(iv_b64))
    raw = unpad(cipher.decrypt(base64.b64decode(data_b64)), AES.block_size)
    return json.loads(raw)


def lan_encrypt(payload: dict, devicekey: str) -> tuple[str, str]:
    key = hashlib.md5(devicekey.encode()).digest()
    iv = random.randbytes(16)
    cipher = AES.new(key, AES.MODE_CBC, iv=iv)
    data = cipher.encrypt(pad(json.dumps(payload).encode(), AES.block_size))
    return base64.b64encode(data).decode(), base64.b64encode(iv).decode()


# ---------------------------------------------------------------- user settings (settings.json)
class Settings:
    """Dashboard settings editable from the UI. Loops read them live, so changes apply without a restart."""

    COLOR_KEYS = ("accent", "power", "current", "voltage", "background", "card", "text", "muted", "on", "chart_bars")
    LAYOUTS = ("side", "stacked", "tabs", "compact")
    THEMES = ("auto", "light", "dark")

    # key: (default, kind, a, b)   kind: str (a..b chars) | int (a..b) | choice (a = options) | colors | features
    SCHEMA = {
        "title": ("POWR2 Energy Monitor", "str", 1, 60),
        # refresh intervals (seconds)
        "cloud_poll_interval": (5, "int", 2, 300),
        "tasmota_poll_interval": (2, "int", 1, 300),
        "name_sync_interval": (3600, "int", 300, 86400),
        "network_scan_interval": (300, "int", 60, 86400),
        # layout
        "layout": ("side", "choice", LAYOUTS, None),
        "columns": (0, "int", 0, 4),                 # 0 = as many as fit
        # appearance
        "theme": ("auto", "choice", THEMES, None),
        "font_base": (14, "int", 11, 22),            # px: body text
        "font_title": (19, "int", 14, 44),           # px: page heading
        "font_device": (18, "int", 12, 40),          # px: device names
        "font_hero": (40, "int", 20, 96),            # px: live power/current/voltage numbers
        "font_tile": (28, "int", 14, 64),            # px: other tile numbers
        "colors": ({}, "colors", None, None),        # key -> "#rrggbb"; missing = theme default
        # per device: device_id -> {feature: bool}; missing feature = shown
        "device_features": ({}, "features", None, None),
    }

    def __init__(self, cfg: dict):
        self.values = {k: (dict(v[0]) if isinstance(v[0], dict) else v[0]) for k, v in self.SCHEMA.items()}
        # older config.json keys act as initial values
        if "poll_interval" in cfg:
            self.values["cloud_poll_interval"] = int(cfg["poll_interval"])
        if "tasmota_poll_interval" in cfg:
            self.values["tasmota_poll_interval"] = int(cfg["tasmota_poll_interval"])
        if SETTINGS_FILE.exists():
            try:
                self.update(json.loads(SETTINGS_FILE.read_text()), save=False, strict=False)
            except (ValueError, TypeError) as e:
                log.warning("ignoring bad settings.json: %s", e)

    def __getitem__(self, key):
        return self.values[key]

    @staticmethod
    def _clean(k, v, kind, a, b):
        if kind == "str":
            v = str(v).strip()
            if not a <= len(v) <= b:
                raise ValueError(f"{k} must be {a}-{b} characters")
        elif kind == "int":
            try:
                v = int(float(v))
            except (TypeError, ValueError):
                raise ValueError(f"{k} must be a number")
            if not a <= v <= b:
                raise ValueError(f"{k} must be between {a} and {b}")
        elif kind == "choice":
            if v not in a:
                raise ValueError(f"{k} must be one of {', '.join(a)}")
        elif kind == "colors":
            if not isinstance(v, dict):
                raise ValueError("colors must be an object")
            out = {}
            for ck, cv in v.items():
                if ck not in Settings.COLOR_KEYS:
                    continue
                if cv in ("", None):
                    continue            # back to theme default
                cv = str(cv).strip().lower()
                if not (len(cv) == 7 and cv[0] == "#" and all(c in "0123456789abcdef" for c in cv[1:])):
                    raise ValueError(f"colour {ck} must look like #1a2b3c")
                out[ck] = cv
            v = out
        elif kind == "features":
            if not isinstance(v, dict):
                raise ValueError("device_features must be an object")
            out = {}
            for dev_id, feats in v.items():
                if not isinstance(feats, dict) or len(str(dev_id)) > 64:
                    raise ValueError("device_features entries must be objects")
                out[str(dev_id)] = {str(f)[:40]: bool(on) for f, on in list(feats.items())[:60]}
            v = out
        return v

    def update(self, new: dict, save=True, strict=True) -> dict:
        """Validate and apply; raises ValueError with a readable message (strict) or skips bad keys."""
        clean = {}
        for k, v in new.items():
            if k not in self.SCHEMA:
                continue
            _, kind, a, b = self.SCHEMA[k]
            try:
                clean[k] = self._clean(k, v, kind, a, b)
            except ValueError:
                if strict:
                    raise
                log.warning("settings.json: ignoring invalid %s", k)
        self.values.update(clean)
        if save:
            SETTINGS_FILE.write_text(json.dumps(self.values, indent=2))
        return self.values

    def describe(self):
        return {"values": self.values,
                "defaults": {k: v[0] for k, v in self.SCHEMA.items()},
                "limits": {k: [v[2], v[3]] for k, v in self.SCHEMA.items() if v[1] == "int"},
                "choices": {k: list(v[2]) for k, v in self.SCHEMA.items() if v[1] == "choice"},
                "color_keys": list(self.COLOR_KEYS)}


SETTINGS = Settings({})   # replaced in main() once config.json is read


# ---------------------------------------------------------------- daily energy history (energy_history.json)
class EnergyLog:
    """Daily kWh per device, integrated from the live readings the dashboard receives.

    Stock POWR2s keep their own 100-day history, but eWeLink doesn't hand it to developer
    apps, so the dashboard builds its own. "sec" records how much of each day was actually
    measured (gaps = dashboard not running / device unreachable).
    """
    KEEP_DAYS = 400

    def __init__(self):
        self.data: dict[str, dict[str, dict]] = {}
        self.dirty = False
        if ENERGY_FILE.exists():
            try:
                self.data = json.loads(ENERGY_FILE.read_text())
            except ValueError as e:
                log.warning("ignoring unreadable energy_history.json: %s", e)

    @staticmethod
    def _day(t: float) -> str:
        return datetime.fromtimestamp(t).date().isoformat()

    def add(self, dev_id: str, t0: float, t1: float, wh: float):
        if dev_id.startswith("demo") or t1 <= t0:
            return
        d0, d1 = self._day(t0), self._day(t1)
        if d0 == d1:
            self._add(dev_id, d1, wh, t1 - t0)
        else:   # interval crosses midnight: split it proportionally
            midnight = datetime.combine(date.fromisoformat(d1), datetime.min.time()).timestamp()
            frac = (midnight - t0) / (t1 - t0)
            self._add(dev_id, d0, wh * frac, midnight - t0)
            self._add(dev_id, d1, wh * (1 - frac), t1 - midnight)

    def _add(self, dev_id, day, wh, sec):
        rec = self.data.setdefault(dev_id, {}).setdefault(day, {"wh": 0.0, "sec": 0.0})
        rec["wh"] += wh
        rec["sec"] += sec
        self.dirty = True

    def save(self):
        if not self.dirty:
            return
        cutoff = (date.today() - timedelta(days=self.KEEP_DAYS)).isoformat()
        for days in self.data.values():
            for d in [d for d in days if d < cutoff]:
                del days[d]
        tmp = ENERGY_FILE.with_suffix(".tmp")
        tmp.write_text(json.dumps(self.data, indent=1, sort_keys=True))
        tmp.replace(ENERGY_FILE)
        self.dirty = False

    @staticmethod
    def _resolve(day: str, r: dict | None):
        """(kwh, hours, source) for one day. "app_wh" = the device's own figure imported from the
        eWeLink app's CSV export: authoritative for finished days; for today take whichever is higher."""
        if not r:
            return None, 0, None
        live_kwh, hours = (r["wh"] / 1000 if r.get("sec") else None), r.get("sec", 0) / 3600
        if r.get("app_wh") is None:
            return live_kwh, hours, "dashboard"
        app_kwh = r["app_wh"] / 1000
        if day < date.today().isoformat():
            return app_kwh, 24.0, "eWeLink app"
        if live_kwh is not None and live_kwh >= app_kwh:
            return live_kwh, hours, "dashboard"
        midnight = datetime.combine(date.today(), datetime.min.time()).timestamp()
        return app_kwh, max(hours, (now() - midnight) / 3600), "eWeLink app"

    def days(self, dev_id: str, n: int) -> list[dict]:
        rows, recs, today = [], self.data.get(dev_id, {}), date.today()
        for i in range(n - 1, -1, -1):
            d = (today - timedelta(days=i)).isoformat()
            kwh, hours, src = self._resolve(d, recs.get(d))
            rows.append({"date": d, "kwh": round(kwh, 4) if kwh is not None else None,
                         "hours": round(hours, 2), "source": src})
        return rows

    def today_kwh(self, dev_id: str):
        d = date.today().isoformat()
        kwh, hours, _ = self._resolve(d, self.data.get(dev_id, {}).get(d))
        return kwh, hours

    def import_csv(self, dev_id: str, text: str) -> dict:
        """Import the eWeLink app's History_*.csv export (date,kwh,cost; YYYY/MM/DD; 'total' rows per month).
        Leading all-zero days (before the plug was in use) are skipped."""
        rows = []
        for line in text.lstrip("\ufeff").splitlines():
            parts = [x.strip() for x in line.split(",")]
            if len(parts) < 2 or parts[0].lower() in ("date", "total", ""):
                continue
            try:
                day = date.fromisoformat(parts[0].replace("/", "-")).isoformat()
                kwh = float(parts[1])
            except ValueError:
                raise ValueError(f"unexpected line in CSV: {line[:60]!r}")
            if kwh < 0 or kwh > 1000:
                raise ValueError(f"implausible value on {day}: {kwh} kWh")
            rows.append((day, kwh))
        if not rows:
            raise ValueError("no daily rows found - is this the History CSV from the eWeLink app?")
        rows.sort()
        while rows and rows[0][1] == 0:
            rows.pop(0)
        recs = self.data.setdefault(dev_id, {})
        for day, kwh in rows:
            rec = recs.setdefault(day, {"wh": 0.0, "sec": 0.0})
            rec["app_wh"] = kwh * 1000
        self.dirty = True
        self.save()
        return {"imported": len(rows), "first": rows[0][0] if rows else None,
                "last": rows[-1][0] if rows else None, "kwh": round(sum(k for _, k in rows), 3)}

    async def save_loop(self):
        while True:
            await asyncio.sleep(60)
            try:
                self.save()
            except OSError as e:
                log.warning("could not save energy history: %s", e)


ENERGY = EnergyLog.__new__(EnergyLog)   # real instance created in main()
ENERGY.data, ENERGY.dirty = {}, False


# ---------------------------------------------------------------- raw readings log (data/readings/)
class ReadingLog:
    """Appends every reading the dashboard receives to data/readings/<device id>/<YYYY-MM>.csv
    (one file per device per month; local time). Buffered and flushed every few seconds."""
    HEADER = "time,unix,power_w,voltage_v,current_a,switch,source\n"

    def __init__(self):
        self.buf: dict[Path, list[str]] = {}

    def add(self, dev, t: float):
        if dev.id.startswith("demo"):
            return
        ts = datetime.fromtimestamp(t)
        path = READINGS_DIR / dev.id / f"{ts:%Y-%m}.csv"
        f = lambda v: "" if v is None else f"{v:g}"
        self.buf.setdefault(path, []).append(
            f"{ts:%Y-%m-%d %H:%M:%S},{t:.2f},{f(dev.power)},{f(dev.voltage)},{f(dev.current)},"
            f"{dev.switch or ''},{dev.source or ''}\n")

    def flush(self):
        buf, self.buf = self.buf, {}
        for path, lines in buf.items():
            try:
                path.parent.mkdir(parents=True, exist_ok=True)
                new = not path.exists()
                with path.open("a") as fh:
                    if new:
                        fh.write(self.HEADER)
                    fh.writelines(lines)
            except OSError as e:
                log.warning("could not write %s: %s", path, e)
                self.buf.setdefault(path, [])[:0] = lines   # keep them for the next try

    def recent(self, dev_id: str, since: float) -> list[tuple]:
        """Readings since `since` from disk, to refill the live chart after a restart."""
        out = []
        for m in sorted({datetime.fromtimestamp(since).strftime("%Y-%m"), datetime.now().strftime("%Y-%m")}):
            path = READINGS_DIR / dev_id / f"{m}.csv"
            if not path.exists():
                continue
            with path.open() as fh:
                for line in fh:
                    p = line.rstrip("\n").split(",")
                    try:
                        t = float(p[1])
                    except (IndexError, ValueError):
                        continue
                    if t >= since:
                        out.append((t, *(float(x) if x else None for x in p[2:5])))
        return out

    async def flush_loop(self):
        while True:
            await asyncio.sleep(5)
            self.flush()


READINGS = ReadingLog()


# ---------------------------------------------------------------- device model
async def lan_command(dev, command: str, params: dict):
    """Send an encrypted command to a stock eWeLink device on the LAN (port 8081)."""
    data, iv = lan_encrypt(params, dev.devicekey)
    payload = {"sequence": str(int(now() * 1000)), "deviceid": dev.id, "selfApikey": "123",
               "iv": iv, "encrypt": True, "data": data}
    async with ClientSession(timeout=ClientTimeout(total=5)) as s:
        async with s.post(f"http://{dev.ip}:{dev.port or LAN_PORT}/zeroconf/{command}", json=payload) as r:
            res = await r.json(content_type=None)
    if res.get("error"):
        raise RuntimeError(f"device answered with error {res.get('error')}")
    return res


class Device:
    PERSIST = ("id", "kind", "name", "ip", "port", "devicekey", "uiid", "model", "locked")

    def __init__(self, id, name=None, ip=None, port=LAN_PORT, devicekey=None, uiid=None, model=None,
                 kind="ewelink", locked=False):
        self.locked = bool(locked)  # locked = on/off control disabled (e.g. a freezer)
        self.id = id
        self.kind = kind            # "ewelink" (stock firmware) or "tasmota"
        self.name = name or f"Sonoff {id}"
        self.ip = ip
        self.port = port
        self.devicekey = devicekey
        self.uiid = uiid
        self.model = model
        self.encrypted = None
        self.online = False
        self.source = None          # where the last reading came from
        self.last_update = None     # last decoded reading
        self.last_seen = None       # last time we heard from it at all
        self.last_error = None
        self.switch = None
        self.reset_stats()

    def reset_stats(self):
        self.power = self.voltage = self.current = None
        # values only some firmware reports itself (Tasmota)
        self.dev_apparent = self.dev_reactive = self.dev_factor = None
        self.energy_today = self.energy_yesterday = self.energy_total = None
        self.peak_power = self.peak_power_t = None
        self.peak_current = self.peak_current_t = None
        self.surge_current = self.surge_current_t = None   # biggest step-up in current between samples
        self.min_voltage = self.max_voltage = None
        self.energy_wh = 0.0
        self.stats_since = now()
        self.samples = 0
        self.history = deque()
        self._prev = None  # (t, power, current)

    def to_persist(self):
        return {k: getattr(self, k) for k in self.PERSIST}

    def ingest(self, params: dict, source: str):
        """Apply a params dict from LAN / cloud / demo and update derived stats."""
        t = now()
        if "switch" in params:
            self.switch = params["switch"]
        p, v, i = to_float(params.get("power")), to_float(params.get("voltage")), to_float(params.get("current"))
        self.online = True
        self.source = source
        self.last_update = self.last_seen = t
        for attr, key in (("dev_apparent", "apparent"), ("dev_reactive", "reactive"), ("dev_factor", "factor"),
                          ("energy_today", "today"), ("energy_yesterday", "yesterday"), ("energy_total", "total")):
            if params.get(key) is not None:
                setattr(self, attr, to_float(params[key]))
        if p is None and v is None and i is None:
            return
        if p is not None:
            self.power = p
        if v is not None:
            self.voltage = v
        if i is not None:
            self.current = i
        self.samples += 1

        if self.power is not None and (self.peak_power is None or self.power > self.peak_power):
            self.peak_power, self.peak_power_t = self.power, t
        if self.current is not None and (self.peak_current is None or self.current > self.peak_current):
            self.peak_current, self.peak_current_t = self.current, t
        if self.voltage:
            if self.min_voltage is None or self.voltage < self.min_voltage:
                self.min_voltage = self.voltage
            if self.max_voltage is None or self.voltage > self.max_voltage:
                self.max_voltage = self.voltage

        if self._prev:
            pt, pp, pi = self._prev
            dt = t - pt
            if 0 < dt <= MAX_ENERGY_GAP and pp is not None and self.power is not None:
                wh = (pp + self.power) / 2 * dt / 3600
                self.energy_wh += wh
                ENERGY.add(self.id, pt, t, wh)
            if pi is not None and self.current is not None:
                step = self.current - pi
                if step > 0 and (self.surge_current is None or step > self.surge_current):
                    self.surge_current, self.surge_current_t = step, t
        self._prev = (t, self.power, self.current)

        self.history.append((round(t, 2), self.power, self.voltage, self.current))
        READINGS.add(self, t)
        while self.history and self.history[0][0] < t - HISTORY_SECONDS:
            self.history.popleft()

    def snapshot(self, with_history=False):
        apparent = pf = None
        if self.voltage and self.current is not None:
            apparent = self.voltage * self.current
            if self.power is not None and apparent > 1:
                pf = max(0.0, min(1.0, self.power / apparent))
        if self.dev_apparent is not None:
            apparent = self.dev_apparent
        if self.dev_factor is not None:
            pf = self.dev_factor
        stale = self.last_seen is None or now() - self.last_seen > 300
        d = {
            "id": self.id, "kind": self.kind, "name": self.name, "ip": self.ip, "port": self.port,
            "uiid": self.uiid, "model": self.model, "encrypted": self.encrypted,
            "has_key": bool(self.devicekey), "online": self.online and not stale,
            "source": self.source, "last_update": self.last_update, "last_seen": self.last_seen, "last_error": self.last_error,
            "switch": self.switch,
            "power": self.power, "voltage": self.voltage, "current": self.current,
            "apparent_power": apparent, "power_factor": pf, "reactive_power": self.dev_reactive,
            "energy_today": self.energy_today, "energy_yesterday": self.energy_yesterday,
            "energy_total": self.energy_total,
            "peak_power": self.peak_power, "peak_power_t": self.peak_power_t,
            "peak_current": self.peak_current, "peak_current_t": self.peak_current_t,
            "surge_current": self.surge_current, "surge_current_t": self.surge_current_t,
            "min_voltage": self.min_voltage, "max_voltage": self.max_voltage,
            "energy_kwh": self.energy_wh / 1000, "locked": self.locked,
            "today_kwh": ENERGY.today_kwh(self.id)[0], "today_hours": ENERGY.today_kwh(self.id)[1], "stats_since": self.stats_since, "samples": self.samples,
        }
        if with_history:
            d["history"] = list(self.history)
        return d


class Registry:
    def __init__(self):
        self.devices: dict[str, Device] = {}
        self.candidates: dict[str, dict] = {}   # LAN hosts with eWeLink port 8081 open but not yet identified
        self.load()

    def load(self):
        if DEVICES_FILE.exists():
            for d in json.loads(DEVICES_FILE.read_text()):
                self.devices[d["id"]] = Device(**d)
            log.info("loaded %d saved device(s)", len(self.devices))

    def save(self):
        real = [d.to_persist() for d in self.devices.values() if d.source != "demo" and not d.id.startswith("demo")]
        DEVICES_FILE.write_text(json.dumps(real, indent=2))

    def upsert(self, id, **fields) -> Device:
        if not is_device_id(id):
            raise ValueError("That isn't a valid Device ID.")
        dev = self.devices.get(id)
        changed = False
        if dev is None:
            dev = Device(id)
            self.devices[id] = dev
            changed = True
            log.info("auto-added device %s", id)
        for k, v in fields.items():
            if v is not None and getattr(dev, k) != v:
                setattr(dev, k, v)
                changed = changed or k in Device.PERSIST
        if dev.ip:
            self.candidates.pop(dev.ip, None)
        if changed:
            self.save()
        return dev


# ---------------------------------------------------------------- LAN discovery
class LanDiscovery:
    def __init__(self, reg: Registry, tasmota: "Tasmota"):
        self.reg = reg
        self.tasmota = tasmota
        self.azc = None
        self.browser = None
        self.last_scan = None
        self.scanning = False
        self.mdns_seen = 0

    async def start(self):
        # Bind to the LAN interface only (avoids errors on VPN/tunnel interfaces)
        self.azc = AsyncZeroconf(interfaces=[local_ipv4()])
        self.browser = AsyncServiceBrowser(self.azc.zeroconf, [MDNS_TYPE], handlers=[self._on_change])
        log.info("mDNS browsing %s", MDNS_TYPE)

    async def stop(self):
        if self.browser:
            await self.browser.async_cancel()
        if self.azc:
            await self.azc.async_close()

    def _on_change(self, zeroconf, service_type, name, state_change):
        if state_change in (ServiceStateChange.Added, ServiceStateChange.Updated):
            asyncio.ensure_future(self._resolve(service_type, name))

    async def _resolve(self, service_type, name):
        info = AsyncServiceInfo(service_type, name)
        if not await info.async_request(self.azc.zeroconf, 3000):
            return
        props = {k.decode(): (v.decode() if isinstance(v, bytes) else v) for k, v in info.properties.items()}
        addrs = info.parsed_addresses()
        ip = next((a for a in addrs if ":" not in a), addrs[0] if addrs else None)
        self.mdns_seen += 1
        self.handle_txt(props, ip, info.port or LAN_PORT)

    def handle_txt(self, props: dict, ip, port):
        dev_id = props.get("id") or ""
        if not is_device_id(dev_id):
            return
        dev = self.reg.upsert(dev_id, ip=ip, port=port, model=props.get("type"))
        dev.encrypted = props.get("encrypt") in ("true", "True", True)
        dev.online, dev.last_seen = True, now()
        data = "".join(props.get(f"data{n}", "") or "" for n in range(1, 5))
        if not data:
            return
        try:
            if dev.encrypted:
                if not dev.devicekey:
                    dev.last_error = "Found on your network, but its readings are encrypted. Connect your eWeLink account so the dashboard can fetch the device key."
                    return
                params = lan_decrypt(data, props.get("iv", ""), dev.devicekey)
            else:
                params = json.loads(data)
            dev.last_error = None
            dev.ingest(params, "lan")
        except Exception as e:  # bad key / malformed
            dev.last_error = f"LAN decode failed: {e}"

    async def scan_subnet(self):
        """TCP-connect scan of the local /24: port 8081 = stock eWeLink, port 80 = maybe Tasmota."""
        if self.scanning:
            return
        self.scanning = True
        try:
            net = ipaddress.ip_network(f"{local_ipv4()}/24", strict=False)
            sem = asyncio.Semaphore(128)
            known_ips = {d.ip for d in self.reg.devices.values() if d.ip}

            async def is_open(ip, port):
                async with sem:
                    try:
                        _, w = await asyncio.wait_for(asyncio.open_connection(ip, port), 0.8)
                        w.close()
                        return True
                    except (OSError, asyncio.TimeoutError):
                        return False

            async def probe(ip):
                ip = str(ip)
                if await is_open(ip, LAN_PORT):
                    if ip not in known_ips:
                        self.reg.candidates[ip] = {"ip": ip, "port": LAN_PORT, "found": now()}
                        log.info("eWeLink LAN port open on %s", ip)
                    return
                if await is_open(ip, 80):
                    # identify() matches by MAC, so a Tasmota device that changed IP is updated, not duplicated
                    await self.tasmota.identify(ip, 80)

            await asyncio.gather(*(probe(ip) for ip in net.hosts()))
            self.last_scan = now()
        finally:
            self.scanning = False

    async def scan_loop(self):
        """Rescan every network_scan_interval s, or straight away when this computer joins a different network."""
        last_ip, last_t = None, 0
        while True:
            ip = local_ipv4()
            if ip != last_ip or now() - last_t > SETTINGS["network_scan_interval"]:
                if last_ip and ip != last_ip:
                    log.info("network changed %s -> %s, rescanning", last_ip, ip)
                    self.reg.candidates.clear()
                    await self.stop()
                    await self.start()
                last_ip, last_t = ip, now()
                await self.scan_subnet()
            await asyncio.sleep(15)


# ---------------------------------------------------------------- Tasmota (flashed devices)
TASMOTA_ENERGY_MAP = {"Power": "power", "Voltage": "voltage", "Current": "current",
                      "ApparentPower": "apparent", "ReactivePower": "reactive", "Factor": "factor",
                      "Today": "today", "Yesterday": "yesterday", "Total": "total"}


class Tasmota:
    """Talks to Tasmota's HTTP command API: http://<ip>/cm?cmnd=Status%200"""

    def __init__(self, reg: Registry, cfg: dict | None):
        self.reg = reg
        self.cfg = cfg or {}
        self.session: ClientSession | None = None
        self.asks: set[tuple] = set()   # hosts that asked for the password and took it

    async def query(self, ip, port, cmnd, timeout=3.0) -> dict:
        if self.session is None:
            self.session = ClientSession()
        host, password = (ip, port), self.cfg.get("password")
        # The password only goes to a host that asks for it the way Tasmota does, never to
        # everything the network scan finds on port 80.
        if not password or host not in self.asks:
            status, res = await self._get(ip, port, {"cmnd": cmnd}, timeout)
            if not (isinstance(res, dict) and "user=" in str(res.get("WARNING", "")).lower()):
                if status == 401:
                    raise RuntimeError("Tasmota web password required - set tasmota.password in config.json")
                return res
        if password:
            self.asks.discard(host)     # forgotten again when it stops answering
            login = {"cmnd": cmnd, "user": self.cfg.get("user", "admin"), "password": password}
            status, res = await self._get(ip, port, login, timeout)
            if status != 401 and not (isinstance(res, dict) and "WARNING" in res):
                self.asks.add(host)
                return res
            raise RuntimeError("Tasmota didn't accept tasmota.password in config.json")
        raise RuntimeError("Tasmota web password required - set tasmota.password in config.json")

    async def _get(self, ip, port, params, timeout):
        async with self.session.get(f"http://{ip}:{port}/cm", params=params, allow_redirects=False,
                                    timeout=ClientTimeout(total=timeout)) as r:
            try:
                return r.status, await r.json(content_type=None)
            except ValueError:
                if r.status == 401:
                    return r.status, None
                raise

    async def identify(self, ip, port=80):
        """Return the Device if a Tasmota firmware answers at ip:port, else None."""
        try:
            st = await self.query(ip, port, "Status 0", timeout=2.5)
        except Exception:
            return None
        if not isinstance(st, dict) or "StatusNET" not in st:
            return None
        net, status = st["StatusNET"], st.get("Status", {})
        mac = re.sub(r"[^0-9a-f]", "", str(net.get("Mac") or "").lower())[:12]
        dev_id = "tasmota-" + (mac or re.sub(r"[^A-Za-z0-9]", "-", ip)[:50])
        friendly = status.get("FriendlyName")
        name = status.get("DeviceName") or (friendly[0] if isinstance(friendly, list) and friendly else None)
        version = (st.get("StatusFWR") or {}).get("Version", "")
        dev = self.reg.upsert(dev_id, kind="tasmota", ip=ip, port=port, name=name,
                              model=f"Tasmota {version}".strip())
        if dev.ip != ip:
            log.info("Tasmota %s moved to %s", dev_id, ip)
        self.apply(dev, st)
        return dev

    @staticmethod
    def apply(dev: Device, st: dict):
        dev.online, dev.last_seen = True, now()
        power_state = (st.get("StatusSTS") or {}).get("POWER")
        if power_state:
            dev.switch = power_state.lower()
        energy = (st.get("StatusSNS") or {}).get("ENERGY")
        if not energy:
            dev.last_error = ("Tasmota is running, but it isn't reporting energy readings. In its web page go to "
                              "Configuration → Module and choose 'Sonoff Pow R2 (43)'.")
            return
        params = {}
        for src, dst in TASMOTA_ENERGY_MAP.items():
            v = energy.get(src)
            if isinstance(v, list):    # multi-channel meters report arrays
                v = v[0] if v else None
            if v is not None:
                params[dst] = v
        dev.last_error = None
        dev.ingest(params, "tasmota")

    async def poll_loop(self):
        n = 0
        while True:
            for dev in [d for d in self.reg.devices.values() if d.kind == "tasmota" and d.ip]:
                try:
                    # Status 8 = sensors only (light); Status 0 every ~10 polls also refreshes relay state
                    st = await self.query(dev.ip, dev.port or 80, "Status 0" if n % 10 == 0 else "Status 8")
                    self.apply(dev, st)
                except Exception as e:
                    dev.online = False
                    log.debug("tasmota %s: %r", dev.ip, e)
                    dev.last_error = (f"Tasmota at {dev.ip} isn't responding - check it's powered and on Wi-Fi. "
                                      "If its IP changed, it will be found again on the next network scan.")
            n += 1
            await asyncio.sleep(SETTINGS["tasmota_poll_interval"])


# ---------------------------------------------------------------- eWeLink cloud (optional)
class Cloud:
    """eWeLink / CoolKit Open API v2 using an OAuth2.0 app from https://dev.ewelink.cc

    Flow: the dashboard sends you to eWeLink's sign-in page -> eWeLink redirects back to
    redirect_url (/oauth/callback) with a code -> we swap it for access/refresh tokens,
    saved in ewelink_tokens.json. Your eWeLink password never touches this app.
    """

    OAUTH_PAGE = "https://c2ccdn.coolkit.cc/oauth/index.html"

    # eWeLink's free developer tier allows roughly 50,000 API calls a month; going over returns
    # error 412 "invoke too much" and the cloud stops answering. Without the cloud, POWR2s stop
    # streaming real-time readings, so nothing gets recorded. Stay well under it:
    DAILY_BUDGET = 1500          # ~45k / month, spread evenly over the day
    UI_ACTIVE_SECONDS = 60       # how long a POWR2 streams real-time readings after one uiActive call
    UI_ACTIVE_EVERY = 180        # renew it at most this often per device (=> ~480 calls/day/device)
    BACKOFF_MIN, BACKOFF_MAX = 600, 3600   # pause after a 412, doubling while it persists

    def __init__(self, cfg: dict, reg: Registry, port: int):
        self.cfg = cfg or {}
        self.reg = reg
        self.enabled = bool(self.cfg.get("appid") and self.cfg.get("appsecret"))
        self.redirect_url = self.cfg.get("redirect_url") or f"http://127.0.0.1:{port}/oauth/callback"
        self.session: ClientSession | None = None
        self.pending_states: dict[str, float] = {}
        self.force_sync = False      # set by "Scan network" to re-read names/devices right away
        self.signed_in = asyncio.Event()
        self.tokens = {}
        if TOKENS_FILE.exists():
            try:
                self.tokens = json.loads(TOKENS_FILE.read_text())
            except ValueError:
                self.tokens = {}
        if self.tokens.get("at"):
            self.signed_in.set()
        self.status = ("not configured" if not self.enabled
                       else "signed in" if self.tokens.get("at") else "not signed in")
        self.calls_day, self.calls_today = date.today(), 0
        self.blocked_until, self.backoff = 0.0, 0
        self.last_active: dict[str, float] = {}   # device id -> last uiActive sent
        self.last_status: dict[str, float] = {}   # device id -> last cloud status read

    # -- quota
    def budget_ok(self) -> bool:
        """True if another call keeps us on pace for DAILY_BUDGET (with a little burst allowance)."""
        today = date.today()
        if today != self.calls_day:
            self.calls_day, self.calls_today = today, 0
        midnight = datetime.combine(today, datetime.min.time()).timestamp()
        allowed = self.DAILY_BUDGET * (now() - midnight) / 86400 + 60
        return self.calls_today < min(allowed, self.DAILY_BUDGET)

    def _rate_limited(self, msg):
        self.backoff = min(max(self.backoff * 2, self.BACKOFF_MIN), self.BACKOFF_MAX)
        self.blocked_until = now() + self.backoff
        until = datetime.fromtimestamp(self.blocked_until).strftime("%H:%M")
        self.status = f"eWeLink rate limit ({msg}) - cloud paused until {until}"
        log.warning("cloud: %s", self.status)

    # -- helpers
    @property
    def region(self):
        return self.tokens.get("region") or self.cfg.get("region") or "eu"

    @staticmethod
    def api_base(region: str) -> str:
        return f"https://{region}-apia.coolkit.cc"

    @property
    def base(self):
        return self.api_base(self.region)

    def _sess(self) -> ClientSession:
        if self.session is None:
            self.session = ClientSession(timeout=ClientTimeout(total=10))
        return self.session

    def _sign(self, msg: str) -> str:
        return base64.b64encode(hmac.new(self.cfg["appsecret"].encode(), msg.encode(), hashlib.sha256).digest()).decode()

    def _headers(self, signed_body: str | None = None):
        h = {"Content-Type": "application/json", "X-CK-Appid": self.cfg["appid"]}
        h["Authorization"] = ("Sign " + self._sign(signed_body)) if signed_body is not None \
            else ("Bearer " + self.tokens.get("at", ""))
        return h

    def _save_tokens(self):
        TOKENS_FILE.write_text(json.dumps(self.tokens, indent=2))
        try:
            TOKENS_FILE.chmod(0o600)
        except OSError:
            pass

    # -- OAuth
    def authorize_url(self) -> str:
        state = base64.urlsafe_b64encode(random.randbytes(12)).decode().rstrip("=")
        self.pending_states = {s: t for s, t in self.pending_states.items() if now() - t < 900}
        self.pending_states[state] = now()
        seq = str(int(now() * 1000))
        params = {
            "state": state, "clientId": self.cfg["appid"],
            "authorization": self._sign(f"{self.cfg['appid']}_{seq}"), "seq": seq,
            "redirectUrl": self.redirect_url,
            "nonce": "".join(random.choices("abcdefghijklmnopqrstuvwxyz0123456789", k=8)),
            "grantType": "authorization_code", "showQRCode": "false",
        }
        return f"{self.OAUTH_PAGE}?{urlencode(params)}"

    async def handle_callback(self, code: str, region: str, state: str):
        if state not in self.pending_states:
            raise RuntimeError("sign-in link expired or not started from this dashboard - try Connect again")
        self.pending_states.pop(state, None)
        body = json.dumps({"grantType": "authorization_code", "code": code, "redirectUrl": self.redirect_url})
        url = self.api_base(region or self.region) + "/v2/user/oauth/token"
        async with self._sess().post(url, data=body, headers=self._headers(body)) as r:
            res = await r.json(content_type=None)
        if res.get("error"):
            raise RuntimeError(f"token exchange failed: {res.get('error')} {res.get('msg')}")
        d = res["data"]
        self.tokens = {"at": d["accessToken"], "rt": d["refreshToken"], "region": region or self.region,
                       "at_expires": d.get("atExpiredTime"), "rt_expires": d.get("rtExpiredTime")}
        self._save_tokens()
        self.status = "signed in"
        self.signed_in.set()
        log.info("eWeLink sign-in OK (region %s)", self.tokens["region"])

    async def refresh(self):
        async with self._sess().post(self.base + "/v2/user/refresh", json={"rt": self.tokens.get("rt", "")},
                                     headers=self._headers()) as r:
            res = await r.json(content_type=None)
        if res.get("error"):
            self.sign_out(f"session expired ({res.get('error')}) - click Connect eWeLink to sign in again")
            raise RuntimeError(self.status)
        d = res["data"]
        self.tokens.update(at=d["at"], rt=d["rt"], at_expires=None)
        self._save_tokens()
        log.info("eWeLink token refreshed")

    def sign_out(self, status="not signed in"):
        self.tokens = {}
        TOKENS_FILE.unlink(missing_ok=True)
        self.signed_in.clear()
        self.status = status

    # -- API
    async def _call(self, method, path, retry=True, **kw):
        if now() < self.blocked_until:
            raise RuntimeError(self.status)
        self.budget_ok()   # rolls the daily counter over at midnight
        self.calls_today += 1
        async with self._sess().request(method, self.base + path, headers=self._headers(), **kw) as r:
            res = await r.json(content_type=None)
        if res.get("error") in (401, 402) and retry:   # access token expired
            await self.refresh()
            return await self._call(method, path, retry=False, **kw)
        if res.get("error") == 412:
            self._rate_limited(res.get("msg") or "invoke too much")
            raise RuntimeError(self.status)
        if res.get("error"):
            raise RuntimeError(f"{path}: {res.get('error')} {res.get('msg')}")
        self.backoff = 0
        return res.get("data", {})

    async def _get(self, path, **params):
        return await self._call("GET", path, params=params)

    async def _post(self, path, payload):
        return await self._call("POST", path, json=payload)

    @staticmethod
    def lan_fresh(dev) -> bool:
        return bool(dev.source == "lan" and dev.last_update
                    and now() - dev.last_update < max(SETTINGS["cloud_poll_interval"] * 2, 15))

    async def sync_devices(self):
        data = await self._get("/v2/device/thing", num=0)
        count = 0
        for thing in data.get("thingList", []):
            item = thing.get("itemData", {})
            params = item.get("params", {}) or {}
            uiid = (item.get("extra") or {}).get("uiid")
            # POWR2 is uiid 32; also accept anything reporting power metering
            if uiid != 32 and "power" not in params:
                continue
            if not is_device_id(item.get("deviceid")):
                continue
            dev = self.reg.upsert(item["deviceid"], name=item.get("name"), devicekey=item.get("devicekey"),
                                  uiid=uiid, model=(item.get("productModel") or None))
            if self.lan_fresh(dev):
                pass    # the list holds what the device last told eWeLink: older than the LAN's readings
            elif item.get("online"):
                dev.ingest(params, "cloud")
                dev.last_error = None
            else:
                dev.online = False
                dev.last_error = "eWeLink cloud reports this device as offline"
            count += 1
        self.status = f"connected ({self.region}), {count} metering device(s)"

    async def poll_loop(self):
        last_sync = 0
        while True:
            if not self.signed_in.is_set():
                await self.signed_in.wait()
                last_sync = 0
                self.last_active.clear()
            if now() < self.blocked_until:
                await asyncio.sleep(min(60, self.blocked_until - now()))
                continue
            interval = SETTINGS["cloud_poll_interval"]
            try:
                # Re-read the device list now and then so renames in the eWeLink app show up
                if (self.force_sync or now() - last_sync > SETTINGS["name_sync_interval"]) and self.budget_ok():
                    self.force_sync = False
                    await self.sync_devices()
                    last_sync = now()
                ours = [d for d in self.reg.devices.values()
                        if d.kind == "ewelink" and d.devicekey and d.uiid in (32, None)]
                for d in ours:
                    t = now()
                    if self.lan_fresh(d):
                        continue
                    # Ask the POWR2 to stream real-time readings over the LAN for a while
                    if t - self.last_active.get(d.id, 0) >= self.UI_ACTIVE_EVERY and self.budget_ok():
                        self.last_active[d.id] = t
                        await self._post("/v2/device/thing/status",
                                         {"type": 1, "id": d.id, "params": {"uiActive": self.UI_ACTIVE_SECONDS}})
                        continue   # give the LAN stream a few seconds to start
                    # LAN still silent well after the request (device not reachable locally?): one cloud read
                    if (t - self.last_active.get(d.id, 0) > 20
                            and t - self.last_status.get(d.id, 0) >= self.UI_ACTIVE_EVERY and self.budget_ok()):
                        self.last_status[d.id] = t
                        st = await self._get("/v2/device/thing/status", type=1, id=d.id,
                                             params="switch|power|voltage|current")
                        d.ingest(st.get("params", {}), "cloud")
                        d.last_error = None
                if self.signed_in.is_set() and now() >= self.blocked_until:
                    self.status = (f"connected ({self.region}), {len(ours)} metering device(s), "
                                   f"{self.calls_today}/{self.DAILY_BUDGET} cloud calls today")
            except Exception as e:
                if self.signed_in.is_set() and now() >= self.blocked_until:
                    self.status = f"error: {e}"
                log.warning("cloud: %s", e)
                await asyncio.sleep(max(interval, 15))
            await asyncio.sleep(interval)


# ---------------------------------------------------------------- demo device
async def demo_loop(reg: Registry):
    dev = reg.upsert("demo-powr2", name="Demo POWR2 (simulated)", model="enhanced_plug", uiid=32)
    dev.encrypted = False
    base, t0 = 120.0, now()
    kettle_until = 0
    while True:
        t = now() - t0
        load = base + 25 * math.sin(t / 20) + random.uniform(-4, 4)
        surge = 0
        if kettle_until < now() and random.random() < 0.03:
            kettle_until = now() + random.uniform(8, 20)
            surge = random.uniform(3, 6)  # inrush amps on switch-on
        if kettle_until > now():
            load += 2000 + random.uniform(-30, 30)
        v = 230 + 3 * math.sin(t / 37) + random.uniform(-1.5, 1.5) - (6 if kettle_until > now() else 0)
        pf = 0.97 if kettle_until > now() else 0.82
        i = load / (v * pf) + surge
        dev.ingest({"switch": "on", "power": f"{load:.2f}", "voltage": f"{v:.2f}", "current": f"{i:.2f}"}, "demo")
        await asyncio.sleep(1)


# ---------------------------------------------------------------- web app
def make_app(reg: Registry, lan: LanDiscovery, cloud: Cloud, tasmota: Tasmota) -> web.Application:
    app = web.Application()

    async def index(_):
        return web.FileResponse(ROOT / "static" / "index.html")

    async def devices(_):
        return web.json_response([d.snapshot(True) for d in reg.devices.values()])

    async def status(_):
        return web.json_response({
            "local_ip": local_ipv4(), "mdns_seen": lan.mdns_seen, "last_scan": lan.last_scan,
            "scanning": lan.scanning, "candidates": list(reg.candidates.values()),
            "cloud": cloud.status, "cloud_enabled": bool(cloud.enabled),
            "cloud_signed_in": cloud.signed_in.is_set(), "redirect_url": cloud.redirect_url,
        })

    async def discover(_):
        asyncio.ensure_future(lan.scan_subnet())
        cloud.force_sync = True
        return web.json_response({"ok": True})

    async def add_device(req):
        b = await req.json()
        if not b.get("id"):
            # No eWeLink ID given: treat it as a Tasmota device at this IP ("ip" or "ip:port")
            host = (b.get("ip") or "").strip()
            if not host:
                raise web.HTTPBadRequest(text="Enter an IP address (Tasmota) or a Device ID (eWeLink)")
            ip, _, port = host.partition(":")
            dev = await tasmota.identify(ip, int(port or 80))
            if not dev:
                raise web.HTTPBadRequest(text=f"No Tasmota device answered at {host}")
            if b.get("name"):
                reg.upsert(dev.id, name=b["name"])
            return web.json_response(dev.snapshot())
        if not is_device_id(b["id"].strip()):
            raise web.HTTPBadRequest(text="That isn't a valid Device ID")
        dev = reg.upsert(b["id"].strip(), name=(b.get("name") or None), ip=(b.get("ip") or None),
                         devicekey=(b.get("devicekey") or None))
        return web.json_response(dev.snapshot())

    async def update_device(req):
        dev = reg.devices.get(req.match_info["id"])
        if not dev:
            raise web.HTTPNotFound()
        b = await req.json()
        reg.upsert(dev.id, **{k: (b.get(k) or None) for k in ("name", "ip", "devicekey") if k in b})
        if "locked" in b:
            dev.locked = bool(b["locked"])
            reg.save()
        return web.json_response(dev.snapshot())

    async def set_switch(req):
        dev = reg.devices.get(req.match_info["id"])
        if not dev:
            raise web.HTTPNotFound()
        state = str((await req.json()).get("state", "")).lower()
        if state not in ("on", "off"):
            raise web.HTTPBadRequest(text="state must be 'on' or 'off'")
        if dev.locked:
            raise web.HTTPForbidden(text=f"{dev.name} is locked. Unlock it first to switch it {state}.")
        errors = []
        if dev.kind == "tasmota":
            try:
                st = await tasmota.query(dev.ip, dev.port or 80, f"Power {state.capitalize()}")
                if str(st.get("POWER", "")).lower() != state:
                    raise RuntimeError(f"unexpected reply {st}")
                dev.switch = state
                return web.json_response({"ok": True, "via": "tasmota", "device": dev.snapshot()})
            except Exception as e:
                errors.append(f"Tasmota: {e}")
        else:
            if dev.devicekey and dev.ip:
                try:
                    await lan_command(dev, "switch", {"switch": state})
                    dev.switch = state
                    log.info("switched %s %s via LAN", dev.id, state)
                    return web.json_response({"ok": True, "via": "lan", "device": dev.snapshot()})
                except Exception as e:
                    log.info("LAN switch %s failed: %r", dev.id, e)
                    errors.append(f"not reachable on your network at {dev.ip}")
            if cloud.signed_in.is_set():
                try:
                    await cloud._post("/v2/device/thing/status",
                                      {"type": 1, "id": dev.id, "params": {"switch": state}})
                    dev.switch = state
                    log.info("switched %s %s via cloud", dev.id, state)
                    return web.json_response({"ok": True, "via": "cloud", "device": dev.snapshot()})
                except Exception as e:
                    errors.append(f"eWeLink cloud: {e}")
            if not errors:
                errors.append("no way to reach it yet - it needs its device key or an eWeLink connection")
        raise web.HTTPBadGateway(text=f"Couldn't switch {dev.name} {state}: " + "; ".join(errors))

    async def energy_import(req):
        dev_id = req.match_info["id"]
        if dev_id not in reg.devices:
            raise web.HTTPNotFound(text="unknown device")
        try:
            res = ENERGY.import_csv(dev_id, await req.text())
        except ValueError as e:
            raise web.HTTPBadRequest(text=str(e))
        log.info("imported eWeLink history for %s: %s", dev_id, res)
        return web.json_response(res)

    async def energy_history(req):
        if req.match_info["id"] not in reg.devices:
            raise web.HTTPNotFound()
        try:
            n = max(1, min(400, int(req.query.get("days", 30))))
        except ValueError:
            n = 30
        return web.json_response(ENERGY.days(req.match_info["id"], n))

    async def delete_device(req):
        reg.devices.pop(req.match_info["id"], None)
        reg.save()
        return web.json_response({"ok": True})

    async def reset(req):
        dev = reg.devices.get(req.match_info["id"])
        if not dev:
            raise web.HTTPNotFound()
        dev.reset_stats()
        return web.json_response(dev.snapshot())

    async def events(req):
        resp = web.StreamResponse(headers={"Content-Type": "text/event-stream", "Cache-Control": "no-cache"})
        await resp.prepare(req)
        try:
            while True:
                payload = json.dumps([d.snapshot() for d in reg.devices.values()])
                await resp.write(f"data: {payload}\n\n".encode())
                await asyncio.sleep(1)
        except ConnectionResetError:
            pass
        return resp

    async def oauth_login(_):
        if not cloud.enabled:
            raise web.HTTPBadRequest(text="Add your eWeLink appid and appsecret to config.json, then restart.")
        raise web.HTTPFound(cloud.authorize_url())

    async def oauth_callback(req):
        q = req.query
        if not q.get("code"):
            return web.Response(text=f"eWeLink sign-in did not return a code: {dict(q)}", status=400)
        try:
            await cloud.handle_callback(q["code"], q.get("region", ""), q.get("state", ""))
        except Exception as e:
            log.warning("oauth callback: %s", e)
            return web.Response(text=f"eWeLink sign-in failed: {e}\n\nGo back to the dashboard and try again.",
                                status=400)
        raise web.HTTPFound(f"http://{req.host}/")

    async def oauth_logout(_):
        cloud.sign_out()
        return web.json_response({"ok": True})

    app.router.add_get("/oauth/login", oauth_login)
    app.router.add_get("/oauth/callback", oauth_callback)
    app.router.add_post("/oauth/logout", oauth_logout)
    app.router.add_get("/", index)
    app.router.add_get("/api/devices", devices)
    app.router.add_post("/api/devices", add_device)
    app.router.add_patch("/api/devices/{id}", update_device)
    app.router.add_delete("/api/devices/{id}", delete_device)
    app.router.add_post("/api/devices/{id}/reset", reset)
    app.router.add_post("/api/devices/{id}/switch", set_switch)
    app.router.add_get("/api/devices/{id}/energy", energy_history)
    app.router.add_post("/api/devices/{id}/energy/import", energy_import)
    async def get_settings(_):
        return web.json_response(SETTINGS.describe())

    async def put_settings(req):
        try:
            SETTINGS.update(await req.json())
        except ValueError as e:
            raise web.HTTPBadRequest(text=str(e))
        return web.json_response(SETTINGS.describe())

    app.router.add_get("/api/settings", get_settings)
    app.router.add_put("/api/settings", put_settings)
    app.router.add_get("/api/status", status)
    app.router.add_post("/api/discover", discover)
    app.router.add_get("/api/events", events)
    app.router.add_static("/static", ROOT / "static")
    return app


async def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, default=8765)
    ap.add_argument("--host", default="127.0.0.1")
    ap.add_argument("--demo", action="store_true", help="add a simulated POWR2")
    args = ap.parse_args()
    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(message)s")

    cfg = json.loads(CONFIG_FILE.read_text()) if CONFIG_FILE.exists() else {}
    global SETTINGS
    SETTINGS = Settings(cfg)
    global ENERGY
    ENERGY = EnergyLog()
    reg = Registry()
    tasmota = Tasmota(reg, cfg.get("tasmota"))
    lan = LanDiscovery(reg, tasmota)
    cloud = Cloud(cfg.get("ewelink"), reg, args.port)

    await lan.start()
    tasks = [asyncio.ensure_future(lan.scan_loop()),
             asyncio.ensure_future(tasmota.poll_loop()),
             asyncio.ensure_future(ENERGY.save_loop()),
             asyncio.ensure_future(READINGS.flush_loop())]
    # refill the 15-minute charts from disk so a restart doesn't blank them
    for dev in reg.devices.values():
        dev.history.extend((round(r[0], 2), *r[1:]) for r in READINGS.recent(dev.id, now() - HISTORY_SECONDS))
    if cloud.enabled:
        tasks.append(asyncio.ensure_future(cloud.poll_loop()))
    if args.demo:
        tasks.append(asyncio.ensure_future(demo_loop(reg)))

    runner = web.AppRunner(make_app(reg, lan, cloud, tasmota), access_log=None, shutdown_timeout=2)
    await runner.setup()
    await web.TCPSite(runner, args.host, args.port).start()
    log.info("dashboard on http://%s:%d", args.host, args.port)
    stop = asyncio.Event()
    for sig in (signal.SIGTERM, signal.SIGHUP):   # Ctrl-C already raises KeyboardInterrupt
        asyncio.get_running_loop().add_signal_handler(sig, stop.set)
    try:
        await stop.wait()
    finally:
        for t in tasks:
            t.cancel()
        READINGS.flush()
        ENERGY.save()
        log.info("data saved, shutting down")
        # never let a stuck socket keep the process alive: everything is already on disk
        cleanups = [lan.stop(), runner.cleanup()] + [s.close() for s in (cloud.session, tasmota.session) if s]
        for c in cleanups:
            try:
                await asyncio.wait_for(c, 5)
            except (asyncio.TimeoutError, Exception) as e:
                log.warning("shutdown: %r", e)


if __name__ == "__main__":
    try:
        asyncio.run(main())
    except KeyboardInterrupt:
        pass
