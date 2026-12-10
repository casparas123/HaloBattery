"""#611 probe build only: log what the More&Better receiver (`1ea7:0064`) answers, over hours.

Test build 1 read `B5 01 01 38 ...` = 56 % on the Oklick 976GW, and it stayed 56 % for a
whole day of charging, use and restarts. Three open-source projects that use the same
command report the same: minghao680/mouse-battery-tray (README, "may stay frozen, one
case stuck at 56%"), SeyanaA/2.4g-device-center (PROTOCOLS.md section 13) and
ksanjeev284/acer-popgo-companion (docs/PROTOCOL_MAP.md, "often stuck ... 56"). This build
keeps the reader as it is and, next to it, writes every answer to `probe611.txt` so we can
see whether ANY byte follows the charge.

Only read requests that those projects document are sent; nothing is written to the
mouse's settings:

- `B5 01 00 ..` battery/status (minghao README, SeyanaA section 13, PopGo CMD 0x01), every
  minute;
- `B5 04 00 ..` "state" (PopGo PROTOCOL_MAP, CMD 0x04: `[B5, 04, 1, 0, ...]`), every 5 min;
- `B5 02 00 ..` and `B5 05 00 ..` the two memory banks (PopGo research/deep_probe.py: each
  streams 64 packets `[B5, cmd, offset, 4, d0..d3]`), every 5 min;
- only if bank 05 does not stream: `B5 05 <addr> 04 ..` one address at a time (minghao
  README: "read chip RAM"), a bounded number per round.

Requests go out with HidD_SetOutputReport (the receiver ignores interrupt OUT writes), a
read is posted first, and every read that times out is cancelled and drained before its
buffer is freed - the same rules as `morebetter.exchange`.
"""
from __future__ import annotations

import ctypes
import os
import sys
import time
from typing import Any, Callable, Dict, List, Optional, Tuple

from .base import log

REPORT_ID = 0xB5
REPORT_LEN = 8
READ_LEN = 64
STATUS_EVERY_S = 60.0
DUMP_EVERY_S = 300.0
RAM_BUDGET_S = 6.0          # per round, for the one-address fallback
MAX_FILE_BYTES = 8 * 1024 * 1024
FILE_NAME = "probe611.txt"


def request(cmd: int, a: int = 0, b: int = 0) -> bytes:
    return bytes([REPORT_ID, cmd, a, b, 0, 0, 0, 0])


STATUS = request(0x01)
STATE = request(0x04)
BANK_A = request(0x02)
BANK_B = request(0x05)


def ram_request(addr: int) -> bytes:
    return request(0x05, addr & 0xFF, 0x04)


def reconstruct(cmd: int, reports: List[bytes]) -> Tuple[bytes, int]:
    """A 256-byte image from `[B5, cmd, offset, size, data...]` packets, and how many fitted."""
    blob = bytearray(256)
    used = 0
    for r in reports:
        if len(r) < 5 or r[0] != REPORT_ID or r[1] != cmd:
            continue
        off, size = r[2], min(r[3], 4)
        data = r[4:4 + size]
        if size and off + len(data) <= len(blob):
            blob[off:off + len(data)] = data
            used += 1
    return bytes(blob), used


def changed_offsets(images: List[bytes]) -> List[int]:
    """Offsets whose byte is not the same in every image."""
    if len(images) < 2:
        return []
    return [i for i in range(len(images[0])) if len({img[i] for img in images}) > 1]


def default_folder() -> str:
    if getattr(sys, "frozen", False):
        return os.path.dirname(os.path.abspath(sys.executable))
    return os.getcwd()


class _OVERLAPPED(ctypes.Structure):
    _fields_ = [("Internal", ctypes.c_size_t), ("InternalHigh", ctypes.c_size_t),
                ("Offset", ctypes.c_uint32), ("OffsetHigh", ctypes.c_uint32),
                ("hEvent", ctypes.c_void_p)]


class _Win:
    """kernel32/hid.dll with the signatures the exchanges need."""

    def __init__(self):
        k32 = ctypes.WinDLL("kernel32", use_last_error=True)
        hidd = ctypes.WinDLL("hid.dll")
        k32.CreateFileW.argtypes = [ctypes.c_wchar_p, ctypes.c_uint32, ctypes.c_uint32,
                                    ctypes.c_void_p, ctypes.c_uint32, ctypes.c_uint32,
                                    ctypes.c_void_p]
        k32.CreateFileW.restype = ctypes.c_void_p
        k32.ReadFile.argtypes = [ctypes.c_void_p, ctypes.c_void_p, ctypes.c_uint32,
                                 ctypes.POINTER(ctypes.c_uint32), ctypes.POINTER(_OVERLAPPED)]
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
        self.k32, self.hidd = k32, hidd


class Session:
    """One open handle on the vendor collection for a round of requests."""

    def __init__(self, path):
        self.win = _Win()
        name = path.decode("utf-8", "ignore") if isinstance(path, (bytes, bytearray)) else str(path)
        h = self.win.k32.CreateFileW(name, 0x80000000 | 0x40000000, 3, None, 3, 0x40000000, None)
        if not h or h == ctypes.c_void_p(-1).value:
            raise OSError(f"open: error {ctypes.get_last_error()}")
        self.handle = h

    def close(self):
        try:
            self.win.k32.CloseHandle(ctypes.c_void_p(self.handle))
        except Exception:
            pass

    def transact(self, frame: bytes, first_ms: int = 900, more_ms: int = 150,
                 max_reports: int = 80) -> Tuple[bool, List[bytes]]:
        """Post a read, send `frame`, collect input reports until a gap of `more_ms`.

        Returns (sent, reports). Every read still pending at the end is cancelled and
        drained before its buffer and event are released.
        """
        k32, hidd, handle = self.win.k32, self.win.hidd, ctypes.c_void_p(self.handle)
        reports: List[bytes] = []
        sent = False
        for attempt in range(max_reports + 1):
            event = k32.CreateEventW(None, True, False, None)
            if not event:
                break
            try:
                ov = _OVERLAPPED()
                ov.hEvent = ctypes.c_void_p(event)
                out = (ctypes.c_ubyte * READ_LEN)()
                got = ctypes.c_uint32()
                done = k32.ReadFile(handle, out, READ_LEN, ctypes.byref(got), ctypes.byref(ov))
                if not done and ctypes.get_last_error() != 997:
                    break
                if not sent:
                    buf = (ctypes.c_ubyte * REPORT_LEN).from_buffer_copy(frame)
                    sent = bool(hidd.HidD_SetOutputReport(handle, buf, REPORT_LEN))
                    if not sent:
                        if not done:
                            k32.CancelIoEx(handle, ctypes.byref(ov))
                            k32.GetOverlappedResult(handle, ctypes.byref(ov), ctypes.byref(got), True)
                        return False, reports
                if not done:
                    wait_ms = first_ms if attempt == 0 else more_ms
                    if k32.WaitForSingleObject(ctypes.c_void_p(event), wait_ms) != 0:
                        k32.CancelIoEx(handle, ctypes.byref(ov))
                        k32.GetOverlappedResult(handle, ctypes.byref(ov), ctypes.byref(got), True)
                        break
                    if not k32.GetOverlappedResult(handle, ctypes.byref(ov), ctypes.byref(got), False):
                        continue
                reports.append(bytes(out[:got.value]))
            finally:
                try:
                    k32.CloseHandle(ctypes.c_void_p(event))
                except Exception:
                    pass
        return sent, reports


def _hex(data: bytes) -> str:
    return " ".join(f"{b:02x}" for b in data)


class Probe:
    """Keeps the timing, the log file and a short summary for Diagnostics."""

    def __init__(self, folder: Optional[str] = None, clock: Callable[[], float] = time.monotonic,
                 wall: Callable[[], float] = time.time,
                 opener: Callable[[object], Any] = Session):
        self.folder = folder
        self.clock, self.wall, self.opener = clock, wall, opener
        self.next_status = 0.0
        self.next_dump = 0.0
        self.ram_cursor = 0
        self.ram_image = bytearray(256)
        self.statuses: List[bytes] = []
        self.images: Dict[str, List[bytes]] = {"02": [], "05": [], "ram": []}
        self.bank_streams: Dict[str, int] = {}
        self.file: Optional[str] = None
        self.file_error: Optional[str] = None
        self.lines_written = 0

    # ---------------------------------------------------------------- file
    def _write(self, text: str) -> None:
        stamp = time.strftime("%Y-%m-%d %H:%M:%S", time.localtime(self.wall()))
        line = f"{stamp} {text}\n"
        for folder in [self.folder or default_folder(),
                       os.path.join(os.environ.get("APPDATA", os.path.expanduser("~")), "HaloBattery")]:
            path = os.path.join(folder, FILE_NAME)
            try:
                if os.path.exists(path) and os.path.getsize(path) > MAX_FILE_BYTES:
                    self.file_error = "file is full (8 MB); logging stopped"
                    return
                os.makedirs(folder, exist_ok=True)
                with open(path, "a", encoding="utf-8") as fh:
                    fh.write(line)
                self.file, self.file_error = path, None
                self.lines_written += 1
                return
            except OSError as e:
                self.file_error = f"{path}: {e}"
        log.warning("probe611: cannot write the log: %s", self.file_error)

    # ---------------------------------------------------------------- rounds
    def run(self, path) -> None:
        now = self.clock()
        if now < self.next_status:
            return
        self.next_status = now + STATUS_EVERY_S
        dump = now >= self.next_dump
        if dump:
            self.next_dump = now + DUMP_EVERY_S
        try:
            session = self.opener(path)
        except Exception as e:
            self._write(f"open failed: {e}")
            return
        try:
            sent, reps = session.transact(STATUS)
            first = next((r for r in reps if len(r) >= 4 and r[0] == REPORT_ID and r[1] == 0x01), None)
            if first is not None:
                self.statuses.append(first[:REPORT_LEN])
            self._write(f"01 sent={int(sent)} n={len(reps)} " + " | ".join(_hex(r[:REPORT_LEN]) for r in reps))
            if dump:
                self._dump(session)
        except Exception as e:
            self._write(f"error: {e}")
        finally:
            session.close()

    def _dump(self, session) -> None:
        sent, reps = session.transact(STATE)
        self._write(f"04 sent={int(sent)} n={len(reps)} " + " | ".join(_hex(r[:REPORT_LEN]) for r in reps))
        for key, cmd, frame in (("02", 0x02, BANK_A), ("05", 0x05, BANK_B)):
            sent, reps = session.transact(frame, first_ms=900, more_ms=250)
            image, used = reconstruct(cmd, reps)
            self.bank_streams[key] = used
            if used:
                self.images[key].append(image)
            self._write(f"bank{key} sent={int(sent)} n={len(reps)} used={used} {image.hex()}")
        if self.bank_streams.get("05", 0) >= 8:
            return
        # Bank 05 did not stream: read it one address at a time, a slice per round.
        start = self.clock()
        while self.clock() - start < RAM_BUDGET_S:
            addr = self.ram_cursor
            sent, reps = session.transact(ram_request(addr), first_ms=250, more_ms=60, max_reports=4)
            reply = next((r for r in reps if len(r) >= 8 and r[0] == REPORT_ID and r[1] == 0x05
                          and r[2] == addr), None)
            self._write(f"ram {addr:02x} sent={int(sent)} n={len(reps)} "
                        + (_hex(reply[:REPORT_LEN]) if reply else "-"))
            if reply is not None:
                self.ram_image[addr:addr + 4] = reply[4:8]
            self.ram_cursor = (addr + 4) % 256
            if self.ram_cursor == 0:
                self.images["ram"].append(bytes(self.ram_image))
                break

    # ---------------------------------------------------------------- summary
    def summary(self) -> List[str]:
        lines = ["[Probe #611] log: " + (self.file or "not written yet")
                 + (f" ({self.file_error})" if self.file_error else "")]
        levels = sorted({s[3] for s in self.statuses})
        lines.append(f"  01 answers: {len(self.statuses)}, distinct: {len({bytes(s) for s in self.statuses})}, "
                     f"byte 3 values: {levels[:12]}")
        for key in ("02", "05", "ram"):
            imgs = self.images[key]
            if imgs:
                moved = changed_offsets(imgs)
                lines.append(f"  {key}: {len(imgs)} image(s), offsets that changed: "
                             + (" ".join(f"{o:02x}" for o in moved[:40]) or "none"))
        if self.bank_streams:
            lines.append("  bank packets last round: "
                         + ", ".join(f"{k}={v}" for k, v in sorted(self.bank_streams.items())))
        return lines
