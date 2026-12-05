"""Test build only (#665): the listen-only reader for the GameSir G7 Pro on 3537:6701."""
import time
import unittest
from unittest import mock

from providers import gamesir_listen665 as listen

GAMEPAD = dict(product_id=0x6701, usage_page=0x0001, usage=0x0005, interface_number=0, path=b"gp")
VENDOR = dict(product_id=0x6701, usage_page=0xFFF0, usage=0x0040, interface_number=1, path=b"vd")
OTHER = dict(product_id=0x10C6, usage_page=0xFFF0, usage=0x0040, interface_number=1, path=b"g8k")


class FakeDevice:
    frames = {}
    writes = []

    def open_path(self, path):
        self.path = path
        self.queue = list(self.frames.get(path, []))

    def read(self, n, timeout):
        if self.queue:
            return self.queue.pop(0)
        time.sleep(0.001)
        return []

    def write(self, data):
        FakeDevice.writes.append(data)
        raise AssertionError("the #665 listener must not send anything")

    def close(self):
        pass


class ListenTests(unittest.TestCase):
    def setUp(self):
        listen.reset_for_tests()
        self.addCleanup(listen.reset_for_tests)
        FakeDevice.writes = []
        # a gamepad stream: byte 3 moves with the stick, byte 5 holds 0x59 (89)
        FakeDevice.frames = {b"gp": [[0x01, 0x80, 0x80, x, 0x00, 0x59] for x in (0x10, 0x20, 0x30)]}
        patches = [mock.patch.object(listen.hid, "device", FakeDevice),
                   mock.patch.object(listen, "LISTEN_S", 0.2),
                   mock.patch.object(listen.hidlist, "enumerate", return_value=[GAMEPAD, VENDOR, OTHER])]
        for p in patches:
            p.start()
            self.addCleanup(p.stop)

    def wait(self):
        for listener in list(listen._listeners.values()):
            listener.thread.join(2)

    def test_listens_to_both_collections_and_sends_nothing(self):
        lines = listen.diag_lines()
        self.assertIn("listen-only (nothing is sent), 2 collection(s) present", lines[0])
        self.wait()
        lines = listen.diag_lines()
        text = "\n".join(lines)
        self.assertEqual([], FakeDevice.writes)
        self.assertIn("if0 0001:0005: finished", text)
        self.assertIn("if1 fff0:0040: finished", text)
        self.assertIn("3 report(s)", text)
        self.assertIn("bytes that never changed: 1=80 2=80 4=00 5=59", text)
        self.assertIn("01 80 80 20 00 59", text)

    def test_opened_once(self):
        listen.diag_lines()
        first = dict(listen._listeners)
        listen.diag_lines()
        self.assertEqual(first, listen._listeners)

    def test_nothing_without_the_pad(self):
        with mock.patch.object(listen.hidlist, "enumerate", return_value=[OTHER]):
            self.assertEqual([], listen.diag_lines())
        self.assertEqual({}, listen._listeners)


if __name__ == "__main__":
    unittest.main()
