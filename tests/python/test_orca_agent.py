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
        self.assertEqual(self.module.choose_print_options(info, busy=True, queued=True, cancelled=lambda: False),
                         {"dryDuring": True})

    def test_dismissing_modal_cancels_the_upload(self):
        def create_window(**options):
            options["on_close"]()

        self.module.orca.host.ui = SimpleNamespace(WINDOW_MODAL=1, create_window=create_window)
        with self.assertRaises(self.module.UploadCancelled):
            self.module.choose_print_options({}, busy=False, queued=False, cancelled=lambda: False)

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
                self.assertEqual(self.module.choose_print_options(info, busy=False, queued=True, cancelled=lambda: False),
                                 {key: True, "dryingPreset": "PETG", "dryingMinutes": 90})

    def test_modal_selects_per_job_resonance_independent_of_drying(self):
        for choice, expected in (("default", {}), ("on", {"vibrationCompensation": True}),
                                 ("off", {"vibrationCompensation": False})):
            with self.subTest(choice=choice):
                def create_window(**options):
                    self.assertIn("Resonance compensation", options["html"])
                    self.assertIn("An object was detected on the build plate", options["html"])
                    options["on_submit"]({"drying": "default", "resonance": choice})

                self.module.orca.host.ui = SimpleNamespace(WINDOW_MODAL=1, create_window=create_window)
                self.assertEqual(self.module.choose_print_options(
                    {}, busy=False, queued=True, cancelled=lambda: False,
                    plate_block_reason=self.module.OBJECT_ON_PLATE), expected)

    def test_native_bed_leveling_can_inherit_the_printer_default(self):
        status = json.loads(self.module.status_message({}, {}))
        self.assertEqual(status["print"]["support_bed_leveling"], 2)
        params = SimpleNamespace(auto_bed_leveling=2, auto_flow_cali=2)
        self.assertEqual(self.module.start_options(params), {})
        params.auto_bed_leveling = 1
        self.assertEqual(self.module.start_options(params), {"autoLeveling": True})

    def test_confirmed_object_notifies_after_a_successful_queue_upload(self):
        client = Mock()
        client.info.return_value = {}
        client.request.return_value = {"status": {}}
        client.upload.return_value = {"kobra_queue_block_reason": "object_on_build_plate"}
        self.agent.connection = (self.module.threading.Event(), client, "monitor")
        ui = SimpleNamespace(message=Mock())
        self.module.orca.host.ui = ui
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "plate.gcode"
            path.write_text("G1 X2\n")
            params = SimpleNamespace(filename=str(path), dev_id="monitor", project_name="Test", plate_index=1,
                                     auto_bed_leveling=2, auto_flow_cali=2, task_vibration_cali=False)
            with patch.object(self.module, "choose_print_options", return_value={"vibrationCompensation": True}):
                result = self.agent.start_local_print(params, None, None)

        self.assertEqual(result, self.module.OK)
        client.upload.assert_called_once()
        self.assertEqual(client.upload.call_args.args[4], {"vibrationCompensation": True})
        ui.message.assert_called_once_with(
            "Job queued due to an object on the build plate. Please remove the object, "
            "then select “Plate is clear” on the Queue tab in Kobra LAN Monitor.",
            title="Build plate issue", icon="info")

    def test_object_detected_after_upload_notifies_once_per_wait(self):
        ui = SimpleNamespace(NotificationLevel=SimpleNamespace(ImportantNotificationLevel=1), push_notification=Mock())
        self.module.orca.host.ui = ui
        blocked = {"has_queued_jobs": True, "plate_block_reason": self.module.OBJECT_ON_PLATE}

        self.agent._notify_waiting_jobs(dict(blocked, has_queued_jobs=False))
        self.agent._notify_waiting_jobs({"has_queued_jobs": True, "plate_block_reason": "plate_not_confirmed"})
        ui.push_notification.assert_not_called()
        self.agent._notify_waiting_jobs(blocked)
        self.agent._notify_waiting_jobs(blocked)
        ui.push_notification.assert_called_once_with(
            1, "Build plate issue: Job queued due to an object on the build plate. Please remove the object, "
               "then select “Plate is clear” on the Queue tab in Kobra LAN Monitor.")
        self.agent._notify_waiting_jobs({})
        self.agent._notify_waiting_jobs(blocked)
        self.assertEqual(ui.push_notification.call_count, 2)
