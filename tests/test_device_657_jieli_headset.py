"""Tests for providers/jieli_headset.py (#657). No hardware is needed."""
import os
import sys
import unittest
from unittest import mock

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))

from providers import jieli_headset as J  # noqa: E402
from providers.darkrim import crc16  # noqa: E402


def frame(seq, payload, channel=0x10):
    body = bytes([0xFE, seq, channel, 0x00, 0x02, 0x00, 0x00,
                  len(payload) & 0xFF, len(payload) >> 8]) + bytes(payload)
    check = crc16(body)
    return body + bytes([check >> 8, check & 0xFF])


def info(pid=0x4155, iface=3, page=0xFF02, usage=0x0002, product="GAMING HEADSET B2"):
    return dict(vendor_id=0x3634, product_id=pid, interface_number=iface, usage_page=page,
                usage=usage, path=b"jl", product_string=product,
                input_report_byte_length=65, output_report_byte_length=65)


class FakeDevice:
    """Answers the n-th request (0-based) with the given reply builder, else silence."""

    def __init__(self, answer_at=None, build=None):
        self.answer_at, self.build = answer_at, build
        self.writes = []
        self.pending = []
        self.closed = False

    def open_path(self, path):
        pass

    def write(self, data):
        data = bytes(data)
        self.writes.append(data)
        if self.answer_at == len(self.writes) - 1 and self.build is not None:
            self.pending.append(self.build(data[2]))
        return len(data)

    def read(self, size, timeout):
        return self.pending.pop(0) if self.pending else []

    def close(self):
        self.closed = True


class FrameTests(unittest.TestCase):
    def test_request_layout_and_crc(self):
        r = J.make_request(5, 0x10, 0x01, 0x01)
        self.assertEqual(65, len(r))
        self.assertEqual(bytes.fromhex("00 fe 05 10 00 01 00 01 02 00 01 00"), r[:12])
        self.assertEqual(crc16(r[1:12]), (r[12] << 8) | r[13])
        self.assertEqual(bytes(51), r[14:])

    def test_the_three_forms_are_only_battery_gets(self):
        for _, channel, sub, more in J.FORMS:
            r = J.make_request(1, channel, sub, more)
            self.assertEqual((0x01, 0x00), (r[10], r[11]))   # TLV 0x01, no value
            self.assertIn(channel, (0x10, 0x11))

    def test_darkrim_style_reply_with_and_without_report_id(self):
        f = frame(3, [0x01, 0x01, 0x46])
        self.assertEqual((70, False), J.parse_reply(f, 3))
        self.assertEqual((70, False), J.parse_reply(b"\x00" + f + bytes(64 - len(f)), 3))

    def test_charging_bit(self):
        self.assertEqual((40, True), J.parse_reply(frame(1, [0x01, 0x01, 0xA8]), 1))

    def test_battery_tlv_after_another_tlv(self):
        f = frame(2, [0x06, 0x01, 0x04, 0x01, 0x01, 0x32])
        self.assertEqual((50, False), J.parse_reply(f, 2))

    def test_refusals(self):
        good = frame(4, [0x01, 0x01, 0x46])
        self.assertIsNone(J.parse_reply(good, 5))                       # other sequence
        bad = bytearray(good)
        bad[-1] ^= 0xFF
        self.assertIsNone(J.parse_reply(bytes(bad), 4))                 # CRC
        self.assertIsNone(J.parse_reply(frame(4, [0x01, 0x01, 0x65]), 4))  # 101 %
        self.assertIsNone(J.parse_reply(frame(4, [0x02, 0x02, 0x41, 0x42]), 4))  # no battery
        self.assertIsNone(J.parse_reply(good[:8], 4))                   # truncated
        self.assertIsNone(J.parse_reply(b"", 4))


class PollTests(unittest.TestCase):
    def poll(self, dev, infos):
        provider = J.JieliHeadsetProvider()
        with mock.patch.object(J.hidlist, "enumerate", return_value=infos), \
                mock.patch.object(J.hid, "device", return_value=dev), \
                mock.patch.object(J, "DEADLINE_S", 0.05), \
                mock.patch.object(J, "LISTEN_ONLY", False):
            return provider.poll(), provider

    def test_first_form_answer_gives_a_level_and_stops(self):
        dev = FakeDevice(0, lambda seq: frame(seq, [0x01, 0x01, 0x46]))
        out, provider = self.poll(dev, [info()])
        self.assertEqual([("GAMING HEADSET B2", 70, False, True, "headset")],
                         [(s.name, s.level, s.charging, s.online, s.kind) for s in out])
        self.assertEqual(1, len(dev.writes))
        self.assertTrue(dev.closed)
        self.assertTrue(any("-> 70%" in line for line in provider.diagnostics()))

    def test_headset_side_form_is_tried_last(self):
        dev = FakeDevice(2, lambda seq: frame(seq, [0x01, 0x01, 0x21], channel=0x11))
        out, _ = self.poll(dev, [info()])
        self.assertEqual([33], [s.level for s in out])
        self.assertEqual([0x10, 0x10, 0x11], [w[3] for w in dev.writes])

    def test_silence_sends_three_gets_and_shows_nothing(self):
        dev = FakeDevice()
        out, provider = self.poll(dev, [info()])
        self.assertEqual([], out)
        self.assertEqual(3, len(dev.writes))
        self.assertEqual(3, sum("no battery answer" in line for line in provider.diagnostics()))

    def test_other_collections_are_never_opened(self):
        dev = FakeDevice()
        out, provider = self.poll(dev, [info(iface=4, page=0x000C, usage=0x0001)])
        self.assertEqual([], out)
        self.assertEqual([], dev.writes)
        self.assertIn("not queried", provider.diagnostics()[0])

    def test_other_product_ids_are_ignored(self):
        dev = FakeDevice()
        out, provider = self.poll(dev, [info(pid=0x4156)])
        self.assertEqual(([], []), (out, provider.diagnostics()))

    def test_missing_product_string_uses_a_generic_name(self):
        dev = FakeDevice(0, lambda seq: frame(seq, [0x01, 0x01, 0x46]))
        out, _ = self.poll(dev, [info(product="")])
        self.assertEqual(["Jieli 2.4 GHz headset"], [s.name for s in out])

    def test_a_silent_headset_keeps_the_last_level_greyed(self):
        provider = J.JieliHeadsetProvider()
        provider._last = (55, True, J.time.time())
        with mock.patch.object(J.hidlist, "enumerate", return_value=[info()]), \
                mock.patch.object(J.hid, "device", return_value=FakeDevice()), \
                mock.patch.object(J, "DEADLINE_S", 0.05), \
                mock.patch.object(J, "LISTEN_ONLY", False):
            out = provider.poll()
        self.assertEqual([(55, False, False)], [(s.level, s.charging, s.online) for s in out])


class ScriptedDevice(FakeDevice):
    """Returns the scripted reports one per read, then silence."""

    def __init__(self, reports):
        super().__init__()
        self.reports = list(reports)

    def read(self, size, timeout):
        return self.reports.pop(0) if self.reports else []


class ListenOnlyTests(unittest.TestCase):
    def run_listen(self, dev, infos=None, listen_s=0.2):
        provider = J.JieliHeadsetProvider()
        with mock.patch.object(J.hidlist, "enumerate", return_value=infos or [info()]), \
                mock.patch.object(J.hid, "device", return_value=dev), \
                mock.patch.object(J, "LISTEN_S", listen_s), \
                mock.patch.object(J, "LISTEN_READ_MS", 1):
            first = provider.poll()
            if provider._listener is not None:
                provider._listener.join(5)
            second = provider.poll()
        return first, second, provider

    def test_listen_only_is_the_default_and_writes_nothing(self):
        self.assertTrue(J.LISTEN_ONLY)
        dev = ScriptedDevice([bytes([0, 0xFE, 1, 0x10]) + bytes(61)])
        first, second, provider = self.run_listen(dev)
        self.assertEqual(([], []), (first, second))
        self.assertEqual([], dev.writes)
        self.assertTrue(dev.closed)

    def test_every_report_is_counted_and_each_shape_logged_once(self):
        a = bytes([0, 0xAA, 0x01]) + bytes(62)
        b = bytes([0, 0xBB, 0x02]) + bytes(62)
        dev = ScriptedDevice([a, a, b, a])
        _, _, provider = self.run_listen(dev)
        text = "\n".join(provider.diagnostics())
        self.assertIn("finished", text)
        self.assertIn("4 report(s), 2 different", text)
        self.assertEqual(1, text.count("00 aa 01"))
        self.assertEqual(1, text.count("00 bb 02"))

    def test_the_listener_is_started_once_per_run(self):
        dev = ScriptedDevice([])
        provider = J.JieliHeadsetProvider()
        with mock.patch.object(J.hidlist, "enumerate", return_value=[info()]), \
                mock.patch.object(J.hid, "device", return_value=dev) as make, \
                mock.patch.object(J, "LISTEN_S", 0.1), \
                mock.patch.object(J, "LISTEN_READ_MS", 1):
            provider.poll()
            provider._listener.join(5)
            provider.poll()
            provider.poll()
        self.assertEqual(1, make.call_count)

    def test_an_open_failure_is_reported(self):
        class Refuses(FakeDevice):
            def open_path(self, path):
                raise OSError("access denied")
        _, _, provider = self.run_listen(Refuses())
        self.assertIn("open failed: access denied", "\n".join(provider.diagnostics()))

    def test_without_the_dongle_nothing_is_opened(self):
        dev = ScriptedDevice([])
        _, _, provider = self.run_listen(dev, infos=[info(pid=0x1234)])
        self.assertIsNone(provider._listener)


if __name__ == "__main__":
    unittest.main()
