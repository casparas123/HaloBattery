"""More&Better 2.4 GHz receiver 1ea7:0064 (Oklick 976GW, #611)."""
import os
import sys
import unittest
from unittest import mock

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))

from providers import morebetter as M  # noqa: E402

VENDOR = {"vendor_id": 0x1EA7, "product_id": 0x0064, "interface_number": 0,
          "usage_page": 0xFFB5, "usage": 0x0001, "path": b"vendor",
          "product_string": "2.4G Mouse"}
MOUSE = dict(VENDOR, usage_page=0x0001, usage=0x0002, path=b"mouse")


class ParseTest(unittest.TestCase):
    def test_level_is_byte_3_of_a_b5_01_01_reply(self):
        self.assertEqual(M.parse_level(bytes([0xB5, 0x01, 0x01, 0x40, 0, 0, 0, 0])), 64)

    def test_trailing_leftovers_are_ignored(self):
        self.assertEqual(M.parse_level(bytes([0xB5, 0x01, 0x01, 0x05, 0x99, 0x38, 0x04, 0x7F])), 5)

    def test_other_frames_are_not_a_level(self):
        for frame in (b"", bytes([0xB5, 0x01, 0x01]), bytes([0xB5, 0x05, 0x38, 0x04, 0x40]),
                      bytes([0xB5, 0x01, 0x00, 0x40]), bytes([0x00, 0x01, 0x01, 0x40]),
                      bytes([0xB5, 0x01, 0x01, 0x65])):
            self.assertIsNone(M.parse_level(frame), frame.hex())

    def test_the_request_is_the_read_only_battery_query(self):
        self.assertEqual(M.REQUEST, bytes([0xB5, 0x01, 0, 0, 0, 0, 0, 0]))


class PollTest(unittest.TestCase):
    def poll(self, infos, reply):
        seen = []

        def fake_exchange(path, diag, **kw):
            seen.append(path)
            return reply

        with mock.patch.object(M.hidlist, "enumerate", return_value=infos), \
                mock.patch.object(M, "exchange", side_effect=fake_exchange):
            provider = M.MoreBetterProvider()
            return provider.poll(), seen, provider.diagnostics()

    def test_reads_the_level_on_the_vendor_collection_only(self):
        res, seen, diag = self.poll([MOUSE, VENDOR], bytes([0xB5, 0x01, 0x01, 0x40, 0, 0, 0, 0]))
        self.assertEqual(seen, [b"vendor"])
        self.assertEqual([(s.key, s.level, s.charging, s.charging_known, s.kind) for s in res],
                         [("morebetter:1ea70064", 64, False, False, "mouse")])
        self.assertIn("  -> 64%", diag)

    def test_unknown_report_lengths_do_not_skip_the_receiver(self):
        # #611: Windows reported in=0 out=0 for this collection
        info = dict(VENDOR, input_report_byte_length=0, output_report_byte_length=0)
        res, seen, _ = self.poll([info], bytes([0xB5, 0x01, 0x01, 0x21]))
        self.assertEqual(seen, [b"vendor"])
        self.assertEqual([s.level for s in res], [33])

    def test_no_reply_shows_nothing(self):
        res, seen, _ = self.poll([VENDOR], None)
        self.assertEqual(seen, [b"vendor"])
        self.assertEqual(res, [])

    def test_other_receivers_are_left_alone(self):
        res, seen, _ = self.poll([dict(VENDOR, product_id=0x0065), MOUSE], b"")
        self.assertEqual((res, seen), ([], []))


class ExchangeTest(unittest.TestCase):
    @unittest.skipIf(sys.platform == "win32", "the non-Windows guard")
    def test_off_windows_nothing_is_opened(self):
        self.assertIsNone(M.exchange(b"x", []))


if __name__ == "__main__":
    unittest.main()
