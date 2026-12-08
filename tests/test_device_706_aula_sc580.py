"""AULA SC580 / SC580X on receiver 089D:062F or cable 088D:062E (#706). No hardware."""
import os
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))

from providers import aula_sc580 as A  # noqa: E402

# Crucialjun/omarchy-aula-SC580 PROTOCOL.md: the 0x30 reply data from a real SC580
LIVE_DATA = bytes.fromhex("4d313337011611aa026401")


def reply(data=LIVE_DATA, status=0, cmd=0x30, report_id=True):
    p = bytearray(32)
    p[0], p[1], p[2], p[3] = cmd, status, 0x01, len(data)
    p[4:4 + len(data)] = data
    p[31] = sum(p[4:31]) & 0xFF
    return (b"\x00" if report_id else b"") + bytes(p)


def data(state=0, level=82, online=1, ident=b"M137"):
    return ident + bytes((0x01, 0x16, 0x11, 0xAA, state, level, online))


def entry(vid=0x089D, pid=0x062F, page=0xFF02, usage=0x0000, iface=2, path=b"recv-ff02"):
    return {"vendor_id": vid, "product_id": pid, "usage_page": page, "usage": usage,
            "interface_number": iface, "path": path, "product_string": "Wireless-Receiver"}


def issue_706():
    # the receiver's collections in the #705/#706 diagnostics
    return [entry(page=0x0001, usage=0x0002, iface=0, path=b"mouse"),
            entry(page=0x0001, usage=0x0006, iface=1, path=b"kbd"),
            entry(page=0x000C, usage=0x0001, iface=1, path=b"cc"),
            entry(page=0xFF01, usage=0x0001, iface=1, path=b"ff01"),
            entry()]


class ParseTest(unittest.TestCase):
    def test_request(self):
        self.assertEqual(A.make_request(), b"\x00\x30\x00\x01" + bytes(29))

    def test_the_live_reply_reads_100_full(self):
        self.assertEqual(A.reading(A.parse_info(reply())), (100, True, True))
        self.assertEqual(A.reading(A.parse_info(reply(report_id=False))), (100, True, True))

    def test_on_battery_and_charging(self):
        self.assertEqual(A.reading(A.parse_info(reply(data(0, 82)))), (82, False, False))
        self.assertEqual(A.reading(A.parse_info(reply(data(1, 40)))), (40, True, False))

    def test_not_a_reading(self):
        bad = reply(data())[:-1] + b"\x00"                       # checksum wrong
        for frame in (b"", bad, reply(cmd=0x13), reply(data(ident=b"M230")),
                      reply(data(online=0)), reply(status=2), reply(data(level=101)),
                      reply(data(state=3))):
            self.assertIsNone(A.reading(A.parse_info(frame)), frame.hex())


class PollTest(unittest.TestCase):
    def setUp(self):
        p = patch.object(A, "hid")
        self.hid = p.start()
        self.addCleanup(p.stop)
        self.dev = self.hid.device.return_value
        self.dev.write.return_value = 33

    def poll(self, by_vid):
        with patch.object(A.hidlist, "enumerate", side_effect=lambda vid=0: by_vid.get(vid, [])):
            self.provider = A.AulaSc580Provider()
            return self.provider.poll()

    def test_issue_706_receiver_is_asked_on_ff02_only(self):
        self.dev.read.side_effect = [b"", reply(data(0, 82))]
        [s] = self.poll({0x089D: issue_706()})
        self.dev.open_path.assert_called_once_with(b"recv-ff02")
        self.dev.write.assert_called_once_with(A.make_request())
        self.assertEqual((s.key, s.name, s.level, s.charging, s.kind),
                         ("aula_sc580:089d062f", "AULA SC580", 82, False, "mouse"))

    def test_another_model_on_the_shared_receiver_gives_no_icon(self):
        self.dev.read.return_value = reply(data(ident=b"M230"))
        self.assertEqual(self.poll({0x089D: issue_706()}), [])
        self.assertIn("model 'M230'", "\n".join(self.provider.diagnostics()))

    def test_asleep_gives_no_icon(self):
        self.dev.read.return_value = reply(status=2)
        self.assertEqual(self.poll({0x089D: issue_706()}), [])

    def test_no_ff02_collection_nothing_is_written(self):
        self.assertEqual(self.poll({0x089D: issue_706()[:-1]}), [])
        self.dev.write.assert_not_called()

    def test_cable_and_receiver_give_one_icon_and_charging_wins(self):
        replies = {b"recv-ff02": reply(data(0, 90)), b"cable-ff02": reply(data(1, 91))}
        self.dev.open_path.side_effect = lambda p: setattr(self, "opened", p)
        self.dev.read.side_effect = lambda n, t: replies[self.opened]
        cable = [entry(vid=0x088D, pid=0x062E, path=b"cable-ff02")]
        out = self.poll({0x089D: issue_706(), 0x088D: cable})
        self.assertEqual([(s.key, s.level, s.charging) for s in out],
                         [("aula_sc580:089d062f", 91, True)])


if __name__ == "__main__":
    unittest.main()
