"""HUAWEI FreeBuds Pro 5: left, right and case levels over Huawei's private SPP channel.

Windows publishes one Bluetooth battery level for these earbuds. The earbuds also
answer Huawei's own control protocol on a Bluetooth Classic SPP/RFCOMM channel
(channel 1 on the FreeBuds Pro 5), which reports each earbud and the charging case.

Frame (big-endian, CRC-16/XMODEM over everything before the CRC):

    5A <len:2> 00 <command:2> <TLV...> <crc:2>      len = 1 + 2 + len(TLVs)

The only request sent is GET_BATTERY, command 0x0108, asking for parameters 1, 2
and 3 with empty values:

    5A 00 09 00 01 08 01 00 02 00 03 00 FB B9

The reply (or a 0x0127 battery notification, which some firmware sends instead)
carries parameter 1 = the overall level, parameter 2 = left, right, case (0..100
each) and parameter 3 = charging flags, in the same order where three are given.
The flag order is the source's reading of two captures, not a confirmed layout.

Protocol source: hrbtnog/freebuds-client (MIT), docs/PROTOCOL.md and
src/freebuds/core/protocol.py, validated on a FreeBuds Pro 5 (BTFT0023, firmware
HarmonyOS 7.0.0.350) on channel 1, including the battery capture used in the tests.
Cross-checked with melianmiko/OpenFreebuds (GPL-3.0; protocol reference only),
which supports the Pro 5 from v0.18.

Kept short and rare on purpose, because only one app can hold this channel at a
time in practice: a connection is only made to earbuds Windows reports as
connected to this PC (taken from the Bluetooth provider's last snapshot), at most
once per ``SESSION_EVERY_S``, and it is closed again right after the one answer.
Nothing is written to the earbuds besides that request. Between sessions the last
reading is shown. The earbud icon shows the lower of the two earbuds; the case is
an entry of its own. Windows' own single-level Bluetooth copy is then dropped by
the usual duplicate rule (same name).
"""
from __future__ import annotations

import re
import socket
import time
from typing import Dict, List, Optional, Tuple

from . import bluetooth
from .base import DeviceStatus, Provider, hexdump

NAME_PATTERN = re.compile(r"freebuds\s*pro\s*5\b", re.IGNORECASE)
CHANNEL = 1
CMD_BATTERY = 0x0108
CMD_BATTERY_NOTIFY = 0x0127
CONNECT_TIMEOUT_S = 6.0
REPLY_WAIT_S = 3.0
SESSION_EVERY_S = 300.0
MAX_FRAME = 1024


def crc16_xmodem(data: bytes) -> int:
    crc = 0
    for byte in data:
        crc ^= byte << 8
        for _ in range(8):
            crc = ((crc << 1) ^ 0x1021) & 0xFFFF if crc & 0x8000 else (crc << 1) & 0xFFFF
    return crc


def encode_frame(command: int, params: List[Tuple[int, bytes]]) -> bytes:
    body = command.to_bytes(2, "big") + b"".join(bytes([k, len(v)]) + v for k, v in params)
    head = bytes([0x5A]) + (len(body) + 1).to_bytes(2, "big") + b"\x00"
    frame = head + body
    return frame + crc16_xmodem(frame).to_bytes(2, "big")


BATTERY_REQUEST = encode_frame(CMD_BATTERY, [(1, b""), (2, b""), (3, b"")])


def split_frames(buf: bytes) -> Tuple[List[Tuple[int, Dict[int, bytes]]], bytes]:
    """Complete CRC-valid frames as (command, {param: value}), and the unread rest."""
    frames = []
    while True:
        start = buf.find(b"\x5A")
        if start < 0:
            return frames, b""
        buf = buf[start:]
        if len(buf) < 6:
            return frames, buf
        length = int.from_bytes(buf[1:3], "big")
        total = length + 5
        if buf[3] != 0x00 or length < 3 or total > MAX_FRAME:
            buf = buf[1:]                       # not a frame start: look for the next 5A
            continue
        if len(buf) < total:
            return frames, buf
        frame, buf = buf[:total], buf[total:]
        if crc16_xmodem(frame[:-2]) != int.from_bytes(frame[-2:], "big"):
            continue
        command = int.from_bytes(frame[4:6], "big")
        params: Dict[int, bytes] = {}
        tlv, i = frame[6:-2], 0
        ok = True
        while i < len(tlv):
            if i + 2 > len(tlv) or i + 2 + tlv[i + 1] > len(tlv):
                ok = False
                break
            params[tlv[i]] = tlv[i + 2:i + 2 + tlv[i + 1]]
            i += 2 + tlv[i + 1]
        if ok:
            frames.append((command, params))


def parse_battery(params: Dict[int, bytes]) -> Optional[dict]:
    """{"left", "right", "case", "global", "flags"} from a battery frame, or None."""
    trio = params.get(2, b"")
    overall = params.get(1, b"")
    if len(trio) != 3 and len(overall) != 1:
        return None
    left, right, case = (trio[0], trio[1], trio[2]) if len(trio) == 3 else (None, None, None)
    out = {"left": left, "right": right, "case": case,
           "global": overall[0] if len(overall) == 1 else None,
           "flags": bytes(params.get(3, b""))}
    for k in ("left", "right", "case", "global"):
        if out[k] is not None and out[k] > 100:
            out[k] = None
    return out


def buds_level(b: dict) -> Optional[int]:
    """The lower earbud; an earbud reported as 0 next to a live one is taken as absent."""
    pair = [v for v in (b["left"], b["right"]) if v is not None]
    live = [v for v in pair if v > 0]
    if live:
        return min(live)
    return b["global"] if b["global"] is not None else (min(pair) if pair else None)


def _colon_mac(mac: str) -> str:
    return ":".join(mac[i:i + 2] for i in range(0, 12, 2))


class HuaweiBudsProvider(Provider):
    name = "huawei_buds"

    def __init__(self, clock=time.monotonic):
        self._clock = clock
        self._diag: List[str] = []
        self._last: Dict[str, Tuple[dict, float]] = {}      # mac -> (battery, read at)
        self._tried: Dict[str, float] = {}                 # mac -> last session start

    def _session(self, mac: str) -> Optional[dict]:
        if not (hasattr(socket, "AF_BLUETOOTH") and hasattr(socket, "BTPROTO_RFCOMM")):
            self._diag.append("  no Bluetooth socket support in this Python")
            return None
        sock = socket.socket(socket.AF_BLUETOOTH, socket.SOCK_STREAM, socket.BTPROTO_RFCOMM)
        try:
            sock.settimeout(CONNECT_TIMEOUT_S)
            sock.connect((_colon_mac(mac), CHANNEL))
            sock.sendall(BATTERY_REQUEST)
            self._diag.append(f"  channel {CHANNEL} open, sent {hexdump(BATTERY_REQUEST, 16)}")
            buf, deadline = b"", self._clock() + REPLY_WAIT_S
            while self._clock() < deadline:
                sock.settimeout(max(0.1, deadline - self._clock()))
                try:
                    chunk = sock.recv(512)
                except socket.timeout:
                    break
                if not chunk:
                    break
                buf += chunk
                frames, buf = split_frames(buf)
                for command, params in frames:
                    if command in (CMD_BATTERY, CMD_BATTERY_NOTIFY):
                        b = parse_battery(params)
                        self._diag.append(f"  reply {command:04x}: "
                                          + " ".join(f"{k}={v.hex()}" for k, v in params.items()))
                        if b is not None:
                            return b
                    else:
                        self._diag.append(f"  other frame {command:04x} ignored")
            self._diag.append("  no battery reply" + (f" (unread {hexdump(buf, 16)})" if buf else ""))
            return None
        except OSError as e:
            self._diag.append(f"  channel {CHANNEL}: {type(e).__name__}: {str(e)[:120]}")
            return None
        finally:
            try:
                sock.close()
            except OSError:
                pass

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        connected = bluetooth.connected_devices()
        mine = {mac: name for mac, name in connected.items() if NAME_PATTERN.search(name or "")}
        for mac in list(self._last):
            if mac not in mine:
                self._last.pop(mac, None)       # gone from this PC: no icon of ours
        out: List[DeviceStatus] = []
        now = self._clock()
        for mac, name in sorted(mine.items()):
            self._diag.append(f"[HUAWEI FreeBuds] {name} ({mac})")
            if now - self._tried.get(mac, -SESSION_EVERY_S) >= SESSION_EVERY_S:
                self._tried[mac] = now
                b = self._session(mac)
                if b is not None:
                    self._last[mac] = (b, now)
            else:
                self._diag.append(f"  next read in {SESSION_EVERY_S - (now - self._tried[mac]):.0f} s")
            if mac not in self._last:
                continue
            b, _at = self._last[mac]
            flags = b["flags"]
            self._diag.append(f"  left {b['left']}%, right {b['right']}%, case {b['case']}%, "
                              f"overall {b['global']}%, flags {flags.hex() or '-'}")
            level = buds_level(b)
            if level is not None:
                buds_charging = len(flags) == 3 and bool(flags[0] or flags[1])
                out.append(DeviceStatus(f"huawei:{mac}", name, level, buds_charging, True,
                                        self.name, kind="headset",
                                        charging_known=len(flags) == 3))
            if b["case"] is not None and b["case"] > 0:
                out.append(DeviceStatus(f"huawei:{mac}:case", f"{name} case", b["case"],
                                        len(flags) == 3 and bool(flags[2]), True, self.name,
                                        kind="headset", charging_known=len(flags) == 3))
        if not mine:
            self._diag.append("[HUAWEI FreeBuds] no FreeBuds Pro 5 connected to this PC")
        return out

    def diagnostics(self) -> List[str]:
        return list(self._diag)
