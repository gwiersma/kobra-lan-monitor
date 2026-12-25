"""Unit tests for the profile flattening and the slicer catalog (run: python3 -m unittest discover tests/python)."""
import json
import os
import shutil
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path[:0] = [str(ROOT / "tools"), str(ROOT / "docker" / "slicer")]

from flatten_slicer_profiles import fix_for_cli, flatten, flatten_for_cli, load_all  # noqa: E402
from orca_updates import build_args, newer, parse_version  # noqa: E402
import server  # noqa: E402

PROFILES = {
    "fdm_machine_common": {"type": "machine", "name": "fdm_machine_common", "nozzle_diameter": ["0.4"],
                           "printer_model": "", "gcode_flavor": "marlin"},
    "Kobra 0.4": {"type": "machine", "name": "Kobra 0.4", "inherits": "fdm_machine_common",
                  "instantiation": "true", "printer_model": "Kobra", "nozzle_diameter": ["0.4"]},
    "Kobra 0.6": {"type": "machine", "name": "Kobra 0.6", "inherits": "Kobra 0.4",
                  "instantiation": "true", "nozzle_diameter": ["0.6"]},
    "process_base": {"type": "process", "name": "process_base", "layer_height": "0.2", "wall_loops": "2"},
    "0.20 @Kobra 0.4": {"type": "process", "name": "0.20 @Kobra 0.4", "inherits": "process_base",
                        "instantiation": "true", "compatible_printers": ["Kobra 0.4"]},
    "0.30 @Kobra 0.6": {"type": "process", "name": "0.30 @Kobra 0.6", "inherits": "process_base",
                        "instantiation": "true", "layer_height": "0.3", "compatible_printers": ["Kobra 0.6"]},
    "filament_base": {"type": "filament", "name": "filament_base", "filament_type": ["PLA"]},
    "PLA @Kobra 0.4": {"type": "filament", "name": "PLA @Kobra 0.4", "inherits": "filament_base",
                       "instantiation": "true", "filament_vendor": ["Anycubic"], "compatible_printers": ["Kobra 0.4"]},
}


class OrcaUpdateTests(unittest.TestCase):
    def test_versions(self):
        self.assertEqual(parse_version("v2.5.3"), (2, 5, 3))
        self.assertTrue(newer("2.5.10", "2.5.3"))
        self.assertFalse(newer("2.5.3", "v2.5.3"))
        for bad in ("nightly-builds", "v2.6.0-beta", "2", "2.5.3\nX=1"):
            with self.assertRaises(ValueError):
                parse_version(bad)

    def test_build_args(self):
        release = {"version": "2.5.4", "commit": "a" * 40, "sha256": {"amd64": "b" * 64, "arm64": "c" * 64}}
        self.assertEqual(build_args(release).splitlines(), [
            "ORCA_VERSION=2.5.4", f"ORCA_COMMIT={'a' * 40}", f"ORCA_SHA256_AMD64={'b' * 64}", f"ORCA_SHA256_ARM64={'c' * 64}"])


class FlattenTests(unittest.TestCase):
    def test_parents_first_child_wins(self):
        flat = flatten("Kobra 0.6", PROFILES)
        self.assertEqual(flat["nozzle_diameter"], ["0.6"])        # own value
        self.assertEqual(flat["printer_model"], "Kobra")          # from parent
        self.assertEqual(flat["gcode_flavor"], "marlin")          # from grandparent

    def test_profile_for_cli_is_complete_without_inherits(self):
        # OrcaSlicer's CLI takes a profile with an empty inherits as-is.
        flat = flatten_for_cli("process", "0.30 @Kobra 0.6", PROFILES)
        self.assertEqual(flat["inherits"], "")
        self.assertEqual(flat["from"], "User")
        self.assertEqual(flat["print_settings_id"], "0.30 @Kobra 0.6")
        self.assertNotIn("instantiation", flat)
        self.assertEqual((flat["layer_height"], flat["wall_loops"]), ("0.3", "2"))

    def test_fixes_values_the_cli_refuses(self):
        machine = fix_for_cli("machine", {
            "retraction_distances_when_cut": ["0", "12", "30"],
            "printable_area": ["0x0", "255x0", "255x255", "0x255"],
            "bed_exclude_area": ["0x0", "255x0", "255x255", "0x255", "0x0", "2x2", "2x253", "253x253", "253x2", "2x2"]})
        self.assertEqual(machine["retraction_distances_when_cut"], ["18", "12", "18"])
        self.assertEqual(machine["bed_exclude_area"], [])
        corner = ["0x0", "30x0", "30x30", "0x30"]
        kept = fix_for_cli("machine", {"printable_area": ["0x0", "255x0", "255x255", "0x255"], "bed_exclude_area": corner})
        self.assertEqual(kept["bed_exclude_area"], corner)
        filament = fix_for_cli("filament", {"filament_flush_temp": ["nil", "240"]})
        self.assertEqual(filament["filament_flush_temp"], ["0", "240"])

    def test_does_not_change_the_loaded_profiles(self):
        flatten_for_cli("machine", "Kobra 0.6", PROFILES)
        self.assertEqual(PROFILES["Kobra 0.6"]["inherits"], "Kobra 0.4")

    def test_unknown_profile_and_inherits_loop(self):
        with self.assertRaises(KeyError):
            flatten("Missing", PROFILES)
        with self.assertRaises(ValueError):
            flatten("a", {"a": {"name": "a", "inherits": "b"}, "b": {"name": "b", "inherits": "a"}})

    def test_load_all_reads_every_kind(self):
        with tempfile.TemporaryDirectory() as temp:
            for name, data in PROFILES.items():
                folder = Path(temp) / data["type"]
                folder.mkdir(exist_ok=True)
                (folder / f"{name}.json").write_text(json.dumps(data))
            self.assertEqual(set(load_all(Path(temp))), set(PROFILES))


class CatalogTests(unittest.TestCase):
    def setUp(self):
        self.catalog = server.build_catalog(PROFILES, "1.0")

    def test_only_verified_printers_when_known(self):
        catalog = server.build_catalog(PROFILES, "1.0", {"Kobra 0.4"})
        self.assertEqual([m["name"] for m in catalog["machines"]], ["Kobra 0.4"])

    def test_only_selectable_profiles(self):
        names = [item["name"] for kind in ("machines", "processes", "filaments") for item in self.catalog[kind]]
        self.assertEqual(sorted(names), sorted(n for n, d in PROFILES.items() if d.get("instantiation") == "true"))

    def test_resolved_fields_for_filtering(self):
        machine = next(m for m in self.catalog["machines"] if m["name"] == "Kobra 0.6")
        self.assertEqual((machine["model"], machine["nozzle"]), ("Kobra", "0.6"))
        filament = self.catalog["filaments"][0]
        self.assertEqual((filament["type"], filament["vendor"], filament["compatible"]),
                         ("PLA", "Anycubic", ["Kobra 0.4"]))

    def test_selection_must_be_compatible(self):
        class State:
            all = PROFILES
            catalog = self.catalog
        with tempfile.TemporaryDirectory() as temp:
            work = server.write_selection(
                {"machine": "Kobra 0.4", "process": "0.20 @Kobra 0.4", "filament": "PLA @Kobra 0.4"}, Path(temp), State)
            self.assertEqual(json.loads((work / "process.json").read_text())["layer_height"], "0.2")
            for selection, error in [
                ({"machine": "Kobra 0.6", "process": "0.20 @Kobra 0.4", "filament": "PLA @Kobra 0.4"}, "not compatible"),
                ({"machine": "Kobra 0.4", "process": "process_base", "filament": "PLA @Kobra 0.4"}, "Unknown process"),
                ({"machine": "Kobra 0.4", "process": "0.20 @Kobra 0.4"}, "must name"),
            ]:
                with self.assertRaisesRegex(server.SliceError, error):
                    server.write_selection(selection, Path(temp), State)


class OptionTests(unittest.TestCase):
    def test_values_become_profile_strings(self):
        values, arrange, orient = server.parse_options({
            "settings": {"layer_height": 0.28, "wall_loops": 3, "sparse_infill_density": 20,
                         "sparse_infill_pattern": "gyroid", "enable_support": True, "brim_width": 0},
            "arrange": False, "orient": True})
        self.assertEqual(values, {"layer_height": "0.28", "wall_loops": "3", "sparse_infill_density": "20%",
                                  "sparse_infill_pattern": "gyroid", "enable_support": "1", "brim_width": "0"})
        self.assertEqual((arrange, orient), (False, True))

    def test_defaults_when_empty(self):
        self.assertEqual(server.parse_options({}), ({}, True, False))

    def test_refuses_unknown_keys_and_bad_values(self):
        for raw in [
            {"settings": {"post_process": ["x"]}},
            {"settings": {"wall_loops": 2.5}},
            {"settings": {"wall_loops": "3"}},
            {"settings": {"wall_loops": 21}},
            {"settings": {"layer_height": 0}},
            {"settings": {"sparse_infill_density": 101}},
            {"settings": {"sparse_infill_pattern": "zig-zag"}},
            {"settings": {"enable_support": 1}},
            {"settings": {"layer_height": True}},
            {"arrange": "yes"},
            {"extra": 1},
        ]:
            with self.assertRaises(server.SliceError, msg=raw):
                server.parse_options(raw)

    def test_apply_copies_read_only_defaults(self):
        with tempfile.TemporaryDirectory() as source, tempfile.TemporaryDirectory() as work:
            for kind in server.KINDS:
                Path(source, f"{kind}.json").write_text(json.dumps({"name": kind, "layer_height": "0.2"}))
            result = server.apply_options(Path(source), Path(work), {"layer_height": "0.12"})
            self.assertEqual(json.loads((result / "process.json").read_text())["layer_height"], "0.12")
            self.assertEqual(json.loads(Path(source, "process.json").read_text())["layer_height"], "0.2")


class ImportTests(unittest.TestCase):
    """Exported Slicer Next user presets (#27)."""

    def setUp(self):
        class State:
            all = PROFILES
            catalog = server.build_catalog(PROFILES, "1.0")
        self.state = State

    def export(self, **changes):
        return {"name": "My fine", "inherits": "0.20 @Kobra 0.4", "from": "User", "print_settings_id": "My fine",
                "version": "2.0.0.7", **changes}

    def test_resolves_kind_base_and_changed_settings(self):
        resolved = server.resolve_import(self.export(layer_height="0.12", wall_loops="3", unknown_key="1"), self.state)
        self.assertEqual((resolved["kind"], resolved["base"], resolved["compatible"], resolved["layerHeight"]),
                         ("process", "0.20 @Kobra 0.4", ["Kobra 0.4"], "0.12"))
        self.assertEqual(resolved["settings"], {"layer_height": "0.12", "wall_loops": "3"})
        self.assertEqual(resolved["ignored"], ["unknown_key"])

    def test_filament_import_and_slice_selection(self):
        filament = {"name": "Silk PLA", "inherits": "PLA @Kobra 0.4", "from": "User", "filament_type": ["PLA+"]}
        resolved = server.resolve_import(filament, self.state)
        self.assertEqual((resolved["kind"], resolved["type"], resolved["vendor"]), ("filament", "PLA+", "Anycubic"))
        with tempfile.TemporaryDirectory() as temp:
            work = server.write_selection({"machine": "Kobra 0.4", "process": "My fine", "filament": "Silk PLA",
                                           "imports": {"process": self.export(wall_loops="4"), "filament": filament}},
                                          Path(temp), self.state)
            process = json.loads((work / "process.json").read_text())
            self.assertEqual((process["name"], process["print_settings_id"], process["inherits"]),
                             ("My fine", "My fine", ""))  # complete, so the CLI takes it as-is
            self.assertEqual((process["wall_loops"], process["layer_height"]), ("4", "0.2"))
            self.assertEqual(json.loads((work / "filament.json").read_text())["filament_type"], ["PLA+"])

    def test_refuses_invalid_and_incompatible_presets(self):
        for raw, error in [
            ([], "JSON object"),
            (self.export(name=""), "no valid name"),
            (self.export(inherits=""), "inherits setting is empty"),
            (self.export(inherits="process_base"), "not a selectable profile"),
            (self.export(name="0.30 @Kobra 0.6"), "built-in profile"),
            (self.export(post_process=["/bin/sh x"]), "Post-processing"),
            (self.export(layer_height=0.12), "must be text"),
            (self.export(compatible_printers=["Other printer"]), "doesn't suit"),
        ]:
            with self.assertRaisesRegex(server.SliceError, error, msg=raw):
                server.resolve_import(raw, self.state)

    def test_printer_import_slices_with_what_suits_its_base(self):
        machine = {"name": "My Kobra", "inherits": "Kobra 0.4", "from": "User", "machine_start_gcode": "G28 X",
                   "print_host": "192.0.2.1", "printhost_apikey": "secret", "printer_agent": "x", "printer_model": "Other", "odd": "1"}
        profiles = {**PROFILES, "Kobra 0.6": {**PROFILES["Kobra 0.6"], "machine_start_gcode": "G28"}}
        class State:
            all = profiles
            catalog = server.build_catalog(profiles, "1.0")
        resolved = server.resolve_import(machine, State)
        self.assertEqual((resolved["kind"], resolved["base"], resolved["model"], resolved["nozzle"]), ("machine", "Kobra 0.4", "Kobra", "0.4"))
        self.assertEqual((resolved["settings"], resolved["ignored"]), ({"machine_start_gcode": "G28 X"}, ["odd"]))
        selection = {"machine": "My Kobra", "process": "0.20 @Kobra 0.4", "filament": "PLA @Kobra 0.4", "imports": {"machine": machine}}
        with tempfile.TemporaryDirectory() as temp:
            work = server.write_selection(selection, Path(temp), State)
            written = json.loads((work / "machine.json").read_text())
            self.assertEqual((written["name"], written["printer_settings_id"], written["inherits"], written["machine_start_gcode"], written["printer_model"]),
                             ("My Kobra", "My Kobra", "", "G28 X", "Kobra"))
            self.assertNotIn("secret", (work / "machine.json").read_text())
            for kind in ("process", "filament"):
                self.assertIn("My Kobra", json.loads((work / f"{kind}.json").read_text())["compatible_printers"])
            with self.assertRaisesRegex(server.SliceError, "not compatible"):
                server.write_selection({**selection, "process": "0.30 @Kobra 0.6"}, Path(temp), State)

    def test_selection_must_match_the_import(self):
        with tempfile.TemporaryDirectory() as temp, self.assertRaisesRegex(server.SliceError, "doesn't match"):
            server.write_selection({"machine": "Kobra 0.4", "process": "Other", "filament": "PLA @Kobra 0.4",
                                    "imports": {"process": self.export()}}, Path(temp), self.state)


class TokenTests(unittest.TestCase):
    """The shared slicer token (#55)."""

    def setUp(self):
        self.saved = {key: os.environ.pop(key, None) for key in ("SLICER_TOKEN", "SLICER_TOKEN_FILE")}

    def tearDown(self):
        for key, value in self.saved.items():
            os.environ.pop(key, None)
            if value is not None:
                os.environ[key] = value

    def test_no_token_configured_allows_everything(self):
        self.assertIsNone(server.expected_token())
        self.assertTrue(server.authorized(None, None))

    def test_token_from_environment(self):
        os.environ["SLICER_TOKEN"] = "secret"
        expected = server.expected_token()
        self.assertTrue(server.authorized("Bearer secret", expected))
        for header in (None, "", "Bearer", "Bearer wrong", "secret", "Basic secret"):
            self.assertFalse(server.authorized(header, expected), header)

    def test_token_file_refuses_until_written(self):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp, "token")
            os.environ["SLICER_TOKEN_FILE"] = str(path)
            self.assertFalse(server.authorized("Bearer anything", server.expected_token()))
            path.write_text("from-file\n")
            self.assertTrue(server.authorized("Bearer from-file", server.expected_token()))


if __name__ == "__main__":
    unittest.main()
