import sys
import tempfile
import unittest
from datetime import datetime, timezone
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
from audit_game import inspect_translation
from check_dict import check_localization, is_balanced_cjk, line_layout
from dictlib import next_build, read_tsv


class LocalizationTests(unittest.TestCase):
    def test_build_clock(self):
        now = datetime(2026, 12, 22, 11, 30, tzinfo=timezone.utc)
        for previous, expected in ((None, 202612221130), (202612211800, 202612221130),
                                   (202612221130, 202612221131), (202612221256, 202612221257),
                                   (202612312359, 202701010000)):
            self.assertEqual(next_build(previous, now), expected)
        with self.assertRaises(ValueError):
            next_build(202612321200, now)

    def test_vertical_labels(self):
        self.assertEqual(line_layout(r"G\nE\nA\nR"), line_layout(r"起\n落\n架"))
        self.assertNotEqual(line_layout(r"起\n落\n架\n"), line_layout(r"起\n落\n架"))
        self.assertNotEqual(line_layout(r"A\nB"), line_layout("甲乙"))

    def test_incomplete_outputs(self):
        for source, invalid in (
            ("<b>Fuel</b>", "燃料"),
            ("[Brake] Brake", "[FireGuns] 刹车"),
            ("Trim -20%", "配平 20%"),
            ("Lift\nDrag", "升力 阻力"),
            ("Fuel: Open the valve", "燃料：Open the valve"),
            ("Example 1: <color=#fff>Pitch</color>", "示例 1：<color=#fff>俯仰</color>"),
        ):
            with self.subTest(source=source):
                self.assertTrue(inspect_translation("UI.text", source, invalid))
        self.assertFalse(inspect_translation("UI.text", "<b>Fuel</b>", "<b>燃料</b>"))

    def test_instruction_parameters(self):
        source = r"AG2: Gear\nVTOL: -80% hover"
        origin = {source: "new22_craft_instructions_zh_cn.tsv"}
        self.assertFalse(check_localization({source: r"AG2: 起落架\nVTOL: -80% 悬停"}, origin))
        for target in (r"AG1: 起落架\nVTOL: -80% 悬停", r"AG2: 起落架\nVTOL: 80% 悬停"):
            self.assertTrue(check_localization({source: target}, origin))

    def test_empty_key_rejected_and_cjk_brackets(self):
        with tempfile.TemporaryDirectory() as tmp:
            bad = Path(tmp) / "bad.tsv"
            bad.write_text("Valid\t有效\n\t孤立值\n", encoding="utf-8")
            with self.assertRaises(SystemExit):
                read_tsv(str(bad), strict=True)
            rows, tabs = read_tsv(str(bad), strict=False)
            self.assertEqual(rows, [("Valid", "有效")])
            self.assertIn((2, -1), tabs)

        self.assertTrue(is_balanced_cjk("区域（全球）「示例」【注意】"))
        self.assertFalse(is_balanced_cjk("）反向（"))
        self.assertFalse(is_balanced_cjk("（交叉「括号）」"))


if __name__ == "__main__":
    unittest.main()
