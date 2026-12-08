import importlib.util
import json
import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import Mock, patch


AGENT_PATH = Path(__file__).resolve().parents[2] / "integrations/orcaslicer/kobra_lan_monitor.py"


class OrcaAgentTests(unittest.TestCase):
    def setUp(self):
        self.preset = {}
        orca = SimpleNamespace(
            printer_agent=SimpleNamespace(PrinterAgentBase=object),
            plugin=lambda cls: cls,
            base=object,
            host=SimpleNamespace(preset_bundle=lambda: SimpleNamespace(
                current_printer_preset=lambda: SimpleNamespace(config_value=self.preset.get))),
        )
        spec = importlib.util.spec_from_file_location("kobra_agent", AGENT_PATH)
        self.module = importlib.util.module_from_spec(spec)
        with patch.dict(sys.modules, {"orca": orca}):
            spec.loader.exec_module(self.module)
        self.agent = self.module.KobraAgent()

    def test_discovery_uses_the_same_address_id_as_orca_saved_devices(self):
        self.preset.update(print_host="https://monitor.example/prints",
                           printhost_port="8443", printer_model="Anycubic Kobra S1 Max")
        announcements = []
        self.agent.set_on_ssdp_msg_fn(lambda payload: announcements.append(json.loads(payload)))

        self.assertTrue(self.agent.start_discovery(False, False))
        self.assertEqual(announcements, [])
        self.assertTrue(self.agent.start_discovery(True, False))
        self.assertEqual(announcements[0]["dev_id"], "monitor.example:8443")
        self.assertEqual(announcements[0]["dev_ip"], "https://monitor.example:8443/prints")
        self.assertTrue(announcements[0]["dev_name"].endswith("(queue)"))

    def test_connect_keeps_https_path_port_and_key_for_matching_preset(self):
        self.preset.update(print_host="https://monitor.example/prints",
                           printhost_port="8443", printhost_apikey="current-key")
        params = SimpleNamespace(host="monitor.example", port="8443", dev_id="monitor.example:8443",
                                 use_ssl=False, password="old-key", ca_file=None)
        with patch.object(self.module.threading, "Thread"):
            self.assertEqual(self.agent.connect_printer(params), self.module.OK)

        client = self.agent.connection[1]
        self.assertEqual(client.base_url, "https://monitor.example:8443/prints")
        self.assertEqual(client.headers["X-Api-Key"], "current-key")

    def test_plugin_requests_network_access_for_the_configured_monitor(self):
        self.preset.update(printer_agent=self.module.AGENT_ID,
                           print_host="https://monitor.example:8443/prints")
        with patch.object(self.module.orca, "request_permissions", create=True) as request_permissions, \
                patch.object(self.module.orca, "register_capability", create=True):
            self.module.KobraPlugin().register_capabilities()

        self.assertEqual(request_permissions.call_args.kwargs["network_http"], ["https://monitor.example"])

    def test_bootstrap_queries_report_version_and_queue_storage_only_to_connected_device(self):
        device = "monitor.example"
        messages = []
        self.agent.set_on_local_message_fn(lambda target, payload: messages.append((target, json.loads(payload))))
        version = '{"info":{"command":"get_version"}}'
        push = '{"pushing":{"command":"pushall"}}'

        self.assertEqual(self.agent.send_message(device, version, 0, 0), self.module.UNSUPPORTED)
        self.agent.snapshot = (device, self.module.status_message({"print_stats": {"state": "printing"}}, {}), False)
        self.assertEqual(self.agent.send_message("other", push, 0, 0), self.module.UNSUPPORTED)
        self.assertEqual(self.agent.send_message(device, '{"print":{"command":"gcode_line"}}', 0, 0),
                         self.module.UNSUPPORTED)
        self.assertEqual(self.agent.send_message(device, version, 0, 0), self.module.OK)
        self.assertEqual(self.agent.send_message_to_printer(device, push, 0, 0), self.module.OK)

        self.assertEqual([target for target, _ in messages], [device, device])
        self.assertEqual(messages[0][1]["info"]["module"][0]["sw_ver"], self.module.AGENT_VERSION)
        storage = messages[1][1]["print"]
        self.assertTrue(storage["sdcard"])
        self.assertEqual(storage["gcode_state"], "IDLE")

    def test_filament_sync_reports_ace_slot_with_material_colour_and_preset(self):
        device = "monitor.example"
        lanes = {"lane5": {"lane": "4", "material": "PETG", "color": "#341234",
                           "filament_id": "OFo6n2pB"}}
        self.agent.snapshot = (device, self.module.status_message({}, lanes), True)
        messages = []
        self.agent.set_on_local_message_fn(lambda target, payload: messages.append(json.loads(payload)))

        self.assertTrue(self.agent.fetch_filament_info(device, None))
        units = messages[0]["print"]["ams"]["ams"]
        second_unit = next(unit for unit in units if unit["id"] == "1")
        tray = second_unit["tray"][0]
        self.assertEqual(tray["tray_type"], "PETG")
        self.assertEqual(tray["tray_color"], "341234FF")
        self.assertEqual(tray["tray_info_idx"], "OFo6n2pB")

    def test_modal_submit_keeps_drying_choice(self):
        def create_window(**options):
            self.assertEqual(options["style"], 1)
            self.assertIn("Add to queue", options["html"])
            options["on_submit"]({"drying": "during"})

        self.module.orca.host.ui = SimpleNamespace(WINDOW_MODAL=1, create_window=create_window)
        info = {"components": [self.module.DRY_DURING_FEATURE]}
        self.assertEqual(self.module.choose_drying(info, busy=True, queued=True, cancelled=lambda: False),
                         {"dryDuring": True})

    def test_dismissing_modal_cancels_the_upload(self):
        def create_window(**options):
            options["on_close"]()

        self.module.orca.host.ui = SimpleNamespace(WINDOW_MODAL=1, create_window=create_window)
        with self.assertRaises(self.module.UploadCancelled):
            self.module.choose_drying({}, busy=False, queued=False, cancelled=lambda: False)

    def test_modal_preserves_preset_and_time_for_both_drying_modes(self):
        info = {
            "components": [self.module.DRY_DURING_FEATURE],
            "kobra_drying": {
                "minMinutes": 60, "maxMinutes": 1440,
                "presets": [{"id": "PETG", "name": "PETG / PET", "minutes": 480,
                             "aceProTemp": 55, "ace2ProTemp": 60}],
            },
        }
        for mode, key in (("before", "dryFirst"), ("during", "dryDuring")):
            with self.subTest(mode=mode):
                def create_window(**options):
                    self.assertIn("PETG / PET · 55 / 60 °C", options["html"])
                    self.assertIn("Drying time (hours)", options["html"])
                    options["on_submit"]({"drying": mode, "preset": "PETG", "minutes": 90})

                self.module.orca.host.ui = SimpleNamespace(WINDOW_MODAL=1, create_window=create_window)
                self.assertEqual(self.module.choose_drying(info, busy=False, queued=True, cancelled=lambda: False),
                                 {key: True, "dryingPreset": "PETG", "dryingMinutes": 90})

    def test_confirmed_object_notifies_after_a_successful_queue_upload(self):
        client = Mock()
        client.info.return_value = {}
        client.request.return_value = {"status": {}}
        client.upload.return_value = {"kobra_queue_block_reason": "object_on_build_plate"}
        self.agent.connection = (self.module.threading.Event(), client, "monitor")
        ui = SimpleNamespace(NotificationLevel=SimpleNamespace(WarningNotificationLevel=1), push_notification=Mock())
        self.module.orca.host.ui = ui
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "plate.gcode"
            path.write_text("G1 X2\n")
            params = SimpleNamespace(filename=str(path), dev_id="monitor", project_name="Test", plate_index=1,
                                     auto_bed_leveling=2, auto_flow_cali=2, task_vibration_cali=False)
            with patch.object(self.module, "choose_drying", return_value={}):
                result = self.agent.start_local_print(params, None, None)

        self.assertEqual(result, self.module.OK)
        client.upload.assert_called_once()
        ui.push_notification.assert_called_once_with(1, "Job queued: an object was detected on the build plate.")
