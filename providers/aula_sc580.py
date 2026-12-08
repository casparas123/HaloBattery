"""AULA SC580 / SC580X mouse on its 2.4 GHz receiver (089D:062F) or USB cable (088D:062E).

The mouse's vendor collection is usage page 0xFF02, usage 0x0000, with 33-byte input and
output reports (report id 0 plus a 32-byte payload). One read-only command, 0x30
GetDeviceInfo, returns the mouse's model code, charge state, level and an online flag:

    request  30 00 01 00  00 .. 00  <checksum>          payload, 32 bytes
    reply    30 <status> 01 <len>  4d 31 33 37  <fw lo> <fw hi> <sensor> <?>
             <charge state> <percent> <online>  .. <checksum>

The checksum is the sum of payload bytes 4..30, mod 256. Status 0 is success; 2 means the
mouse is asleep or unreachable. Charge state 0 = on battery, 1 = charging, 2 = full.

089D:062F is a shared receiver id (EWEADN's X23 uses it too, read by providers/eweadn.py on
its FF01:0010 collection), so the reading is used only when the reply's model code is
"M137", the SC580's own identity string from the vendor's MS.ini (Identify=4d,31,33,37).

Sources (MIT, read as references; this code is written for Halo):
- Crucialjun/omarchy-aula-SC580 PROTOCOL.md sections 1-4 and 7, from the vendor's
  CBMouse.exe (CDevDM::GetPower, PrivateSyncCfg) and checked on a real SC580:
  `4d 31 33 37 01 16 11 aa 02 64 01`,
- late-autumn-gif/mousedock docs/AULA-SC580-SC630PRO.md and BATTERY-REPORT-REPLAY.md:
  089D:062F, FF02/0000, 33/33 bytes, report 0, M137, 82 % on battery and online on a real
  receiver; the reply is accepted only with the M137 identity.
noonomyen/aula-sc580-cli PROTOCOL.md (no licence, facts only) documents the same framing.
Nothing is written to the mouse and no setting is changed.
"""
from __future__ import annotations

from typing import List, Optional, Sequence

try:
    import hid
except ImportError:              # pragma: no cover
    hid = None

from . import hidlist
from .base import DeviceStatus, Provider, hexdump, log

RECEIVER = (0x089D, 0x062F)
CABLE = (0x088D, 0x062E)
USAGE = (0xFF02, 0x0000)
REPORT_LEN = 33                  # report id 0 + 32-byte payload
CMD_INFO = 0x30
IDENTITY = b"M137"
NAME = "AULA SC580"
KEY = "aula_sc580:089d062f"
READ_ATTEMPTS, READ_MS = 6, 100
STATUS_OK, STATUS_ASLEEP = 0x00, 0x02


def make_request() -> bytes:
    payload = bytearray(32)
    payload[0], payload[2] = CMD_INFO, 0x01
    payload[31] = sum(payload[4:31]) & 0xFF
    return b"\x00" + bytes(payload)


def _payload(report: Optional[Sequence[int]]) -> Optional[bytes]:
    if not report:
        return None
    try:
        b = bytes(report)
    except (TypeError, ValueError):
        return None
    if len(b) == REPORT_LEN and b[0] == 0:
        b = b[1:]
    return b if len(b) == REPORT_LEN - 1 else None


def parse_info(report) -> Optional[dict]:
    """The 0x30 reply as {status, identity, state, level, online}, or None if it is not one."""
    p = _payload(report)
    if p is None or p[0] != CMD_INFO:
        return None
    if (sum(p[4:31]) & 0xFF) != p[31]:
        return None
    d = p[4:]
    return {"status": p[1], "identity": bytes(d[0:4]), "state": d[8],
            "level": d[9], "online": d[10]}


def reading(info: Optional[dict]):
    """(level, charging, full) from an SC580's own online reply, else None."""
    if (not info or info["status"] != STATUS_OK or info["identity"] != IDENTITY
            or info["online"] != 1 or info["state"] not in (0, 1, 2)
            or not 0 <= info["level"] <= 100):
        return None
    return info["level"], info["state"] in (1, 2), info["state"] == 2


class AulaSc580Provider(Provider):
    name = "aula_sc580"

    def __init__(self):
        self._diag: List[str] = []

    @staticmethod
    def _pick(infos: List[dict], ids) -> Optional[dict]:
        for d in infos:
            if (d.get("vendor_id"), d.get("product_id")) != ids:
                continue
            if (d.get("usage_page"), d.get("usage")) != USAGE:
                continue
            return d
        return None

    def _query(self, path):
        dev = hid.device()
        try:
            dev.open_path(path)
            sent = dev.write(make_request())
            if type(sent) is not int or sent < REPORT_LEN:
                self._diag.append("  request was not written in full")
                return None
            for _ in range(READ_ATTEMPTS):
                reply = dev.read(REPORT_LEN, READ_MS)
                info = parse_info(reply)
                if info is None:
                    if reply:
                        self._diag.append(f"  ignored: {hexdump(reply, 16)}")
                    continue
                self._diag.append(f"  reply: {hexdump(reply, 16)}")
                return info
            self._diag.append("  no reply (mouse asleep or off?)")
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
        if hid is None:
            return []
        out: List[DeviceStatus] = []
        for ids, label in ((RECEIVER, "receiver"), (CABLE, "cable")):
            try:
                infos = hidlist.enumerate(ids[0])
            except (OSError, ValueError) as e:  # pragma: no cover
                log.warning("hid.enumerate(aula_sc580): %s", e)
                continue
            d = self._pick(infos, ids)
            if d is None:
                continue
            self._diag.append(f"[AULA SC580] {label} {ids[0]:04x}:{ids[1]:04x} "
                              f"{USAGE[0]:04x}:{USAGE[1]:04x}")
            info = self._query(d["path"])
            if info is None:
                continue
            got = reading(info)
            if got is None:
                ident = info["identity"].decode("ascii", "replace")
                self._diag.append(f"  not used: status {info['status']:02x}, model '{ident}', "
                                  f"online {info['online']}")
                continue
            level, charging, full = got
            self._diag.append(f"  -> {level}%" + (", charging" if charging else ""))
            out.append(DeviceStatus(KEY, NAME, level, charging, True, self.name,
                                    kind="mouse", full=full))
        # The cable and the receiver can both answer while the mouse charges: one icon,
        # and the reading that says charging wins.
        if len(out) > 1:
            out = [max(out, key=lambda s: (s.charging, s.level or 0))]
        return out

    def diagnostics(self) -> List[str]:
        return list(self._diag)
