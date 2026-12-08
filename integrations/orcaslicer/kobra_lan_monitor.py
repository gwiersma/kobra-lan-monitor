# /// script
# requires-python = ">=3.10"
# [tool.orcaslicer.plugin]
# name = "Kobra LAN Monitor"
# description = "Send prints and calibration choices to Kobra LAN Monitor and sync ACE slots."
# author = "Kobra LAN Monitor contributors"
# version = "0.2.0"
# ///

import json
import os
import re
import ssl
import tempfile
import threading
import time
import uuid
import zipfile
from contextlib import contextmanager
from pathlib import Path
from urllib.error import HTTPError
from urllib.parse import urlsplit
from urllib.request import HTTPRedirectHandler, HTTPSHandler, Request, build_opener

import orca

pa = orca.printer_agent
AGENT_ID = "kobra_lan_monitor"
AGENT_NAME = "Kobra LAN Monitor"
OPTIONS_FIELD = "kobra_start_options"
DRY_DURING_FEATURE = "kobra_dry_during"
STATUS_PATH = "/printer/objects/query?print_stats&virtual_sdcard&extruder&heater_bed"
LANES_PATH = "/server/database/item?namespace=lane_data"
OK, FAILED, UNSUPPORTED = 0, -1, -7010
STORAGE_READY = 1 << 8
FLOW_SUPPORTED = (1 << 15) | (1 << 16)


class UploadCancelled(Exception):
    pass


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


class Monitor:
    def __init__(self, base_url, key, ca_file=None):
        parsed = urlsplit(base_url)
        if parsed.scheme not in ("http", "https") or not parsed.hostname or parsed.username is not None:
            raise ValueError("Set the Kobra LAN Monitor URL in the printer preset.")
        if parsed.query or parsed.fragment:
            raise ValueError("Use a print host URL without a query or fragment.")
        if not key:
            raise ValueError("Set the slicer API key in the printer preset.")
        self.base_url = base_url.rstrip("/")
        self.headers = {"X-Api-Key": key}
        handlers = [NoRedirect()]
        if parsed.scheme == "https" and ca_file:
            handlers.append(HTTPSHandler(context=ssl.create_default_context(cafile=ca_file)))
        self.opener = build_opener(*handlers)

    def request(self, path, body=None, headers=None, timeout=8):
        request = Request(self.base_url + path, data=body, headers=self.headers | (headers or {}))
        try:
            with self.opener.open(request, timeout=timeout) as response:
                return json.load(response)["result"]
        except HTTPError as error:
            message = f"Kobra LAN Monitor returned HTTP {error.code}."
            with error:
                try:
                    details = json.load(error).get("error") or {}
                    message = details.get("message", message)
                except (ValueError, AttributeError):
                    pass
            raise ValueError(message) from None

    def info(self):
        info = self.request("/server/info")
        if OPTIONS_FIELD not in info.get("components", []):
            raise ValueError("This monitor version does not accept OrcaSlicer print options.")
        return info

    def upload(self, name, stream, size, queued, options, report, cancelled):
        boundary = uuid.uuid4().hex
        fields = {"root": "gcodes", "print": "true" if queued else "false",
                  OPTIONS_FIELD: json.dumps(options)}
        prefix = "".join(
            f"--{boundary}\r\nContent-Disposition: form-data; name=\"{field}\"\r\n\r\n{value}\r\n"
            for field, value in fields.items())
        prefix += (f"--{boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"{name}\"\r\n"
                   "Content-Type: application/octet-stream\r\n\r\n")
        prefix = prefix.encode()
        suffix = f"\r\n--{boundary}--\r\n".encode()

        def body():
            yield prefix
            sent, percent = 0, -1
            while chunk := stream.read(256 * 1024):
                if cancelled and cancelled():
                    raise UploadCancelled()
                yield chunk
                sent += len(chunk)
                progress = min(99, sent * 100 // size)
                if report and progress != percent:
                    report(1, progress, "Uploading G-code to the queue…")
                percent = progress
            if cancelled and cancelled():
                raise UploadCancelled()
            yield suffix

        return self.request("/server/files/upload", body(), {
            "Content-Type": f"multipart/form-data; boundary={boundary}",
            "Content-Length": str(len(prefix) + size + len(suffix)),
        }, timeout=60)


def start_options(params):
    # OrcaSlicer 2.5.3 passes 0=Off, 1=On, 2=Auto. Auto inherits the monitor's printer default.
    # Its print dialog passes false for vibration regardless of the user, so leave that unset.
    pairs = (("autoLeveling", params.auto_bed_leveling), ("flowCalibration", params.auto_flow_cali))
    settings = {name: mode == 1 for name, mode in pairs if mode in (0, 1)}
    if params.task_vibration_cali:
        settings["vibrationCompensation"] = True
    return settings


def choose_drying(info, busy, queued):
    support = DRY_DURING_FEATURE in info.get("components", [])
    during = ('<option value="during">During printing</option>' if support else
              '<option value="during" disabled>During printing (requires an updated monitor)</option>')
    action = "Add to queue" if queued else "Upload on hold"
    printer_status = ("The printer is busy. This job will wait for the printer and a clear build plate."
                      if busy else "The monitor starts the job when the printer and build plate are ready.")
    if not queued:
        printer_status = "This job stays on hold until you release it in Kobra LAN Monitor."
    result = orca.host.ui.show_dialog(
        title="Kobra LAN Monitor · Print options", width=450, height=285,
        html=f"""<form id="job-options">
  <p>{printer_status}</p>
  <label for="drying">Filament drying</label>
  <select id="drying">
    <option value="default">Printer default</option>
    <option value="off">Off</option>
    <option value="before">Before printing</option>
    {during}
  </select>
  <p><button type="submit">{action}</button> <button type="button" id="cancel">Cancel</button></p>
</form>
<script>
document.getElementById('job-options').addEventListener('submit', event => {{
  event.preventDefault();
  window.orca.submit({{drying: document.getElementById('drying').value}});
}});
document.getElementById('cancel').addEventListener('click', () => window.orca.close());
</script>""",
    )
    if result is None:
        raise UploadCancelled()
    drying = result.get("drying")
    if drying == "default":
        return {}
    if drying in ("off", "before"):
        return {"dryFirst": drying == "before"}
    if drying == "during" and support:
        return {"dryDuring": True}
    raise ValueError("Invalid filament drying option.")


@contextmanager
def plate_gcode(params):
    path = Path(params.filename)
    if path.suffix.lower() not in (".gcode", ".3mf"):
        raise ValueError("OrcaSlicer did not provide a G-code file or a sliced 3MF.")
    plate = max(1, params.plate_index)
    name = params.project_name or path.name
    name = re.sub(r"(?:\.(?:gcode|3mf))+$", "", name, flags=re.IGNORECASE)
    name = re.sub(r'[^\w .()-]', '_', name).strip(" .")[:80] or "OrcaSlicer print"
    if plate > 1:
        name += f"_plate{plate}"
    name += ".gcode"

    if path.suffix.lower() == ".gcode":
        with path.open("rb") as stream:
            yield name, stream, os.fstat(stream.fileno()).st_size
        return

    with zipfile.ZipFile(path) as archive:
        try:
            entry = archive.getinfo(f"Metadata/plate_{plate}.gcode")
        except KeyError:
            raise ValueError(f"The sliced project does not contain G-code for plate {plate}.") from None
        with archive.open(entry) as stream:
            yield name, stream, entry.file_size


def ams_status(lanes):
    units, unit_mask, slot_mask = [], 0, 0
    by_index = {int(lane["lane"]): lane for lane in lanes.values() if 0 <= int(lane["lane"]) < 16}
    for unit in sorted({index // 4 for index in by_index}):
        unit_mask |= 1 << unit
        trays = []
        for slot in range(4):
            index = unit * 4 + slot
            lane = by_index.get(index, {})
            material = lane.get("material", "")
            color = lane.get("color", "").lstrip("#").upper()
            color = color + "FF" if re.fullmatch(r"[0-9A-F]{6}", color) else "888888FF"
            tray = {"id": str(slot), "tag_uid": "0000000000000000", "tray_type": material}
            if material:
                slot_mask |= 1 << index
                # Orca skips trays with a blank filament ID; its unknown ID falls back to type.
                tray.update(tray_info_idx=lane.get("filament_id") or "__unknown__",
                            tray_color=color, cols=[color], ctype=1)
            else:
                tray.update(tray_info_idx="", tray_color="00000000", tray_slot_placeholder="1")
            trays.append(tray)
        units.append({"id": str(unit), "info": "0002", "tray": trays})
    return {"ams": units, "ams_exist_bits": f"{unit_mask:X}", "tray_exist_bits": f"{slot_mask:X}"}


def status_message(status, lanes):
    # This Orca device represents the upload queue. Reporting the physical printer as RUNNING
    # would disable Orca's Print dialog before the agent could submit the job.
    settings = {
        "command": "push_status", "msg": 0, "support_mqtt_alive": True,
        "sdcard": True, "home_flag": STORAGE_READY | FLOW_SUPPORTED,
        "support_send_to_sd": True, "support_bed_leveling": 1, "support_flow_calibration": True,
        "gcode_state": "IDLE", "subtask_name": "", "mc_percent": 0,
        "nozzle_temper": status.get("extruder", {}).get("temperature", 0),
        "bed_temper": status.get("heater_bed", {}).get("temperature", 0),
        "ams": ams_status(lanes),
    }
    return json.dumps({"print": settings, "t_utc": int(time.time() * 1000)})


def preset_value(key):
    preset = orca.host.preset_bundle().current_printer_preset()
    return str(preset.config_value(key) or "").strip('"')


class KobraAgent(pa.PrinterAgentBase):
    def __init__(self):
        super().__init__()
        self.callbacks = {}
        self.selected = ""
        self.connection = None
        self.snapshot = None

    def get_name(self):
        return AGENT_NAME

    def get_agent_info(self):
        return pa.AgentInfo(AGENT_ID, AGENT_NAME, "0.2.0", "Queue prints with calibration and drying choices")

    def _store(self, key, callback):
        self.callbacks[key] = callback
        return OK

    def _emit(self, key, *args):
        if (callback := self.callbacks.get(key)) is not None:
            callback(*args)

    def set_on_ssdp_msg_fn(self, fn): return self._store("ssdp", fn)
    def set_on_local_connect_fn(self, fn): return self._store("connect", fn)
    def set_on_local_message_fn(self, fn): return self._store("status", fn)
    def set_on_message_fn(self, fn): return self._store("message", fn)
    def set_on_printer_connected_fn(self, fn): return self._store("ready", fn)
    def set_on_subscribe_failure_fn(self, fn): return self._store("subscribe_failure", fn)
    def set_server_callback(self, fn): return self._store("server_error", fn)
    def set_queue_on_main_fn(self, fn): return self._store("queue_on_main", fn)

    def _announce(self, dev_id, address, model, name=AGENT_NAME):
        self._emit("ssdp", json.dumps({
            "dev_id": dev_id, "dev_ip": address, "dev_name": f"{name} (queue)", "dev_type": model,
            "dev_signal": "0", "connect_type": "lan", "bind_state": "free",
            "sec_link": "secure", "ssdp_version": "v1",
        }))

    def start_discovery(self, start, sending):
        host = preset_value("print_host") if start else ""
        if host:
            parsed = urlsplit(host if "://" in host else "http://" + host)
            if parsed.hostname:
                self._announce(parsed.hostname, parsed.netloc, preset_value("printer_model"))
        return True

    def get_user_selected_machine(self): return self.selected

    def set_user_selected_machine(self, dev_id):
        self.selected = dev_id
        return OK

    def connect_printer(self, params):
        self.disconnect_printer()
        try:
            # Keep the host URL from the connection selected by OrcaSlicer, including its port.
            host = params.host
            if not host:
                raise ValueError("Set the Kobra LAN Monitor URL in the printer preset.")
            if "://" in host:
                base_url = host
            else:
                if ":" in host and not host.startswith("["):
                    host = f"[{host}]"
                port = f":{params.port}" if params.port else ""
                scheme = "https" if params.use_ssl else "http"
                base_url = f"{scheme}://{host}{port}"
            client = Monitor(base_url, params.password, params.ca_file)
            stop = threading.Event()
            connection = (stop, client, params.dev_id or params.host)
            self.connection = connection
            model = preset_value("printer_model")
            threading.Thread(target=self._poll, args=(*connection, model), daemon=True).start()
        except (ValueError, OSError, RuntimeError) as error:
            self.disconnect_printer()
            self._emit("connect", FAILED, params.dev_id, str(error))
            return FAILED
        return OK

    def disconnect_printer(self):
        connection, self.connection = self.connection, None
        self.snapshot = None
        if connection is not None:
            connection[0].set()
        return OK

    def on_unload(self):
        self.disconnect_printer()

    def _poll(self, stop, client, dev_id, model):
        connected = False
        last_error = None
        while not stop.is_set():
            try:
                info = client.info() if not connected else None
                status = client.request(STATUS_PATH)["status"]
                lanes = client.request(LANES_PATH)["value"]
                message = status_message(status, lanes)
                if stop.is_set():
                    break
                self.snapshot = (dev_id, message, bool(lanes))
                if info is not None:
                    connected = True
                    self._announce(dev_id, urlsplit(client.base_url).netloc, model,
                                   info.get("machine_name") or AGENT_NAME)
                    self._emit("connect", OK, dev_id, "0")
                    self._emit("ready", dev_id)
                self._emit("status", dev_id, message)
                last_error = None
            except (OSError, ValueError, KeyError) as error:
                if stop.is_set():
                    break
                connected = False
                self.snapshot = None
                if str(error) != last_error:
                    last_error = str(error)
                    self._emit("connect", FAILED, dev_id, last_error)
            stop.wait(4)

    def get_filament_sync_mode(self): return pa.FilamentSyncMode.Pull

    def fetch_filament_info(self, dev_id, sync_mode):
        snapshot = self.snapshot
        if snapshot is None or snapshot[0] != dev_id or not snapshot[2]:
            return False
        self._emit("status", dev_id, snapshot[1])
        return True

    def get_camera_stream_mode(self): return pa.CameraStreamMode.None_
    def get_camera_url(self): return ""
    def send_message(self, dev_id, json_str, qos, flag): return UNSUPPORTED
    def send_message_to_printer(self, dev_id, json_str, qos, flag): return UNSUPPORTED

    def _send(self, params, update_fn, cancel_fn, queued):
        try:
            connection = self.connection
            if connection is None or (params.dev_id and connection[2] != params.dev_id):
                raise ValueError("Connect to Kobra LAN Monitor first.")
            stop, client, _ = connection

            def cancelled():
                return stop.is_set() or (cancel_fn and cancel_fn())

            info = client.info()
            if params.project_name == "verify_job":
                return OK
            if cancelled():
                return FAILED
            printer_state = client.request(STATUS_PATH)["status"].get("print_stats", {}).get("state")
            options = start_options(params) if queued else {}
            options.update(choose_drying(info, printer_state in ("printing", "paused"), queued))
            if cancelled():
                return FAILED
            if update_fn:
                update_fn(0, 0, "Preparing G-code…")
            with plate_gcode(params) as (name, stream, size):
                if size == 0:
                    raise ValueError("OrcaSlicer produced an empty G-code file.")
                client.upload(name, stream, size, queued, options, update_fn, cancelled)
        except UploadCancelled:
            return FAILED
        except (OSError, ValueError, KeyError, zipfile.BadZipFile) as error:
            print(f"[{AGENT_ID}] {error}")
            if update_fn:
                update_fn(1, 0, str(error))
            return FAILED
        if update_fn:
            update_fn(6, 100, "Job queued" if queued else "Job uploaded on hold")
        return OK

    def start_send_gcode_to_sdcard(self, params, update_fn, cancel_fn, wait_fn):
        return self._send(params, update_fn, cancel_fn, queued=False)

    def start_local_print(self, params, update_fn, cancel_fn):
        return self._send(params, update_fn, cancel_fn, queued=True)

    def start_local_print_with_record(self, params, update_fn, cancel_fn, wait_fn):
        return self.start_local_print(params, update_fn, cancel_fn)

    def start_print(self, params, update_fn, cancel_fn, wait_fn):
        return self.start_local_print(params, update_fn, cancel_fn)
    def start_sdcard_print(self, params, update_fn, cancel_fn): return UNSUPPORTED

    def bind_detect(self, dev_ip, sec_link, detect):
        detect.dev_id = self.selected or dev_ip
        detect.dev_name = AGENT_NAME
        detect.model_id = preset_value("printer_model")
        detect.connect_type = "lan"
        detect.bind_state = "free"
        return OK

    def check_cert(self): return OK
    def ping_bind(self, ping_code): return OK
    def bind(self, dev_ip, dev_id, dev_model, sec_link, timezone, improved, update_fn): return OK
    def unbind(self, dev_id): return OK
    def request_bind_ticket(self): return OK, ""


@orca.plugin
class KobraPlugin(orca.base):
    def register_capabilities(self):
        root = Path(tempfile.gettempdir())
        if hasattr(os, "getuid"):
            root /= f"orcaslicer_{os.getuid()}"
        orca.request_permissions(fs_read=[str(root / "orcaslicer_model" / "*")], threading=True)
        orca.register_capability(KobraAgent)
