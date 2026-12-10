"""#611 probe build: the More&Better receiver logger (fake handle, no hardware)."""
import os
import sys
import tempfile
import unittest
from unittest import mock

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))

from providers import morebetter as M  # noqa: E402
from providers import morebetter_probe as P  # noqa: E402

STATUS_REPLY = bytes([0xB5, 0x01, 0x01, 0x38, 0xA3, 0xFF, 0x08, 0x48])   # #611, 9 Dec


def bank_stream(cmd, fill):
    return [bytes([0xB5, cmd, off, 4]) + bytes(fill(off + i) for i in range(4))
            for off in range(0, 256, 4)]


class FakeSession:
    def __init__(self, answers, log):
        self.answers, self.log = answers, log

    def transact(self, frame, **kw):
        self.log.append(bytes(frame))
        return True, list(self.answers(bytes(frame)))

    def close(self):
        self.log.append("close")


class Clock:
    def __init__(self):
        self.t = 1000.0

    def __call__(self):
        return self.t


class ProbeTest(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.TemporaryDirectory()
        self.addCleanup(self.dir.cleanup)
        self.clock = Clock()
        self.sent = []
        self.level_at = {0x40: 0x11}

    def answers(self, frame):
        if frame == P.STATUS:
            return [STATUS_REPLY]
        if frame == P.STATE:
            return [bytes([0xB5, 0x04, 0x01, 0x00, 0, 0, 0, 0])]
        if frame == P.BANK_A:
            return bank_stream(0x02, lambda i: 0)
        if frame == P.BANK_B:
            return bank_stream(0x05, lambda i: self.level_at.get(i, i & 0x0F))
        return []

    def probe(self, answers=None):
        return P.Probe(folder=self.dir.name, clock=self.clock, wall=lambda: 0.0,
                       opener=lambda path: FakeSession(answers or self.answers, self.sent))

    def text(self):
        with open(os.path.join(self.dir.name, P.FILE_NAME), encoding="utf-8") as fh:
            return fh.read()

    def test_only_the_documented_read_requests_are_sent(self):
        probe = self.probe()
        probe.run(b"vendor")
        frames = [f for f in self.sent if f != "close"]
        self.assertEqual(frames, [P.STATUS, P.STATE, P.BANK_A, P.BANK_B])
        self.assertEqual(P.STATUS, bytes([0xB5, 0x01, 0, 0, 0, 0, 0, 0]))
        self.assertEqual(P.STATE, bytes([0xB5, 0x04, 0, 0, 0, 0, 0, 0]))
        self.assertEqual(P.BANK_A, bytes([0xB5, 0x02, 0, 0, 0, 0, 0, 0]))
        self.assertEqual(P.BANK_B, bytes([0xB5, 0x05, 0, 0, 0, 0, 0, 0]))
        self.assertEqual(self.sent[-1], "close")

    def test_status_every_minute_dumps_every_five(self):
        probe = self.probe()
        for _ in range(6):
            probe.run(b"vendor")
            self.clock.t += 20          # three polls per minute: two are skipped
            probe.run(b"vendor")
            self.clock.t += 20
            probe.run(b"vendor")
            self.clock.t += 20
        frames = [f for f in self.sent if f != "close"]
        self.assertEqual(frames.count(P.STATUS), 6)
        self.assertEqual(frames.count(P.BANK_B), 2)    # at 0 and 5 minutes

    def test_the_log_keeps_every_answer_and_the_images(self):
        probe = self.probe()
        probe.run(b"vendor")
        text = self.text()
        self.assertIn("01 sent=1 n=1 b5 01 01 38 a3 ff 08 48", text)
        self.assertIn("bank05 sent=1 n=64 used=64 ", text)
        self.assertIn("bank02 sent=1 n=64 used=64 " + "00" * 256, text)

    def test_the_summary_names_the_bytes_that_moved(self):
        probe = self.probe()
        probe.run(b"vendor")
        self.clock.t += P.DUMP_EVERY_S
        self.level_at = {0x40: 0x12}
        probe.run(b"vendor")
        summary = "\n".join(probe.summary())
        self.assertIn("01 answers: 2, distinct: 1, byte 3 values: [56]", summary)
        self.assertIn("05: 2 image(s), offsets that changed: 40", summary)
        self.assertIn("02: 2 image(s), offsets that changed: none", summary)

    def test_a_bank_that_does_not_stream_is_read_one_address_at_a_time(self):
        def answers(frame):
            if frame[:2] == bytes([0xB5, 0x05]) and frame[3] == 0x04:
                addr = frame[2]
                return [bytes([0xB5, 0x05, addr, 0x04, addr, 0, 0, 0])]
            if frame == P.STATUS:
                return [STATUS_REPLY]
            return []
        probe = self.probe(answers)
        ticks = iter(range(10_000))
        probe.clock = lambda: 1000.0 + next(ticks) * 0.01
        probe.run(b"vendor")
        frames = [f for f in self.sent if f != "close"]
        ram = [f for f in frames if f[:2] == bytes([0xB5, 0x05]) and f[3] == 0x04]
        self.assertEqual(ram[0], bytes([0xB5, 0x05, 0x00, 0x04, 0, 0, 0, 0]))
        self.assertEqual(len(ram), 64)                     # one full pass, then stop
        self.assertEqual([f[2] for f in ram], list(range(0, 256, 4)))
        self.assertEqual(len(probe.images["ram"]), 1)
        self.assertEqual(probe.images["ram"][0][0x38], 0x38)

    def test_the_one_address_read_stops_at_its_time_budget(self):
        def answers(frame):
            return [STATUS_REPLY] if frame == P.STATUS else []
        probe = self.probe(answers)
        ticks = iter(range(10_000))
        probe.clock = lambda: 1000.0 + next(ticks) * 1.0       # one second per call
        probe.run(b"vendor")
        ram = [f for f in self.sent if f != "close" and f[:2] == bytes([0xB5, 0x05]) and f[3] == 0x04]
        self.assertLess(len(ram), 8)
        self.assertEqual(probe.ram_cursor, 4 * len(ram))      # the next round continues

    def test_an_open_failure_is_logged_not_raised(self):
        probe = P.Probe(folder=self.dir.name, clock=self.clock, wall=lambda: 0.0,
                        opener=mock.Mock(side_effect=OSError("open: error 5")))
        probe.run(b"vendor")
        self.assertIn("open failed: open: error 5", self.text())


class ReconstructTest(unittest.TestCase):
    def test_packets_land_at_their_offsets(self):
        image, used = P.reconstruct(0x05, [bytes([0xB5, 0x05, 0x38, 4, 1, 2, 3, 4]),
                                           bytes([0xB5, 0x02, 0x00, 4, 9, 9, 9, 9]),
                                           bytes([0xB5, 0x05, 0xFE, 4, 7, 7, 7, 7])])
        self.assertEqual(used, 1)          # wrong bank and out-of-range packets are skipped
        self.assertEqual(image[0x38:0x3C], bytes([1, 2, 3, 4]))


class ProviderTest(unittest.TestCase):
    VENDOR = {"vendor_id": 0x1EA7, "product_id": 0x0064, "interface_number": 0,
              "usage_page": 0xFFB5, "usage": 0x0001, "path": b"vendor"}

    def test_the_reading_is_unchanged_and_the_probe_runs_after_it(self):
        order = []
        probe = mock.Mock()
        probe.run.side_effect = lambda path: order.append(("probe", path))
        probe.summary.return_value = ["[Probe #611] log: x"]

        def fake_exchange(path, diag, **kw):
            order.append(("read", path))
            return STATUS_REPLY

        with mock.patch.object(M.hidlist, "enumerate", return_value=[self.VENDOR]), \
                mock.patch.object(M, "exchange", side_effect=fake_exchange):
            provider = M.MoreBetterProvider(probe=probe)
            res = provider.poll()
        self.assertEqual(order, [("read", b"vendor"), ("probe", b"vendor")])
        self.assertEqual([(s.level, s.charging_known) for s in res], [(56, False)])
        self.assertIn("[Probe #611] log: x", provider.diagnostics())

    def test_a_failing_probe_never_hides_the_reading(self):
        probe = mock.Mock()
        probe.run.side_effect = RuntimeError("boom")
        with mock.patch.object(M.hidlist, "enumerate", return_value=[self.VENDOR]), \
                mock.patch.object(M, "exchange", return_value=STATUS_REPLY):
            provider = M.MoreBetterProvider(probe=probe)
            res = provider.poll()
        self.assertEqual([s.level for s in res], [56])
        self.assertIn("[Probe #611] boom", provider.diagnostics())

    def test_no_probe_when_running_from_source(self):
        self.assertIsNone(M.MoreBetterProvider()._probe)


if __name__ == "__main__":
    unittest.main()
