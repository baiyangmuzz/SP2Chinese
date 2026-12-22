using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Newtonsoft.Json;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace SP2Chinese.QA
{
    internal static class Probe
    {
        private static readonly object Sources = AccessTools.Field(AccessTools.TypeByName("SP2Chinese.TmpHook"), "SourceTable").GetValue(null);
        private static readonly MethodInfo Lookup = Sources.GetType().GetMethod("TryGetValue");

        private static string Source(TMP_Text label)
        {
            object[] args = { label, null };
            if (!(bool)Lookup.Invoke(Sources, args)) return null;
            var record = args[1];
            return (string)record.GetType().GetField("Translated").GetValue(record) == label.text
                ? (string)record.GetType().GetField("Original").GetValue(record) : null;
        }

        private static string Hierarchy(Transform node)
        {
            var path = new Stack<string>();
            for (; node; node = node.parent) path.Push(node.name + "[" + node.GetSiblingIndex() + "]");
            return string.Join("/", path);
        }

        private static float[] Bounds(Graphic label, IEnumerable<Vector3> points)
        {
            var camera = label.canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : label.canvas.worldCamera;
            var min = Vector2.positiveInfinity;
            var max = Vector2.negativeInfinity;
            foreach (var point in points)
            {
                var p = RectTransformUtility.WorldToScreenPoint(camera, label.transform.TransformPoint(point));
                min = Vector2.Min(min, p);
                max = Vector2.Max(max, p);
            }
            return new[] { min.x, Screen.height - max.y, max.x, Screen.height - min.y };
        }

        private static IEnumerable<Vector3> Corners(Rect r)
        {
            yield return r.min;
            yield return r.max;
            yield return new Vector3(r.xMin, r.yMax);
            yield return new Vector3(r.xMax, r.yMin);
        }

        private static bool Visible(Graphic label) =>
            label.isActiveAndEnabled && label.canvas && label.canvas.renderMode != RenderMode.WorldSpace &&
            !label.canvasRenderer.cull && label.canvasRenderer.GetInheritedAlpha() > .1f && label.color.a > .1f &&
            !label.GetComponentInParent<TMP_InputField>() && !label.GetComponentInParent<InputField>();

        private static bool InViewport(Graphic label, float[] bounds)
        {
            var scroll = label.GetComponentInParent<ScrollRect>();
            if (!scroll || !scroll.viewport) return true;
            var view = Bounds(label, Corners(scroll.viewport.rect).Select(point =>
                label.transform.InverseTransformPoint(scroll.viewport.TransformPoint(point))));
            var x = (bounds[0] + bounds[2]) * .5f;
            var y = (bounds[1] + bounds[3]) * .5f;
            return x >= view[0] && x <= view[2] && y >= view[1] && y <= view[3];
        }

        private static IEnumerable<object> Labels()
        {
            foreach (var t in UnityEngine.Object.FindObjectsByType<TextMeshProUGUI>(FindObjectsSortMode.None).Where(Visible))
            {
                if (string.IsNullOrWhiteSpace(t.text)) continue;
                var chars = t.textInfo.characterInfo.Take(t.textInfo.characterCount).Where(c => c.isVisible).ToArray();
                var box = Bounds(t, Corners(t.rectTransform.rect));
                if (!InViewport(t, box)) continue;
                var ink = chars.Length == 0 ? null : Bounds(t, chars.SelectMany(c => new[] { c.bottomLeft, c.bottomRight, c.topLeft, c.topRight }));
                var missing = chars.Where(c => c.character == '\uFFFD' ||
                    (c.character >= 0x3400 && c.character <= 0x9fff && (c.textElement == null || c.textElement.unicode != c.character)))
                    .Select(c => c.character).Distinct().ToArray();
                yield return new { path = Hierarchy(t.transform), text = t.text, source = Source(t), box, ink,
                    size = t.fontSize, truncated = t.isTextTruncated, overflow = t.isTextOverflowing,
                    visible = new string(chars.Select(c => c.character).ToArray()),
                    mode = t.overflowMode.ToString(), missing = new string(missing), font = t.font?.name };
            }
            foreach (var t in UnityEngine.Object.FindObjectsByType<Text>(FindObjectsSortMode.None).Where(Visible))
            {
                if (string.IsNullOrWhiteSpace(t.text)) continue;
                var vertices = t.cachedTextGenerator.verts.Select(v => v.position / t.pixelsPerUnit).ToArray();
                yield return new { path = Hierarchy(t.transform), text = t.text, size = t.fontSize,
                    box = Bounds(t, Corners(t.rectTransform.rect)), ink = vertices.Length > 0 ? Bounds(t, vertices) : null,
                    truncated = t.cachedTextGenerator.characterCountVisible < t.text.TrimEnd().Length && !t.supportRichText };
            }
        }

        internal static void Capture(string directory, string page)
        {
            var file = Path.Combine(directory, page);
            var frame = new { width = Screen.width, height = Screen.height, labels = Labels().ToArray() };
            File.WriteAllText(file + ".json", JsonConvert.SerializeObject(frame));
            ScreenCapture.CaptureScreenshot(file + ".png");
        }
    }
}
