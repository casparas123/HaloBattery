"""AULA F108 Pro on its 2.4 GHz receiver, using a 33-byte Windows HID report.

Battery request and additive checksum from meitar/aula-driver,
Sources/AulaKit/Hardware/WirelessAulaDevice.swift lines 82-95 and 174-185:
https://github.com/meitar/aula-driver/blob/985df39f8224d6f031aeafdacf1a6328f458600f/Sources/AulaKit/Hardware/WirelessAulaDevice.swift#L82-L95

On Windows, interface 3 (FF60:0061) answered `00 20 01 00 21 ... 42`
when the keyboard screen showed 33%. The capture puts the level at index 4
including report ID 0, followed by padding and the additive checksum. The
charging field is unknown.

The AULA S75 Pro's dongle uses the same ids with the product string
"2.4G Dongle" and answers the same request (#705). Source:
euriconicacio/aula-s75-macos (MIT), docs/PROTOCOL.md "Read the battery" and
src/aula-s75.c rf_battery(), checked on a real S75 Pro: 32-byte output and
input reports on FF60:0061, `20 01 00 .. 21` out, `20 01 00 <percent>` back;
0 means no reading, and the level is only reported over 2.4 GHz. The dongle
also lists FF59:0061, which is required before anything is written, since
05AC:024F is a copy of Apple's id that other boards use too. Neither that
source nor livvaa/AulaToolkit (GPL, reference only) checks a reply checksum,
so for the S75 Pro the checksum is logged, not required.
"""
from __future__ import annotations

import hashlib
from typing import List, Optional, Sequence

try:
    import hid
except ImportError:              # pragma: no cover
    hid = None

from . import hidlist
from .base import DeviceStatus, Provider, hexdump, log

VID, PID = 0x05AC, 0x024F
PRODUCT = "F108Pro Dongle"
NAME = "AULA F108 Pro"
INTERFACE = 3
USAGE_PAGE, USAGE = 0xFF60, 0x0061
REPORT_LEN = 33
COMMAND = (0x20, 0x01)
READ_ATTEMPTS, READ_MS = 4, 150
S75_PRODUCT = "2.4G Dongle"
S75_NAME = "AULA S75 Pro"
S75_SIBLING = (0xFF59, 0x0061)    # the S75 dongle's second vendor collection (#705)


def make_request() -> bytes:
    """Report ID 0, the battery command, zero padding and its checksum."""
    return bytes((0, *COMMAND)) + bytes(REPORT_LEN - 4) + bytes((sum(COMMAND),))


def parse_reply(report: Optional[Sequence[int]]) -> Optional[int]:
    if not report:
        return None
    if any(type(value) is not int or not 0 <= value <= 255 for value in report):
        return None
    # hidapi can strip the zero report ID from the input buffer.
    if len(report) == REPORT_LEN and report[0] == 0:
        report = report[1:]
    if len(report) != REPORT_LEN - 1 or tuple(report[:3]) != (*COMMAND, 0):
        return None
    level = report[3]
    if 0 <= level <= 100 and (sum(report[:-1]) & 0xFF) == report[-1]:
        return level
    return None


def parse_s75_reply(report: Optional[Sequence[int]]) -> Optional[int]:
    """Level from an S75 Pro reply; 0 (no reading) and >100 are not a level."""
    if not report:
        return None
    if any(type(value) is not int or not 0 <= value <= 255 for value in report):
        return None
    if len(report) == REPORT_LEN and report[0] == 0:
        report = report[1:]
    if len(report) < 4 or tuple(report[:3]) != (*COMMAND, 0):
        return None
    level = report[3]
    return level if 1 <= level <= 100 else None


def checksum_ok(report: Sequence[int]) -> bool:
    if len(report) == REPORT_LEN and report[0] == 0:
        report = report[1:]
    return len(report) == REPORT_LEN - 1 and (sum(report[:-1]) & 0xFF) == report[-1]


def receiver_path(path) -> Optional[bytes]:
    """Normalize a Windows collection path, without using an optional serial."""
    if isinstance(path, bytes):
        try:
            path = path.decode("utf-8")
        except UnicodeError:
            return None
    if not isinstance(path, str) or not path or "\0" in path:
        return None
    try:
        return path.casefold().encode("utf-8")
    except UnicodeError:
        return None


class AulaF108Provider(Provider):
    name = "aula_f108"

    def __init__(self):
        self._diag: List[str] = []
        self._legacy_aliases = {}

    def legacy_key_aliases(self):
        """Cached metadata only; never guess which of two receivers had the old key."""
        return dict(self._legacy_aliases)

    def _read(self, path, parser=parse_reply) -> Optional[int]:
        dev = hid.device()
        try:
            dev.open_path(path)
            metadata = getattr(dev, "get_report_lengths", None)
            expected_write = REPORT_LEN
            if metadata is not None and not callable(metadata):
                self._diag.append("  invalid report metadata; not querying")
                return None
            if callable(metadata):
                caps = metadata()
                if (not isinstance(caps, dict)
                        or any(type(caps.get(kind)) is not int or caps[kind] < REPORT_LEN
                               for kind in ("input", "output"))):
                    self._diag.append("  incompatible report contract; not querying")
                    return None
                # Native write pads to the collection's largest output report;
                # its successful byte count can exceed this canonical 33-byte query.
                expected_write = caps["output"]
            sent = dev.write(make_request())
            if type(sent) is not int or sent != expected_write:
                self._diag.append("  battery request was not written in full")
                return None
            for _ in range(READ_ATTEMPTS):
                reply = dev.read(REPORT_LEN, READ_MS)
                level = parser(reply)
                if level is not None:
                    note = "" if parser is parse_reply else (
                        ", checksum ok" if checksum_ok(list(reply)) else ", no checksum")
                    self._diag.append(f"  {hexdump(reply, REPORT_LEN)} -> {level}%{note}")
                    return level
                if reply:
                    self._diag.append(f"  ignored reply: {hexdump(reply, REPORT_LEN)}")
            self._diag.append("  no valid battery reply")
        except (OSError, ValueError) as e:
            self._diag.append(f"  HID I/O: {e}")
        finally:
            try:
                dev.close()
            except (OSError, ValueError):
                pass
        return None

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        self._legacy_aliases = {}
        if hid is None:
            return []
        try:
            infos = hidlist.enumerate(VID)
        except (OSError, ValueError) as e:  # pragma: no cover
            log.warning("hid.enumerate(aula_f108): %s", e)
            return []

        def ours(d, product_name):
            product = d.get("product_string")
            return (d.get("vendor_id") == VID and d.get("product_id") == PID
                    and isinstance(product, str)
                    and product.strip().casefold() == product_name.casefold())

        eligible = {}
        s75 = {}
        s75_sibling = any(ours(d, S75_PRODUCT)
                          and (d.get("usage_page"), d.get("usage")) == S75_SIBLING
                          for d in infos)
        for d in infos:
            if (d.get("interface_number") != INTERFACE
                    or (d.get("usage_page"), d.get("usage")) != (USAGE_PAGE, USAGE)):
                continue
            path = receiver_path(d.get("path"))
            if path is None:
                continue
            if ours(d, PRODUCT):
                eligible.setdefault(path, d)
            elif ours(d, S75_PRODUCT) and s75_sibling:
                s75.setdefault(path, d)
        out = []
        for path, d in sorted(s75.items()):
            self._diag.append(f"[AULA] {S75_NAME} {VID:04x}:{PID:04x} iface={INTERFACE} "
                              f"{USAGE_PAGE:04x}:{USAGE:04x}")
            level = self._read(d["path"], parse_s75_reply)
            if level is not None:
                key = f"aula_s75pro:{PID:04x}:" + hashlib.sha256(b"path:" + path).hexdigest()
                out.append(DeviceStatus(key, S75_NAME, level, source=self.name,
                                        kind="keyboard", charging_known=False))
        for path, d in sorted(eligible.items()):
            self._diag.append(f"[AULA] {NAME} {VID:04x}:{PID:04x} iface={INTERFACE} "
                              f"{USAGE_PAGE:04x}:{USAGE:04x}")
            level = self._read(d["path"])
            if level is not None:
                key = f"aula_f108:{PID:04x}:" + hashlib.sha256(b"path:" + path).hexdigest()
                out.append(DeviceStatus(key, NAME, level, source=self.name,
                                        kind="keyboard", charging_known=False))
        # Count eligible receivers, not just successful reads: a silent sibling
        # makes the historical shared key ambiguous too.
        f108 = [s for s in out if s.key.startswith("aula_f108:")]
        if len(eligible) == 1 and len(f108) == 1:
            self._legacy_aliases[f"aula_f108:{PID:04x}"] = f108[0].key
        return out

    def diagnostics(self) -> List[str]:
        return list(self._diag)
