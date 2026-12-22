"""Analyse recorded Unity UI geometry and framebuffer evidence offline."""
from collections import defaultdict
import json
import math
import re

from PIL import Image, ImageDraw, ImageStat

PREFIXES = ("native", "1280x720", "1600x1000")
MENUS = ("home", "fly", "game", "quality", "controls-designer", "controls-world",
         "controls-character", "controls-craft", "controls-other")
PAGES = {f"{size}-{page}" for size in PREFIXES for page in MENUS} | {
    "designer", "designer-PartList", "designer-SearchParts", "designer-CraftProperties",
    "designer-Environment", "designer-UndoHistory", "designer-Menu", "flight", "flight-menu", "return"}
ANCHORS = {
    "home": "BUILD", "fly": "FLY SOLO", "game": "Unit System", "quality": "Display",
    "controls-character": "Move Backward", "controls-designer": "Undo", "controls-other": "Developer Console",
    "controls-world": "Toggle Fast Forward", "controls-craft": "Roll Left",
    "designer-PartList": "PARTS", "designer-SearchParts": "SEARCH PARTS", "designer-CraftProperties": "General",
    "designer-Environment": "ENVIRONMENT", "designer-UndoHistory": "UNDO HISTORY", "designer-Menu": "MENU",
    "flight": "AGL", "flight-menu": "Submit Bug Report", "return": "BUILD",
}
TOKEN = re.compile(r"[A-Za-z]{3,}")
KEEP = set("Alt Tab Shift Ctrl Cmd Esc DirectInput Overload XML URL VTOL SMAA FXAA MSAA FPS RPM HUD AGL "
           "GPS IAS TAS Mach KPH MPH kph mph kmh min sec Max Steam SimplePlanes Jundroo TMP".split())


def intersection(a, b):
    return max(0, min(a[2], b[2]) - max(a[0], b[0])), max(0, min(a[3], b[3]) - max(a[1], b[1]))


def excess(ink, box):
    return max(0, box[0] - ink[0], box[1] - ink[1], ink[2] - box[2], ink[3] - box[3])


def latin(text):
    return sorted(set(TOKEN.findall(re.sub(r"<[^>]+>", "", text))) - KEEP)


def foreground(frame):
    labels = frame["labels"]
    layers = [int(i) for label in labels for i in re.findall(r"/Dialog\[(\d+)\]", label["path"])]
    if layers:
        labels = [label for label in labels if f"/Dialog[{max(layers)}]" in label["path"]]
    return labels


def inspect(frame, image, protected):
    screen = (0, 0, *image.size)
    seen = []
    for label in foreground(frame):
        text = label["text"]
        ink = label["ink"]
        if not ink:
            if label.get("truncated"):
                yield "截断", label, "没有可见字形"
            continue
        w, h = intersection(ink, screen)
        if min(w, h) < 2:
            continue
        if label.get("truncated"):
            yield "截断", label, label.get("mode", "")
        if label.get("missing") or "\ufffd" in text or ("□" in label.get("visible", "") and "□" not in text):
            yield "缺字", label, label.get("missing", "")
        spill = excess(ink, label["box"])
        if spill > max(4, h * .18) or (label.get("overflow") and spill > 1):
            yield "越界", label, f'{excess(ink, label["box"]):.1f}px'
        words = latin(text)
        named = re.fullmatch(r".+  <color=#[a-fA-F0-9]+><size=\d+%>#\d+|已加载「[^」]+」", text)
        if words and not named and text not in protected:
            yield "英文复核", label, " ".join(words)
        if w < 6 or h < 6:
            continue
        crop = image.crop((max(0, math.floor(ink[0])), max(0, math.floor(ink[1])),
                           min(image.width, math.ceil(ink[2])), min(image.height, math.ceil(ink[3]))))
        if max(ImageStat.Stat(crop).stddev[:3]) < 2 and len(text.strip()) > 1:
            yield "可见性复核", label, "像素对比度低"
        for other in seen:
            dx, dy = intersection(ink, other["ink"])
            if dx > 3 and dy > 2 and dx * dy > .08 * min(w * h, math.prod(intersection(other["ink"], screen))):
                yield "重叠复核", label, other["text"][:70]
        seen.append(label)


def analyse(run, output, protected):
    issues = defaultdict(list)
    coverage = {}
    categories = (run / "categories.txt").read_text("utf-8-sig").splitlines() if (run / "categories.txt").exists() else []
    for file in sorted(run.glob("*.json")):
        name = file.stem
        frame = json.loads(file.read_text("utf8"))
        size = (frame["width"], frame["height"])
        shot = file.with_suffix(".png")
        if not shot.exists() or not frame["labels"]:
            continue
        with Image.open(shot) as image:
            if image.size != size or len(set(image.convert("L").getextrema())) < 2:
                continue
            if name.startswith(("1280x720-", "1600x1000-")) and name.split("-")[0] != "%dx%d" % size:
                continue
            labels = foreground(frame)
            key = re.sub(r"^(native|1280x720|1600x1000)-", "", name)
            anchor = ANCHORS.get(key)
            if re.fullmatch(r"parts-\d+", key):
                anchor = categories[int(key.split("-")[1])]
            if anchor and not any((item.get("source") or item["text"]) == anchor for item in labels):
                continue
            if key == "designer" and not any("/DesignerUI[" in item["path"] for item in labels):
                continue
            if name == "return" and list(size) != coverage.get("native-home", [])[:2]:
                continue
            coverage[name] = [*size, len(labels)]
            flags = list(inspect(frame, image, protected))
            if any(label.get("source") == "Sub Assemblies" for label in frame["labels"]):
                flags = [(kind, label, detail) for kind, label, detail in flags
                         if not (kind == "英文复核" and "/PartButton-" in label["path"])]
            if flags:
                overlay = ImageDraw.Draw(image)
                for kind, label, detail in flags:
                    box = label["ink"] or label["box"]
                    overlay.rectangle(box, outline="#ff4258", width=2)
                    issues[name].append(dict(kind=kind, detail=detail, **label))
                image.save(output / (name + ".png"))
    return coverage, dict(issues)
