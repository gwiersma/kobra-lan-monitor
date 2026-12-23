"""The dictionaries of the web pages (wwwroot/lang): same texts in every language, and the same gaps in every text."""
import json
import pathlib
import re
import unittest

ROOT = pathlib.Path(__file__).resolve().parents[2]
LANGUAGES = {path.stem: json.loads(path.read_text(encoding="utf-8")) for path in (ROOT / "wwwroot" / "lang").glob("*.json")}
GAP = re.compile(r"\{\d\}")


class LanguageTests(unittest.TestCase):
    def test_every_language_of_the_app_has_a_dictionary(self):
        listed = re.findall(r'\["([a-z]{2})"\] = "', (ROOT / "src" / "Web" / "Languages.cs").read_text(encoding="utf-8"))
        self.assertEqual(sorted(listed), sorted([*LANGUAGES, "en"]))

    def test_every_language_has_the_same_texts(self):
        everything = set().union(*LANGUAGES.values())
        for language, texts in LANGUAGES.items():
            with self.subTest(language=language):
                self.assertEqual(sorted(everything - set(texts)), [], "not translated")

    def test_translations_are_filled_in_and_only_use_gaps_that_exist(self):
        for language, texts in LANGUAGES.items():
            for english, translated in texts.items():
                with self.subTest(language=language, text=english):
                    self.assertTrue(translated.strip())
                    self.assertLessEqual(set(GAP.findall(translated)), set(GAP.findall(english)))


if __name__ == "__main__":
    unittest.main()
