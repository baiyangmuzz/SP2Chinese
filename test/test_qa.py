import sys
from pathlib import Path
import unittest
import json
from tempfile import TemporaryDirectory
from unittest.mock import patch

from PIL import Image, ImageDraw

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
from qa_visual import analyse, foreground, inspect, latin, excess, PAGES
import qa


class VisualTests(unittest.TestCase):
    def setUp(self):
        self.image = Image.new("RGB", (140, 50))
        ImageDraw.Draw(self.image).rectangle([15, 7, 35, 15], fill="white")
        self.label = dict(text="机翼", path="Root/Dialog[0]/text", ink=[10, 5, 55, 22], box=[8, 2, 60, 25])

    def kinds(self, *labels):
        return {kind for kind, _, _ in inspect(dict(labels=labels), self.image, set())}

    def test_modal(self):
        top = dict(self.label, path="Root/Dialog[1]/text")
        self.assertEqual(foreground(dict(labels=[self.label, top])), [top])
        self.assertEqual(self.kinds(self.label, top), set())

    def test_geometry(self):
        self.assertEqual(excess(self.label["ink"], self.label["box"]), 0)
        other = dict(self.label, ink=[30, 5, 82, 22])
        self.assertEqual(self.kinds(self.label, other), {"重叠复核", "越界"})
        self.assertEqual(self.kinds(dict(self.label, ink=[200, 5, 250, 20])), set())

    def test_glyphs(self):
        self.assertEqual(self.kinds(dict(self.label, truncated=True, missing="翼")), {"截断", "缺字"})
        self.assertEqual(self.kinds(dict(self.label, ink=None, truncated=True)), {"截断"})
        self.assertEqual(self.kinds(dict(self.label, text="Zoom")), {"英文复核"})
        self.assertEqual(latin("<color=#abcdef>VTOL</color> Ctrl + Shift + Z"), [])

    def test_route(self):
        self.assertEqual(len(PAGES), 37)
        self.assertIn("1280x720-controls-designer", PAGES)
        self.assertIn("flight-menu", PAGES)

    def test_coverage_requires_matching_page_and_image(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            frame = dict(width=140, height=50, labels=[dict(self.label, source="BUILD")])
            for page in ("native-home", "native-fly", "1280x720-home", "return"):
                (root / (page + ".json")).write_text(json.dumps(frame), "utf8")
                if page != "return":
                    self.image.save(root / (page + ".png"))
            coverage, issues = analyse(root, root, set())
            self.assertEqual(coverage, {"native-home": [140, 50, 1]})
            self.assertEqual(issues, {})

    def test_runtime_error_blocks_release_even_when_language_passes(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "result.txt").write_text("OK", "utf8")
            (root / "categories.txt").write_text("Wings", "utf8")
            (root / "runtime-errors.txt").write_text("test error", "utf8")
            coverage = {page: [1280, 720, 3] for page in PAGES | {"parts-0"}}
            result = dict(resources=10, rules=2, valid=True, errors=[])
            with patch.object(qa, "OUTPUT", root), patch.object(qa, "analyse", return_value=(coverage, {})), patch("builtins.print"):
                self.assertEqual(qa.report(root, root, result), 1)
                report = json.loads((root / "report.json").read_text("utf8"))
                self.assertTrue(report["localization"])
                self.assertFalse(report["passed"])
                self.assertFalse((root / "last.json").exists())
                (root / "runtime-errors.txt").unlink()
                self.assertEqual(qa.report(root, root, result), 0)
                self.assertTrue((root / "last.json").is_file())


if __name__ == "__main__":
    unittest.main()
