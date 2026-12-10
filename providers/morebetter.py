"""Mice on the More&Better 2.4 GHz receiver `1ea7:0064` ("2.4G Mouse").

The same receiver ships with many unbranded and budget mice (Oklick 976GW, #611;
Acer PopGo; the SHARKOON vertical mouse it is listed under). It exposes two
collections on interface 0: the mouse itself (`0001:0002`) and a vendor
collection `ffb5:0001` with 8-byte reports, report id `B5`.

One read-only request on the vendor collection returns the mouse's level:

    request  B5 01 00 00 00 00 00 00      (output report, sent as HID SET_REPORT)
    reply    B5 01 01 <percent> ...       (input report)

Only the header is checked; the trailing bytes are left over from earlier
replies. The firmware ignores the request when it is written to the interrupt
OUT pipe, so it goes out with HidD_SetOutputReport, and the read is posted
before the request so a fast reply is not missed. The link has no charging
flag, so `charging_known` is false and charging is never guessed.

Windows reports no report lengths for this collection (#611 diagnostics show
in=0 out=0), so a missing length is treated as unknown, not as too small.

Protocol sources (both MIT, read as references; this code is written for Halo):
- minghao680/mouse-battery-tray `MouseBatteryTray.cs` and README
  ("TX B5 01 00 00 00 00 00 00 -> RX B5 01 01 <%>"),
- SeyanaA/2.4g-device-center `PROTOCOLS.md` section 13 and
  `src/proto_morebetter.cpp` (same frames, SET_REPORT, read posted first).
Nothing is written to the mouse and no setting is changed.
"""
from __future__ import annotations

import ctypes
import sys
from typing import List, Optional

from . import hidlist
from .base import DeviceStatus, Provider, hexdump, log

VID = 0x1EA7
PID = 0x0064
USAGE = (0xFFB5, 0x0001)
REPORT_ID = 0xB5
CMD_BATTERY = 0x01
REPORT_LEN = 8
READ_LEN = 64           # larger than the input report; ReadFile returns one report
KEY = "morebetter:1ea70064"
NAME = "2.4G wireless mouse"

REQUEST = bytes([REPORT_ID, CMD_BATTERY, 0, 0, 0, 0, 0, 0])


def parse_level(reply) -> Optional[int]:
    """The percent from a `B5 01 01 <percent>` reply, or None when it is not one."""
    b = bytes(reply or b"")
    if len(b) < 4:
        return None
    if b[0] != REPORT_ID or b[1] != CMD_BATTERY or b[2] != 0x01:
        return None
    return b[3] if b[3] <= 100 else None


# --------------------------------------------------------------- SET_REPORT path

class _OVERLAPPED(ctypes.Structure):
    _fields_ = [("Internal", ctypes.c_size_t), ("InternalHigh", ctypes.c_size_t),
                ("Offset", ctypes.c_uint32), ("OffsetHigh", ctypes.c_uint32),
                ("hEvent", ctypes.c_void_p)]


_GENERIC_READ_WRITE = 0x80000000 | 0x40000000
_FILE_FLAG_OVERLAPPED = 0x40000000
_ERROR_IO_PENDING = 997


def exchange(path, diag: List[str], first_ms: int = 900, more_ms: int = 150,
             reads: int = 4) -> Optional[bytes]:
    """Post a read, send REQUEST with HidD_SetOutputReport, return the battery reply.

    Up to `reads` input reports are looked at; the first one that parses wins.
    Every read that times out is cancelled and drained before its buffer and
    event are released.
    """
    if sys.platform != "win32":
        return None
    try:
        name = path.decode("utf-8", "ignore") if isinstance(path, (bytes, bytearray)) else str(path)
        k32 = ctypes.WinDLL("kernel32", use_last_error=True)
        hidd = ctypes.WinDLL("hid.dll")
        k32.CreateFileW.argtypes = [ctypes.c_wchar_p, ctypes.c_uint32, ctypes.c_uint32,
                                    ctypes.c_void_p, ctypes.c_uint32, ctypes.c_uint32,
                                    ctypes.c_void_p]
        k32.CreateFileW.restype = ctypes.c_void_p
        k32.ReadFile.argtypes = [ctypes.c_void_p, ctypes.c_void_p, ctypes.c_uint32,
                                 ctypes.POINTER(ctypes.c_uint32),
                                 ctypes.POINTER(_OVERLAPPED)]
        k32.ReadFile.restype = ctypes.c_bool
        k32.CreateEventW.argtypes = [ctypes.c_void_p, ctypes.c_bool, ctypes.c_bool,
                                     ctypes.c_wchar_p]
        k32.CreateEventW.restype = ctypes.c_void_p
        k32.WaitForSingleObject.argtypes = [ctypes.c_void_p, ctypes.c_uint32]
        k32.WaitForSingleObject.restype = ctypes.c_uint32
        k32.GetOverlappedResult.argtypes = [ctypes.c_void_p, ctypes.POINTER(_OVERLAPPED),
                                            ctypes.POINTER(ctypes.c_uint32), ctypes.c_bool]
        k32.GetOverlappedResult.restype = ctypes.c_bool
        k32.CancelIoEx.argtypes = [ctypes.c_void_p, ctypes.POINTER(_OVERLAPPED)]
        k32.CancelIoEx.restype = ctypes.c_bool
        k32.CloseHandle.argtypes = [ctypes.c_void_p]
        k32.CloseHandle.restype = ctypes.c_bool
        hidd.HidD_SetOutputReport.argtypes = [ctypes.c_void_p, ctypes.c_void_p, ctypes.c_uint32]
        hidd.HidD_SetOutputReport.restype = ctypes.c_bool
        handle = k32.CreateFileW(name, _GENERIC_READ_WRITE, 3, None, 3,
                                 _FILE_FLAG_OVERLAPPED, None)
        if not handle or handle == ctypes.c_void_p(-1).value:
            diag.append(f"  open: error {ctypes.get_last_error()}")
            return None
    except Exception as e:
        diag.append(f"  open: {e}")
        return None
    try:
        sent = False
        for attempt in range(reads):
            event = k32.CreateEventW(None, True, False, None)
            if not event:
                return None
            try:
                ov = _OVERLAPPED()
                ov.hEvent = ctypes.c_void_p(event)
                out = (ctypes.c_ubyte * READ_LEN)()
                got = ctypes.c_uint32()
                done = k32.ReadFile(ctypes.c_void_p(handle), out, READ_LEN,
                                    ctypes.byref(got), ctypes.byref(ov))
                if not done and ctypes.get_last_error() != _ERROR_IO_PENDING:
                    diag.append(f"  read: error {ctypes.get_last_error()}")
                    return None
                if not sent:
                    buf = (ctypes.c_ubyte * REPORT_LEN).from_buffer_copy(REQUEST)
                    ok = hidd.HidD_SetOutputReport(ctypes.c_void_p(handle), buf, REPORT_LEN)
                    sent = True
                    if not ok:
                        diag.append("  request: refused by the receiver")
                        if not done:
                            k32.CancelIoEx(ctypes.c_void_p(handle), ctypes.byref(ov))
                            k32.GetOverlappedResult(ctypes.c_void_p(handle), ctypes.byref(ov),
                                                    ctypes.byref(got), True)
                        return None
                if not done:
                    wait_ms = first_ms if attempt == 0 else more_ms
                    if k32.WaitForSingleObject(ctypes.c_void_p(event), wait_ms) != 0:
                        k32.CancelIoEx(ctypes.c_void_p(handle), ctypes.byref(ov))
                        # The cancelled read still completes into `ov` and `out`;
                        # wait for it before both are freed.
                        k32.GetOverlappedResult(ctypes.c_void_p(handle), ctypes.byref(ov),
                                                ctypes.byref(got), True)
                        diag.append("  reply: none (mouse asleep or off?)")
                        return None
                    if not k32.GetOverlappedResult(ctypes.c_void_p(handle), ctypes.byref(ov),
                                                   ctypes.byref(got), False):
                        continue
                data = bytes(out[:got.value])
                diag.append(f"  reply: {hexdump(data, 8)}")
                if parse_level(data) is not None:
                    return data
            finally:
                try:
                    k32.CloseHandle(ctypes.c_void_p(event))
                except Exception:
                    pass
        return None
    except Exception as e:
        diag.append(f"  query: {e}")
        return None
    finally:
        try:
            k32.CloseHandle(ctypes.c_void_p(handle))
        except Exception:
            pass


class MoreBetterProvider(Provider):
    name = "morebetter"

    def __init__(self, probe=None):
        self._diag: List[str] = []
        # #611 probe build only: the packaged app logs every receiver answer to
        # probe611.txt next to HaloBattery.exe (not when run from source or tests).
        if probe is None and sys.platform == "win32" and getattr(sys, "frozen", False):
            from .morebetter_probe import Probe
            probe = Probe()
        self._probe = probe

    @staticmethod
    def _pick(infos: List[dict]) -> Optional[dict]:
        for d in infos:
            if d.get("product_id") != PID:
                continue
            # No length check: Windows reports none for this collection (#611).
            if (d.get("usage_page"), d.get("usage")) == USAGE:
                return d
        return None

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        try:
            infos = hidlist.enumerate(VID)
        except Exception as e:  # pragma: no cover
            log.warning("hid.enumerate(morebetter): %s", e)
            return []
        d = self._pick(infos)
        if d is None:
            return []
        self._diag.append(f"[More&Better] pid={PID:04x} iface={d.get('interface_number')} "
                          f"{USAGE[0]:04x}:{USAGE[1]:04x}")
        level = parse_level(exchange(d["path"], self._diag))
        if self._probe is not None:
            try:
                self._probe.run(d["path"])
                self._diag.extend(self._probe.summary())
            except Exception as e:  # the probe never stops the reading
                self._diag.append(f"[Probe #611] {e}")
        if level is None:
            return []
        self._diag.append(f"  -> {level}%")
        return [DeviceStatus(KEY, NAME, level, False, True, "morebetter",
                             kind="mouse", charging_known=False)]

    def diagnostics(self) -> List[str]:
        return list(self._diag)
