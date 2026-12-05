"""Jieli 2.4 GHz headset dongles on the DARKRIM frame (ONIKUMA B2, `3634:4155`).

The ONIKUMA B2 dongle ("GAMING HEADSET B2", manufacturer "Jieli Technology") has
the same layout as the DARKRIM SHADOW dongle, which is also a Jieli design: a
64-byte unnumbered vendor mailbox on interface 3, usage FF02:0002 (65 bytes with
the leading report id 0). The DARKRIM reader (``providers/darkrim.py``) uses
the battery GET that BatteryHub tested on hardware; a second public reader of
the same Jieli dongle protocol (yszyszysz233/2.4G-battery-viewer,
``darkrim_proto.py``, verified on a DARKRIM SHADOW) documents the frame as

    FE seq ch 00 sub frag more lenLE payload CRC16

with ``ch`` 0x10 for the dongle side and 0x11 for the headset side, TLV
payloads, and TLV 0x01 carrying the battery. CRC-16/CCITT-FALSE over
``FE..payload``, stored big-endian.

Whether the B2's firmware answers the same frame is not known yet: this reader
is unverified. It sends only battery GETs (TLV 0x01), at most three per poll
and stopping at the first answer:

1. the BatteryHub form DARKRIM uses (``sub 01``, ``more 01``, dongle side);
2. the second source's form (``sub 02``, ``more 00``), dongle side;
3. the second source's form, headset side (``ch 0x11``).

Any CRC-valid frame echoing the sequence is accepted if it carries TLV 0x01;
the value is read as DARKRIM's (bit 7 charging, bits 0..6 percent, 0-100).
Every reply is written to Diagnostics so a silent or different answer can be
told apart. Nothing else (name, EQ, firmware, settings) is asked or written.

Test build 2 (#657): all three GETs went unanswered on the reporter's B2, and
BatteryHub lists this dongle as having no documented battery query. So by
default (``LISTEN_ONLY``) nothing is written at all: the collection is opened
once, read for ``LISTEN_S`` seconds, and every report the dongle sends on its
own is kept for Diagnostics, to see whether the headset pushes its level when
it changes, is switched on or off, or starts charging.
"""
from __future__ import annotations

import threading
import time
from typing import List, Optional, Tuple

import hid

from . import hidlist
from .base import DeviceStatus, Provider, hexdump, log
from .darkrim import crc16

VID = 0x3634
PID = 0x4155
USAGE = (0xFF02, 0x0002)
INTERFACE = 3
REPORT_LEN = 64
TLV_BATTERY = 0x01

CH_DONGLE, CH_HEADSET = 0x10, 0x11
# (label, channel, sub, more) - see the module docstring for the sources
FORMS = (("batteryhub", CH_DONGLE, 0x01, 0x01),
         ("dongle", CH_DONGLE, 0x02, 0x00),
         ("headset", CH_HEADSET, 0x02, 0x00))

DEADLINE_S = 0.8
FLUSH_TIMEOUT_MS = 30
READ_TIMEOUT_MS = 100
KEEP_S = 300            # a level read earlier stays on a greyed icon this long

LISTEN_ONLY = True
LISTEN_S = 180
LISTEN_READ_MS = 500
LISTEN_KEEP = 60        # reports kept for Diagnostics (first ones, then only new shapes)

KEY = "jieli_headset:36344155"
FALLBACK_NAME = "Jieli 2.4 GHz headset"


def make_request(seq: int, channel: int, sub: int, more: int) -> bytes:
    """65 bytes: report id 0, then the battery GET frame, zero padded."""
    frame = bytes([0xFE, seq & 0xFF, channel, 0x00, sub, 0x00, more,
                   0x02, 0x00, TLV_BATTERY, 0x00])
    check = crc16(frame)
    body = frame + bytes([check >> 8, check & 0xFF])
    return bytes([0x00]) + body + bytes(REPORT_LEN - len(body))


def parse_reply(response, seq: int) -> Optional[Tuple[int, bool]]:
    """(percent, charging) from a CRC-valid frame for this sequence, or None."""
    if not response:
        return None
    b = bytes(response)
    if len(b) == REPORT_LEN + 1 and b[0] == 0x00:
        b = b[1:]
    if len(b) < 11 or b[0] != 0xFE or b[1] != (seq & 0xFF):
        return None
    length = b[7] | (b[8] << 8)
    if length < 3 or 9 + length + 2 > len(b):
        return None
    stored = (b[9 + length] << 8) | b[10 + length]
    if crc16(b[:9 + length]) != stored:
        return None
    payload = b[9:9 + length]
    i = 0
    while i + 2 <= len(payload):
        kind, size = payload[i], payload[i + 1]
        value = payload[i + 2:i + 2 + size]
        if len(value) != size:
            return None
        if kind == TLV_BATTERY and size >= 1:
            level = value[0] & 0x7F
            if level > 100:
                return None
            return level, bool(value[0] & 0x80)
        i += 2 + size
    return None


def pick(infos: List[dict]) -> Optional[dict]:
    for d in infos:
        if (d.get("product_id") == PID and d.get("interface_number") == INTERFACE
                and (d.get("usage_page"), d.get("usage")) == USAGE):
            return d
    return None


class JieliHeadsetProvider(Provider):
    name = "jieli_headset"

    def __init__(self):
        self._diag: List[str] = []
        self._sequence = 0
        self._last: Optional[Tuple[int, bool, float]] = None
        self._listener: Optional[threading.Thread] = None
        self._listen_lock = threading.Lock()
        self._listen_log: List[str] = []
        self._listen_seen = set()
        self._listen_count = 0
        self._listen_state = "not started"
        self._listen_started = 0.0

    def _listen(self, path: bytes) -> None:
        """Read-only: open the mailbox, read for LISTEN_S, write nothing."""
        dev = hid.device()
        try:
            dev.open_path(path)
        except (OSError, IOError) as e:
            with self._listen_lock:
                self._listen_state = f"open failed: {e}"
            return
        try:
            end = time.monotonic() + LISTEN_S
            while time.monotonic() < end:
                r = dev.read(REPORT_LEN + 1, LISTEN_READ_MS)
                if not r:
                    continue
                shown = hexdump(r, 40)
                with self._listen_lock:
                    self._listen_count += 1
                    new_shape = shown not in self._listen_seen
                    self._listen_seen.add(shown)
                    if new_shape and len(self._listen_log) < LISTEN_KEEP:
                        at = time.monotonic() - self._listen_started
                        self._listen_log.append(f"    +{at:6.1f}s {shown}")
            with self._listen_lock:
                self._listen_state = "finished"
        except (OSError, ValueError) as e:
            with self._listen_lock:
                self._listen_state = f"read stopped: {e}"
        finally:
            try:
                dev.close()
            except Exception:
                pass

    def _listen_diag(self) -> List[str]:
        with self._listen_lock:
            elapsed = min(time.monotonic() - self._listen_started, LISTEN_S) if self._listener else 0
            lines = [f"  listen-only (nothing is sent): {self._listen_state}, "
                     f"{elapsed:.0f}/{LISTEN_S} s, {self._listen_count} report(s), "
                     f"{len(self._listen_seen)} different"]
            lines += self._listen_log
        return lines

    def _next_sequence(self) -> int:
        self._sequence = self._sequence % 15 + 1
        return self._sequence

    def _query(self, path: bytes) -> Optional[Tuple[int, bool]]:
        dev = hid.device()
        try:
            dev.open_path(path)
        except (OSError, IOError) as e:
            self._diag.append(f"  open: {e}")
            return None
        try:
            for label, channel, sub, more in FORMS:
                for _ in range(4):
                    if not dev.read(REPORT_LEN + 1, FLUSH_TIMEOUT_MS):
                        break
                seq = self._next_sequence()
                dev.write(make_request(seq, channel, sub, more))
                deadline = time.monotonic() + DEADLINE_S
                while time.monotonic() < deadline:
                    r = dev.read(REPORT_LEN + 1, READ_TIMEOUT_MS)
                    if not r:
                        continue
                    self._diag.append(f"  {label} reply: {hexdump(r, 24)}")
                    parsed = parse_reply(r, seq)
                    if parsed is not None:
                        return parsed
                self._diag.append(f"  {label}: no battery answer")
            return None
        except (OSError, ValueError) as e:
            self._diag.append(f"  query: {e}")
            return None
        finally:
            try:
                dev.close()
            except Exception:
                pass

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        try:
            infos = hidlist.enumerate(VID)
        except Exception as e:  # pragma: no cover
            log.warning("hid.enumerate(jieli_headset): %s", e)
            return []
        mine = [d for d in infos if d.get("product_id") == PID]
        if not mine:
            return []
        d = pick(mine)
        if d is None:
            self._diag.append(f"[Jieli] {VID:04x}:{PID:04x} present, no interface {INTERFACE} "
                              f"FF02:0002 collection among {len(mine)}; not queried")
            return []
        name = (d.get("product_string") or "").strip() or FALLBACK_NAME
        self._diag.append(f"[Jieli] {VID:04x}:{PID:04x} '{name}' iface={INTERFACE} ff02:0002 "
                          f"in={d.get('input_report_byte_length')} "
                          f"out={d.get('output_report_byte_length')}")
        if LISTEN_ONLY:
            if self._listener is None:
                self._listen_started = time.monotonic()
                self._listen_state = "listening"
                self._listener = threading.Thread(target=self._listen, args=(d["path"],),
                                                  name="jieli-listen", daemon=True)
                self._listener.start()
            self._diag += self._listen_diag()
            return []
        parsed = self._query(d["path"])
        if parsed is not None:
            level, charging = parsed
            self._last = (level, charging, time.time())
            self._diag.append(f"  -> {level}%" + (" (charging)" if charging else ""))
            return [DeviceStatus(KEY, name, level, charging, True, self.name, kind="headset")]
        if self._last is not None and time.time() - self._last[2] < KEEP_S:
            return [DeviceStatus(KEY, name, self._last[0], False, False, self.name,
                                 kind="headset")]
        return []

    def diagnostics(self) -> List[str]:
        return list(self._diag)
