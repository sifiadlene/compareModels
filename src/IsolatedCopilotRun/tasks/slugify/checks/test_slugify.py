import json
import sys
import unittest
from pathlib import Path

sys.path.insert(0, ".")
from slugify import slugify  # noqa: E402

CASES = {
    case["name"]: case
    for case in json.loads(Path(__file__).with_name("cases.json").read_text(encoding="utf-8"))
}


class SlugifyTests(unittest.TestCase):
    def check_case(self, name):
        case = CASES[name]
        self.assertEqual(slugify(case["input"]), case["expected"])

    def test_lowercases_and_hyphenates(self):
        self.check_case("lowercases_and_hyphenates")

    def test_collapses_separators(self):
        self.check_case("collapses_separators")

    def test_folds_accents(self):
        self.check_case("folds_accents")

    def test_keeps_digits(self):
        self.check_case("keeps_digits")

    def test_empty_result(self):
        self.check_case("empty_result")


if __name__ == "__main__":
    unittest.main()
