"""Test build only (#665), never proposed upstream: listen to a GameSir G7 Pro on 3537:6701.

On its dongle in PC mode the G7 Pro is 3537:6701, a "HID-compliant game controller".
Windows' battery report for it is a constant 10 %, XInput says "disconnected", and no
public source documents a battery query for this identity: GameSir Nexus reads the pad
over the Xbox protocol only, and GameSir Connect's fff0:0040 state report belongs to the
G7 Pro 8K family (providers/gamesir.py).

So nothing is sent. Each of the pad's input collections - the gamepad (0001:0005) and
GameSir's fff0:0040 - is opened once and read for LISTEN_S seconds; Diagnostics lists
the report shapes seen and, for the gamepad stream, the byte positions that never
changed (a battery level would sit there, steady while the sticks move).
"""
from __future__ import annotations

import threading
import time
from typing import Dict, List, Optional, Set, Tuple

import hid

from . import hidlist
from .base import hexdump

VID = 0x3537
PID = 0x6701
COLLECTIONS = ((0x0001, 0x0005), (0xFFF0, 0x0040))
LISTEN_S = 120
READ_MS = 500
READ_LEN = 64
KEEP = 12               # different reports kept per collection (the first ones)


class _Listener:
    def __init__(self, label: str, path: bytes) -> None:
        self.label = label
        self.path = path
        self.lock = threading.Lock()
        self.state = "listening"
        self.started = time.monotonic()
        self.count = 0
        self.lengths: Dict[int, int] = {}
        self.kept: List[str] = []
        self.seen: Set[bytes] = set()
        self.first: Dict[Tuple[int, int], bytes] = {}       # (report id, length) -> first frame
        self.changed: Dict[Tuple[int, int], Set[int]] = {}  # offsets that changed
        self.thread = threading.Thread(target=self._run, name=f"gamesir665-{label}", daemon=True)
        self.thread.start()

    def _note(self, frame: bytes) -> None:
        with self.lock:
            self.count += 1
            shape = (frame[0], len(frame))
            self.lengths[len(frame)] = self.lengths.get(len(frame), 0) + 1
            first = self.first.setdefault(shape, frame)
            moved = self.changed.setdefault(shape, set())
            moved.update(i for i, (a, b) in enumerate(zip(first, frame)) if a != b)
            if frame not in self.seen and len(self.kept) < KEEP:
                self.seen.add(frame)
                self.kept.append(f"      +{time.monotonic() - self.started:6.1f}s {hexdump(frame, READ_LEN)}")

    def _run(self) -> None:
        dev = hid.device()
        try:
            dev.open_path(self.path)
        except (OSError, IOError, ValueError) as e:
            with self.lock:
                self.state = f"open failed: {e}"
            return
        try:
            end = time.monotonic() + LISTEN_S
            while time.monotonic() < end:
                r = dev.read(READ_LEN, READ_MS)
                if r:
                    self._note(bytes(r))
            with self.lock:
                self.state = "finished"
        except (OSError, ValueError) as e:
            with self.lock:
                self.state = f"read stopped: {e}"
        finally:
            try:
                dev.close()
            except Exception:
                pass

    def lines(self) -> List[str]:
        with self.lock:
            elapsed = min(time.monotonic() - self.started, LISTEN_S)
            out = [f"    {self.label}: {self.state}, {elapsed:.0f}/{LISTEN_S} s, "
                   f"{self.count} report(s), lengths {dict(sorted(self.lengths.items()))}"]
            for (rid, n), first in sorted(self.first.items()):
                moved = self.changed.get((rid, n), set())
                steady = [f"{i}={first[i]:02x}" for i in range(1, n) if i not in moved]
                out.append(f"      report {rid:02x} ({n} bytes): bytes that never changed: "
                           + (" ".join(steady) if steady else "none"))
            out += self.kept
        return out


_listeners: Dict[Tuple[int, int], _Listener] = {}
_guard = threading.Lock()


def _collections() -> List[dict]:
    try:
        return [d for d in hidlist.enumerate(VID)
                if d.get("product_id") == PID
                and (d.get("usage_page"), d.get("usage")) in COLLECTIONS]
    except (OSError, ValueError):
        return []


def diag_lines() -> List[str]:
    """Start the listeners the first time the pad is present; report what they saw."""
    found = _collections()
    with _guard:
        if not found and not _listeners:
            return []
        for d in found:
            key = (d["usage_page"], d["usage"])
            if key not in _listeners:
                label = f"if{d.get('interface_number')} {key[0]:04x}:{key[1]:04x}"
                _listeners[key] = _Listener(label, d["path"])
        listeners = [_listeners[k] for k in COLLECTIONS if k in _listeners]
    lines = [f"[GameSir 665] {VID:04x}:{PID:04x} listen-only (nothing is sent), "
             f"{len(found)} collection(s) present"]
    for listener in listeners:
        lines += listener.lines()
    return lines


def reset_for_tests() -> Optional[None]:
    with _guard:
        _listeners.clear()
