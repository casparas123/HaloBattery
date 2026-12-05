"""HUAWEI FreeBuds Pro 5 over Huawei's SPP channel (#663), against the published capture."""
import unittest
from unittest import mock

from providers import bluetooth, huawei_buds as hb

# hrbtnog/freebuds-client docs/PROTOCOL.md 4.2, FreeBuds Pro 5 (BTFT0023)
TX = bytes.fromhex("5A0009000108010002000300FBB9")
RX = bytes.fromhex("5A001B0001080101530203535345030301010104020A140502010106010A9F73")


class Clock:
    def __init__(self):
        self.t = 1000.0

    def __call__(self):
        return self.t


class FakeSock:
    def __init__(self, chunks, fail=None):
        self.chunks, self.fail, self.sent, self.closed, self.addr = list(chunks), fail, [], False, None

    def settimeout(self, _t):
        pass

    def connect(self, addr):
        self.addr = addr
        if self.fail:
            raise self.fail

    def sendall(self, data):
        self.sent.append(bytes(data))

    def recv(self, _n):
        if not self.chunks:
            raise hb.socket.timeout()
        return self.chunks.pop(0)

    def close(self):
        self.closed = True


class FrameTests(unittest.TestCase):
    def test_request_matches_the_published_frame(self):
        self.assertEqual(hb.BATTERY_REQUEST, TX)

    def test_published_reply_decodes_to_83_83_69(self):
        frames, rest = hb.split_frames(RX)
        self.assertEqual(rest, b"")
        self.assertEqual(len(frames), 1)
        command, params = frames[0]
        self.assertEqual(command, hb.CMD_BATTERY)
        b = hb.parse_battery(params)
        self.assertEqual((b["left"], b["right"], b["case"], b["global"]), (83, 83, 69, 83))
        self.assertEqual(b["flags"], b"\x01\x01\x01")

    def test_split_and_garbage_before_the_frame(self):
        frames, rest = hb.split_frames(b"\x00\x11" + RX[:10])
        self.assertEqual(frames, [])
        frames, rest = hb.split_frames(rest + RX[10:])
        self.assertEqual(len(frames), 1)

    def test_bad_crc_is_dropped(self):
        bad = RX[:-1] + bytes([RX[-1] ^ 1])
        self.assertEqual(hb.split_frames(bad)[0], [])

    def test_notification_form_is_read_too(self):
        frame = hb.encode_frame(hb.CMD_BATTERY_NOTIFY, [(1, b"\x64"), (2, b"\x5a\x50\x46"), (3, b"\x00\x01")])
        (command, params), = hb.split_frames(frame)[0]
        b = hb.parse_battery(params)
        self.assertEqual((command, b["left"], b["right"], b["case"]), (0x0127, 90, 80, 70))

    def test_levels_over_100_are_refused(self):
        b = hb.parse_battery({2: b"\x65\x50\x46"})
        self.assertIsNone(b["left"])
        self.assertEqual(b["right"], 80)

    def test_lower_bud_and_absent_bud(self):
        self.assertEqual(hb.buds_level({"left": 83, "right": 60, "global": 83}), 60)
        self.assertEqual(hb.buds_level({"left": 0, "right": 60, "global": 60}), 60)


class ProviderTests(unittest.TestCase):
    def setUp(self):
        self.clock = Clock()
        self.p = hb.HuaweiBudsProvider(clock=self.clock)
        self.connected = {"AABBCCDDEEFF": "HUAWEI FreeBuds Pro 5"}
        patcher = mock.patch.object(bluetooth, "connected_devices", lambda: dict(self.connected))
        patcher.start()
        self.addCleanup(patcher.stop)

    def poll_with(self, sock):
        with mock.patch.object(hb.socket, "socket", return_value=sock):
            return self.p.poll()

    def test_reads_buds_and_case_and_closes(self):
        sock = FakeSock([RX[:7], RX[7:]])
        out = self.poll_with(sock)
        self.assertEqual(sock.addr, ("AA:BB:CC:DD:EE:FF", 1))
        self.assertEqual(sock.sent, [TX])
        self.assertTrue(sock.closed)
        by_key = {s.key: s for s in out}
        buds, case = by_key["huawei:AABBCCDDEEFF"], by_key["huawei:AABBCCDDEEFF:case"]
        self.assertEqual((buds.level, buds.charging, buds.kind), (83, True, "headset"))
        self.assertEqual((case.level, case.charging, case.name), (69, True, "HUAWEI FreeBuds Pro 5 case"))

    def test_one_session_per_interval_last_reading_kept(self):
        self.poll_with(FakeSock([RX]))
        with mock.patch.object(hb.socket, "socket", side_effect=AssertionError("no second session")):
            self.clock.t += 60
            self.assertEqual(len(self.p.poll()), 2)
        later = FakeSock([])
        self.clock.t += hb.SESSION_EVERY_S
        self.assertEqual(len(self.poll_with(later)), 2)   # no reply: the last reading stays
        self.assertEqual(later.sent, [TX])

    def test_not_connected_here_means_no_contact_and_no_icon(self):
        self.poll_with(FakeSock([RX]))
        self.connected = {}
        with mock.patch.object(hb.socket, "socket", side_effect=AssertionError("must not connect")):
            self.assertEqual(self.p.poll(), [])

    def test_other_bluetooth_devices_are_never_contacted(self):
        self.connected = {"112233445566": "HUAWEI FreeBuds 6i", "223344556677": "WH-1000XM5"}
        with mock.patch.object(hb.socket, "socket", side_effect=AssertionError("must not connect")):
            self.assertEqual(self.p.poll(), [])

    def test_connect_failure_is_reported_not_raised(self):
        out = self.poll_with(FakeSock([], fail=OSError(10049, "busy")))
        self.assertEqual(out, [])
        self.assertTrue(any("OSError" in line for line in self.p.diagnostics()))


class ConnectedSnapshotTests(unittest.TestCase):
    def test_stale_snapshot_counts_as_nothing(self):
        with mock.patch.object(bluetooth, "_CONNECTED", (bluetooth.time.monotonic() - 999, {"A": "x"})):
            self.assertEqual(bluetooth.connected_devices(), {})
        with mock.patch.object(bluetooth, "_CONNECTED", (bluetooth.time.monotonic(), {"A": "x"})):
            self.assertEqual(bluetooth.connected_devices(), {"A": "x"})


if __name__ == "__main__":
    unittest.main()
