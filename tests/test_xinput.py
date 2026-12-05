"""Tests for providers/xinput.py: Xbox controllers over Bluetooth. No hardware is needed.

The XInput DLL, Windows.Gaming.Input and the HID device list are replaced by fakes.
The case from issue #108: an Xbox One S controller over Bluetooth (045e:02fd), no
Bluetooth service guid in any device path, XInput "disconnected" battery type, and
Windows.Gaming.Input's report remain=100 of full=1000, which is not the level.

Run from the repository root:

    python -m unittest discover -s tests
"""
import importlib.util
import os
import sys
import types
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))  # tests/ helpers
import _sandbox  # noqa: E402

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, ROOT)

from providers import wgi  # noqa: E402
from providers import xinput as X  # noqa: E402



def load_app():
    """halo_battery.pyw, with its log and settings in a temporary folder."""
    real = os.environ.get("APPDATA")
    os.environ["APPDATA"] = _sandbox.mkdtemp(prefix="halo_battery_test_")
    try:
        spec = importlib.util.spec_from_file_location("halo_battery_xinput",
                                                      os.path.join(ROOT, "halo_battery.pyw"))
        hb = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(hb)
        return hb
    finally:
        if real is None:
            os.environ.pop("APPDATA", None)
        else:
            os.environ["APPDATA"] = real


class FakeDll:
    """slots: {slot: (battery type, battery level)}; other slots are empty."""

    def __init__(self, slots):
        self.slots = slots

    def XInputGetState(self, slot, state_ref):
        return X.ERROR_SUCCESS if slot in self.slots else 1167      # ERROR_DEVICE_NOT_CONNECTED

    def XInputGetBatteryInformation(self, slot, devtype, info_ref):
        info = info_ref._obj
        info.BatteryType, info.BatteryLevel = self.slots[slot]
        return X.ERROR_SUCCESS


def wgi_report(vid, pid, remain, full, status="Discharging",
               name="Dispositivo de juego  compatible con HID"):
    return wgi.WgiController({"vid": vid, "pid": pid, "status": status, "remain": remain,
                              "full": full, "name": name})


# the Xbox entry of the issue #108 diagnostics; the path is a USB-style path on purpose:
# the real one did not carry the Bluetooth service guid (or the provider would have caught it)
XBOX_BT_HID = {"vendor_id": 0x045E, "product_id": 0x02FD, "interface_number": -1,
               "usage_page": 0x0001, "usage": 0x0005, "product_string": "Xbox Bluetooth Gamepad",
               "path": b"\\\\?\\HID#VID_045E&PID_02FD&IG_00#a&1b2c3d4&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}"}


class ProviderTest(unittest.TestCase):
    def setUp(self):
        self._saved = (X.load_xinput, X.hidlist, X.wgi.query,
                       X.eightbitdo_ultimate2.read_connected, X.eightbitdo_3c.read_connected)
        # the 8BitDo dongle queries open real HID devices; tests that want an
        # answer set their own
        X.eightbitdo_ultimate2.read_connected = lambda diag: None
        X.eightbitdo_3c.read_connected = lambda diag: None

    def tearDown(self):
        (X.load_xinput, X.hidlist, X.wgi.query,
         X.eightbitdo_ultimate2.read_connected,
         X.eightbitdo_3c.read_connected) = self._saved

    def poll(self, slots, reports, hid_devices=(), paths=()):
        X.load_xinput = lambda: FakeDll(slots)
        X.hidlist = types.SimpleNamespace(
            enumerate=lambda vid=0: [d for d in hid_devices if d["vendor_id"] == vid],
            interface_paths=lambda: frozenset(paths))
        X.wgi.query = lambda diag: list(reports)
        p = X.XInputProvider()
        return p, p.poll()


class NamingTest(ProviderTest):
    """#523 review: a name may only come from the slot's own report."""

    U2 = (0x2DC8, 0x310B)
    XBOX_HID = {"vendor_id": 0x045E, "product_id": 0x02FD,
                "product_string": "Controller (Xbox One For Windows)"}

    def test_the_pad_is_named_from_its_own_wgi_report(self):
        _p, res = self.poll({0: (X.TYPE_WIRED, 0)}, [wgi_report(*self.U2, 1000, 1000)])
        self.assertEqual([s.name for s in res], ["8BitDo Ultimate 2"])

    def test_an_idle_receiver_does_not_rename_the_pad_in_the_slot(self):
        # the Ultimate 2 receiver is enumerated, but the slot holds an Xbox pad with
        # no WGI data: the generic vendor name must stay, never 8BitDo's.
        receiver = {"vendor_id": 0x2DC8, "product_id": 0x310B,
                    "product_string": "8BitDo Ultimate 2 Wireless Controller for PC"}
        _p, res = self.poll({0: (X.TYPE_NIMH, 2)}, [],
                            hid_devices=[self.XBOX_HID, receiver])
        self.assertEqual([s.name for s in res], ["Xbox controller"])

    # slot 0: an Xbox pad on its adapter; slot 1: the Ultimate 2 on its dongle ("wired")
    TWO_SLOTS = {0: (X.TYPE_NIMH, 3), 1: (X.TYPE_WIRED, 0)}
    XBOX_REPORT = (0x045E, 0x0B12, 800, 1000)

    def test_reversed_wgi_order_does_not_name_the_xbox_pad(self):
        # #523 review: Windows.Gaming.Input lists the Ultimate 2 first although it is in
        # slot 1. Equal counts do not say which report is whose, so no slot is renamed.
        _p, res = self.poll(self.TWO_SLOTS,
                            [wgi_report(*self.U2, 1000, 1000), wgi_report(*self.XBOX_REPORT)],
                            hid_devices=[self.XBOX_HID])
        self.assertEqual([s.key for s in res], ["xinput:0", "xinput:1"])
        self.assertEqual([s.name for s in res if "8BitDo" in s.name], [])

    def test_two_active_slots_keep_the_generic_name_in_slot_order_too(self):
        _p, res = self.poll(self.TWO_SLOTS,
                            [wgi_report(*self.XBOX_REPORT), wgi_report(*self.U2, 1000, 1000)],
                            hid_devices=[self.XBOX_HID])
        self.assertEqual([s.key for s in res], ["xinput:0", "xinput:1"])
        self.assertEqual([s.name for s in res if "8BitDo" in s.name], [])

    def test_one_slot_with_a_second_report_keeps_the_generic_name(self):
        # one XInput slot, but Windows.Gaming.Input also lists an Ultimate 2 (an idle
        # receiver, or a pad XInput does not see): the report is not known to be the slot's
        _p, res = self.poll({0: (X.TYPE_NIMH, 3)},
                            [wgi_report(*self.U2, 1000, 1000), wgi_report(*self.XBOX_REPORT)],
                            hid_devices=[self.XBOX_HID])
        self.assertEqual([s.name for s in res], ["Xbox controller"])

    def test_no_wgi_data_keeps_the_generic_name(self):
        receiver = {"vendor_id": 0x2DC8, "product_id": 0x310B,
                    "product_string": "8BitDo Ultimate 2 Wireless Controller for PC"}
        _p, res = self.poll({0: (X.TYPE_NIMH, 2)}, [], hid_devices=[receiver])
        self.assertEqual([s.name for s in res], ["Gamepad"])

    def test_the_vendor_id_stays_out_of_the_trusted_wgi_set(self):
        self.assertNotIn(0x2DC8, X.NAMED_VIDS)


class ThirdPartyXboxTest(ProviderTest):
    """#596: an Xbox-protocol pad under its own vendor id.

    Windows.Gaming.Input recognises it as a gamepad and reports 70 %, while
    XInput's BatteryType is "disconnected" (and sometimes "medium", which is
    only the coarse 55 % fallback). The pad's vendor id is not one of the
    names this provider knows, but with one slot and one report the pairing is
    exact, so its real percentage must be used.
    """

    PAD = (0x2C16, 0xA2B3)

    def test_issue_596_disconnected_xinput_uses_the_wgi_level(self):
        p, res = self.poll({0: (X.TYPE_DISCONNECTED, 0)},
                           [wgi_report(*self.PAD, 700, 1000,
                                      name="Xbox One Game Controller")])
        self.assertEqual([(r.key, r.name, r.level, r.charging) for r in res],
                         [("xinput:0", "Xbox One Game Controller", 70, False)])
        self.assertNotIn("battery level not reported yet", res[0].approx)

    def test_issue_596_medium_is_replaced_by_the_real_percentage(self):
        _, res = self.poll({0: (X.TYPE_ALKALINE, 2)},
                           [wgi_report(*self.PAD, 700, 1000,
                                      name="Xbox One Game Controller")])
        self.assertEqual([(r.name, r.level) for r in res],
                         [("Xbox One Game Controller", 70)])

    def test_issue_596_charging_status_passes_through(self):
        _, res = self.poll({0: (X.TYPE_DISCONNECTED, 0)},
                           [wgi_report(*self.PAD, 700, 1000, "Charging",
                                      name="Xbox One Game Controller")])
        self.assertEqual([(r.level, r.charging) for r in res], [(70, True)])

    def test_a_single_unknown_placeholder_is_still_not_a_level(self):
        _, res = self.poll({0: (X.TYPE_DISCONNECTED, 0)},
                           [wgi_report(*self.PAD, 1000, 1000,
                                      name="Xbox One Game Controller")])
        self.assertEqual([(r.level, r.charging) for r in res], [(None, False)])
        self.assertIn("battery level not reported yet", res[0].approx)


class XboxBluetoothTest(ProviderTest):
    def test_issue_108_no_ten_percent(self):
        p, res = self.poll({0: (X.TYPE_DISCONNECTED, 0)}, [wgi_report(0x045E, 0x02FD, 100, 1000)],
                           [XBOX_BT_HID], [XBOX_BT_HID["path"].decode()])
        self.assertEqual(len(res), 1)
        st = res[0]
        self.assertIsNone(st.level)                 # not the 10% of remain=100 / full=1000
        self.assertEqual((st.via, st.name), ("bluetooth", "Xbox controller"))
        self.assertIn("Windows Bluetooth devices", st.approx)
        self.assertIn("[XInput] slot 0: connected over Bluetooth", p.diagnostics())

    def test_every_bluetooth_id(self):
        for pid in X.XBOX_BLUETOOTH_PIDS:
            _, res = self.poll({0: (X.TYPE_NIMH, 3)}, [wgi_report(0x045E, pid, 820, 1000)])
            # not Windows.Gaming.Input's 82%: XInput's coarse "full" level (#236)
            self.assertEqual([(r.level, r.via) for r in res], [(100, "bluetooth")], hex(pid))

    def test_issue_236_coarse_level_when_windows_has_no_bluetooth_reading(self):
        # Xbox One S (045e:02e0) on AA cells: Windows.Gaming.Input jumps between 10, 70 and
        # 100 %, the Bluetooth reading finds nothing, XInput says alkaline / medium
        hb = load_app()
        _, res = self.poll({0: (X.TYPE_ALKALINE, 2)}, [wgi_report(0x045E, 0x02E0, 100, 1000)])
        self.assertEqual([(r.level, r.via) for r in res], [(55, "bluetooth")])
        self.assertIn("over Bluetooth", res[0].approx)
        self.assertEqual(hb.dedupe_controllers(res, []), res)
        bt = [hb.DeviceStatus("bt:x", "Xbox Wireless Controller", 82, False, True, "bluetooth",
                              kind="gamepad")]
        self.assertEqual(hb.dedupe_controllers(res, bt), [])          # Windows' value wins

    def test_usb_and_adapter_ids_keep_their_level(self):
        # Xbox One S / Series X|S / Elite 2 on USB or the Xbox Wireless Adapter
        for pid in (0x02EA, 0x0B12, 0x0B00, 0x02FF):
            _, res = self.poll({0: (X.TYPE_NIMH, 3)}, [wgi_report(0x045E, pid, 820, 1000)])
            self.assertEqual([(r.level, r.via) for r in res], [(82, "")], hex(pid))

    def test_another_vendor_with_a_bluetooth_id_number_keeps_its_level(self):
        # 0x02FD is only an Xbox Bluetooth id for Microsoft's vendor id
        GAMESIR = 0x3537
        _, res = self.poll({0: (X.TYPE_NIMH, 3)}, [wgi_report(GAMESIR, 0x02FD, 640, 1000)],
                           [{"vendor_id": GAMESIR, "product_id": 0x1010, "product_string": "GameSir",
                             "path": b"usb-gamesir", "usage_page": 1, "usage": 5}])
        self.assertEqual([(r.name, r.level, r.via) for r in res], [("GameSir controller", 64, "")])

    def test_bluetooth_entry_is_dropped_when_the_bluetooth_reading_is_on(self):
        hb = load_app()
        _, res = self.poll({0: (X.TYPE_DISCONNECTED, 0)}, [wgi_report(0x045E, 0x02FD, 100, 1000)])
        self.assertEqual(hb.dedupe_controllers(res, []), res)          # Bluetooth reading off: kept
        bt = [hb.DeviceStatus("bt:x", "Xbox Wireless Controller", 82, False, True, "bluetooth",
                              kind="gamepad")]
        self.assertEqual(hb.dedupe_controllers(res, bt), [])          # on: Windows' value only


class Ultimate3cTest(ProviderTest):
    """#553: the 3C+ dongle supplies the level for the slot it occupies."""

    C3 = (0x2DC8, 0x2069)

    def test_the_dongle_reading_is_used_for_the_one_slot(self):
        from providers.eightbitdo_3c import Reading
        X.eightbitdo_3c.read_connected = lambda diag: Reading("8BitDo Ultimate 3C+", 57,
                                                              charging_known=False)
        _p, res = self.poll({0: (X.TYPE_WIRED, 0)}, [wgi_report(*self.C3, 1000, 1000)])
        self.assertEqual([(r.name, r.level) for r in res], [("8BitDo Ultimate 3C+", 57)])

    def test_no_answer_shows_no_level_rather_than_the_placeholder(self):
        _p, res = self.poll({0: (X.TYPE_WIRED, 0)}, [wgi_report(*self.C3, 1000, 1000)])
        self.assertEqual([r.level for r in res], [None])

    def test_an_idle_dongle_next_to_another_pad_is_not_asked(self):
        asked = []
        X.eightbitdo_3c.read_connected = lambda diag: asked.append(1)
        _p, _res = self.poll({0: (X.TYPE_NIMH, 3)}, [wgi_report(*self.C3, 1000, 1000),
                                                    wgi_report(0x045E, 0x0B12, 800, 1000)])
        self.assertEqual([], asked)


class IdentifiedFakeDll(FakeDll):
    """FakeDll plus XInputGetCapabilitiesEx: ids {slot: (vid, pid)}."""

    def __init__(self, slots, ids):
        super().__init__(slots)
        self.ids = ids

    def XInputGetCapabilitiesEx(self, reserved, slot, flags, caps_ref):
        if reserved != 1 or flags != 0 or slot not in self.ids:
            return 1167
        caps = caps_ref._obj
        caps.VendorId, caps.ProductId = self.ids[slot]
        return X.ERROR_SUCCESS


class TwoPadsWith3cTest(ProviderTest):
    """#553 test build 1: with an Xbox pad on its own dongle next to the 3C+, the 3C+
    lost its level (the one-slot rule). XInput's own per-slot id pairs them exactly."""

    C3 = (0x2DC8, 0x2069)
    XBOX = (0x045E, 0x0B12)

    def setUp(self):
        super().setUp()
        from providers.eightbitdo_3c import Reading
        self.asked = []
        X.eightbitdo_3c.read_connected = lambda diag: (self.asked.append(1)
                                                       or Reading("8BitDo Ultimate 3C+", 56))

    def poll_ids(self, slots, ids, reports):
        X.load_xinput = lambda: IdentifiedFakeDll(slots, ids)
        X.hidlist = types.SimpleNamespace(enumerate=lambda vid=0: [],
                                          interface_paths=lambda: frozenset())
        X.wgi.query = lambda diag: list(reports)
        p = X.XInputProvider()
        return p, p.poll()

    def table(self, res):
        return [(r.key, r.name, r.level) for r in res]

    def test_3c_in_slot_0_and_xbox_in_slot_1(self):
        p, res = self.poll_ids({0: (X.TYPE_WIRED, 0), 1: (X.TYPE_NIMH, 2)},
                               {0: self.C3, 1: self.XBOX},
                               [wgi_report(*self.C3, 1000, 1000), wgi_report(*self.XBOX, 800, 1000)])
        self.assertEqual(self.table(res), [("xinput:0", "8BitDo Ultimate 3C+", 56),
                                           ("xinput:1", "Xbox controller", 80)])
        self.assertEqual(len(self.asked), 1)
        self.assertIn("[XInput] slot 0: id 2dc8:2069", p.diagnostics())
        self.assertIn("[XInput] slot 1: id 045e:0b12", p.diagnostics())

    def test_xbox_in_slot_0_and_3c_in_slot_1_with_reports_in_either_order(self):
        for reports in ([wgi_report(*self.C3, 1000, 1000), wgi_report(*self.XBOX, 800, 1000)],
                        [wgi_report(*self.XBOX, 800, 1000), wgi_report(*self.C3, 1000, 1000)]):
            _p, res = self.poll_ids({0: (X.TYPE_NIMH, 2), 1: (X.TYPE_WIRED, 0)},
                                    {0: self.XBOX, 1: self.C3}, reports)
            self.assertEqual(self.table(res), [("xinput:0", "Xbox controller", 80),
                                               ("xinput:1", "8BitDo Ultimate 3C+", 56)])

    def test_the_xbox_level_never_carries_the_8bitdo_name(self):
        # the reporter's symptom: the Xbox pad's percentage under the 8BitDo's name
        _p, res = self.poll_ids({0: (X.TYPE_NIMH, 2), 1: (X.TYPE_WIRED, 0)},
                                {0: self.XBOX, 1: self.C3}, [wgi_report(*self.XBOX, 800, 1000)])
        self.assertEqual([r.level for r in res if "8BitDo" in r.name], [56])

    def test_the_3c_without_an_answer_has_no_level_and_the_xbox_keeps_its_own(self):
        X.eightbitdo_3c.read_connected = lambda diag: None
        _p, res = self.poll_ids({0: (X.TYPE_WIRED, 0), 1: (X.TYPE_NIMH, 2)},
                                {0: self.C3, 1: self.XBOX},
                                [wgi_report(*self.C3, 1000, 1000), wgi_report(*self.XBOX, 800, 1000)])
        self.assertEqual(self.table(res), [("xinput:0", "8BitDo Ultimate 3C+", None),
                                           ("xinput:1", "Xbox controller", 80)])
        self.assertFalse(res[0].charging)

    def test_without_ids_two_pads_stay_as_before(self):
        # an XInput without the call (or a failing one): no slot is identified, the
        # dongle is not asked and no 8BitDo name or level is given to either slot
        _p, res = self.poll_ids({0: (X.TYPE_WIRED, 0), 1: (X.TYPE_NIMH, 2)}, {},
                                [wgi_report(*self.C3, 1000, 1000), wgi_report(*self.XBOX, 800, 1000)])
        self.assertEqual(self.table(res), [("xinput:0", "Gamepad 1", None),
                                           ("xinput:1", "Gamepad 2", 55)])
        self.assertEqual(self.asked, [])

    def test_one_slot_without_ids_still_uses_the_one_report_rule(self):
        _p, res = self.poll_ids({0: (X.TYPE_WIRED, 0)}, {}, [wgi_report(*self.C3, 1000, 1000)])
        self.assertEqual(self.table(res), [("xinput:0", "8BitDo Ultimate 3C+", 56)])

    def test_one_slot_whose_id_is_not_the_dongle_keeps_the_one_report_rule(self):
        # if XInput gives the 3C+ a generic id, build 1's behaviour stays
        _p, res = self.poll_ids({0: (X.TYPE_WIRED, 0)}, {0: (0x045E, 0x028E)},
                                [wgi_report(*self.C3, 1000, 1000)])
        self.assertEqual([r.level for r in res], [56])

    def test_two_identical_xbox_ids_are_not_paired_with_reports(self):
        _p, res = self.poll_ids({0: (X.TYPE_NIMH, 2), 1: (X.TYPE_NIMH, 3)},
                                {0: self.XBOX, 1: self.XBOX},
                                [wgi_report(*self.XBOX, 800, 1000), wgi_report(*self.XBOX, 300, 1000)])
        self.assertEqual(self.table(res), [("xinput:0", "Xbox controller 1", 55),
                                           ("xinput:1", "Xbox controller 2", 100)])
        self.assertEqual(self.asked, [])

    def test_an_xbox_id_without_its_report_keeps_the_xinput_level(self):
        _p, res = self.poll_ids({0: (X.TYPE_WIRED, 0), 1: (X.TYPE_NIMH, 2)},
                                {0: self.C3, 1: self.XBOX}, [wgi_report(*self.C3, 1000, 1000)])
        self.assertEqual(self.table(res)[1], ("xinput:1", "Xbox controller", 55))

    def test_another_vendors_report_is_not_paired(self):
        # GameSir's Windows report is a constant in some modes (#665): XInput level stays
        gs = (0x3537, 0x6701)
        _p, res = self.poll_ids({0: (X.TYPE_WIRED, 0), 1: (X.TYPE_NIMH, 2)},
                                {0: self.C3, 1: gs},
                                [wgi_report(*self.C3, 1000, 1000), wgi_report(*gs, 100, 1000)])
        self.assertEqual(self.table(res)[1], ("xinput:1", "GameSir controller", 55))

    def test_a_dongle_id_in_two_slots_identifies_neither(self):
        _p, res = self.poll_ids({0: (X.TYPE_WIRED, 0), 1: (X.TYPE_WIRED, 0)},
                                {0: self.C3, 1: self.C3}, [])
        self.assertEqual(self.asked, [])
        self.assertEqual([r.level for r in res], [None, None])


class SlotIdsTest(unittest.TestCase):
    def test_struct_layout_matches_sdl(self):
        # XINPUT_CAPABILITIES is 20 bytes; VendorId at 20, ProductId at 22, total 32
        self.assertEqual(X.ctypes.sizeof(X.XINPUT_CAPABILITIES), 20)
        self.assertEqual(X.XINPUT_CAPABILITIES_EX.VendorId.offset, 20)
        self.assertEqual(X.XINPUT_CAPABILITIES_EX.ProductId.offset, 22)
        self.assertEqual(X.ctypes.sizeof(X.XINPUT_CAPABILITIES_EX), 32)

    def test_failure_or_a_zero_vendor_is_no_identity(self):
        self.assertIsNone(X.slot_ids(None, 0))
        self.assertIsNone(X.slot_ids(lambda *a: 1167, 0))
        self.assertIsNone(X.slot_ids(lambda *a: 0, 0))           # VendorId left at 0

        def boom(*a):
            raise OSError("access violation")
        self.assertIsNone(X.slot_ids(boom, 0))

    def test_a_double_without_the_call_has_none(self):
        self.assertIsNone(X.capabilities_ex(FakeDll({})))

    @unittest.skipUnless(sys.platform == "win32", "Windows only")
    def test_the_real_xinput_has_the_ordinal(self):
        dll = X.load_xinput()
        if dll is None:
            self.skipTest("no xinput")
        self.assertIsNotNone(X.capabilities_ex(dll))


if __name__ == "__main__":
    unittest.main()
