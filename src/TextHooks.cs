using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace SP2Chinese
{
    /// <summary>
    /// Some text on screen is *data*, not *prose*, and translating it breaks the game.
    ///
    /// Two independent guards, because two different things go wrong:
    ///
    /// 1. <b>Editable input text</b> (<see cref="IsExempt(TMPro.TMP_Text)"/>) — the contents are
    ///    part property values (numbers, enum names, attribute names).
    ///    <c>TMP_InputField.text</c> reads back the internal <c>m_Text</c> rather than the rendered
    ///    label, so a translated label does not corrupt the stored value — but the player reads the
    ///    field and retypes what they see elsewhere, so it is still a trap.
    ///
    /// 2. <b>Machine identifiers</b> (<see cref="MachineIdentifiers"/>) — Overload's attribute-name
    ///    column and its autocomplete suggestion list display raw XML attribute names
    ///    (<c>powerMultiplier</c>, <c>burnerTemp</c>, <c>seeker</c>) that the player must retype by
    ///    hand into "New Property Name". The game matches them byte for byte, so they must stay
    ///    verbatim: translating one is how you end up typing 推力倍率 into a field that only accepts
    ///    powerMultiplier.
    ///
    /// Guard 2 is a <b>content</b> test on purpose. Two earlier attempts anchored on the widget
    /// tree — first on <c>Transform.name</c>, then on <c>Widget.Id</c> walked through
    /// <c>Widget.Parent</c> — and both failed, because the ids the game looks up
    /// (<c>attributes-container</c>, <c>name-autocomplete</c>, <c>suggestions-list</c>) live on widget
    /// nodes that are not ancestors of the text component in the transform hierarchy. Matching the
    /// string itself cannot be defeated by tree shape.
    /// </summary>
    internal static class MachineText
    {
        /// <summary>True when this text is the editable value of an input field (not its placeholder).</summary>
        internal static bool IsExempt(TMPro.TMP_Text t)
        {
            if (t == null) return true;

            var field = t.GetComponentInParent<TMPro.TMP_InputField>(true);

            // ReferenceEquals on textComponent, not GetComponentInParent alone: the placeholder is
            // also a descendant of the field but is never read back as a value, so it stays
            // translatable.
            return field != null && ReferenceEquals(field.textComponent, t);
        }

        /// <summary>Legacy uGUI equivalent of the above.</summary>
        internal static bool IsExempt(Text t)
        {
            if (t == null) return true;

            var field = t.GetComponentInParent<InputField>(true);
            return field != null && ReferenceEquals(field.textComponent, t);
        }

        /// <summary>Single decision used by every hook and by the periodic sweep.</summary>
        internal static bool Skip(string s, UnityEngine.Object owner)
        {
            if (MachineIdentifiers.Contains(s)) return true;
            if (owner is TMPro.TMP_Text t) return IsExempt(t);
            if (owner is Text u) return IsExempt(u);
            return false;
        }
    }

    /// <summary>
    /// 仅为命中的多义冲突词解析所属 UI 面板上下文（如 TexturePicker / PartProperties）。
    /// 99.99% 的普通文本不经过这里，零运行时开销。
    /// </summary>
    internal static class UiContext
    {
        private static bool _inited;
        private static Type _widgetType;
        private static PropertyInfo _widgetIdProp;
        private static Type _widgetScriptType;

        private static void EnsureInit()
        {
            if (_inited) return;
            _inited = true;
            _widgetType = AccessTools.TypeByName("Jundroo.Juicy.Widgets.Widget");
            if (_widgetType != null) _widgetIdProp = _widgetType.GetProperty("Id");
            _widgetScriptType = AccessTools.TypeByName("Jundroo.Juicy.Widgets.WidgetScript");
        }

        internal static string Resolve(Component c)
        {
            if (c == null) return null;
            EnsureInit();
            var sb = new StringBuilder(128);
            var cur = c.transform;
            for (var depth = 0; depth < 16 && cur != null; depth++)
            {
                var go = cur.gameObject;
                if (go != null)
                {
                    if (sb.Length > 0) sb.Append('/');
                    sb.Append(go.name);
                    if (_widgetType != null && _widgetIdProp != null)
                    {
                        var w = go.GetComponent(_widgetType);
                        if (w != null)
                        {
                            var id = _widgetIdProp.GetValue(w) as string;
                            if (!string.IsNullOrEmpty(id))
                            {
                                sb.Append('#').Append(id);
                            }
                        }
                    }
                    if (_widgetScriptType != null)
                    {
                        var ws = go.GetComponent(_widgetScriptType);
                        if (ws != null)
                        {
                            sb.Append(':').Append(ws.GetType().Name);
                        }
                    }
                }
                cur = cur.parent;
            }
            return sb.ToString();
        }
    }

    internal static class TmpHook
    {
        private sealed class SourceRecord
        {
            public string Original;
            public string Translated;
            public TMPro.TMP_FontAsset OriginalFont;
            public TMPro.FontWeight OriginalFontWeight;
            public bool HasOriginalFont;
        }

        // 记录每个已翻译文本组件的原文与译文，供「中英文对照」热键瞬间切换；
        // 使用 ConditionalWeakTable，UI 销毁后自动回收，不会造成内存泄漏。
        private static readonly ConditionalWeakTable<UnityEngine.Object, SourceRecord> SourceTable =
            new ConditionalWeakTable<UnityEngine.Object, SourceRecord>();

        private static bool _replaying;

        internal static string TranslateFor(Component c, string text)
        {
            if (_replaying || !ToggleKey.Enabled) return text;
            var tr = Translator.I;
            if (tr == null || string.IsNullOrEmpty(text)) return text;
            var result = tr.HasContextOverride(text)
                ? tr.Apply(text, () => UiContext.Resolve(c))
                : tr.Apply(text);
            if (result != text && c != null)
            {
                var rec = SourceTable.GetOrCreateValue(c);
                rec.Original = text;
                rec.Translated = result;
            }
            return result;
        }

        internal static void RefreshAllForToggle(bool enabled)
        {
            if (enabled)
            {
                ScanActiveScene();
                return;
            }

            _replaying = true;
            try
            {
                foreach (var t in Resources.FindObjectsOfTypeAll<TMPro.TMP_Text>())
                {
                    if (t == null || !t.gameObject.scene.IsValid()) continue;
                    if (SourceTable.TryGetValue(t, out var rec) &&
                        !string.IsNullOrEmpty(rec.Original) &&
                        t.text == rec.Translated)
                    {
                        if (rec.HasOriginalFont && rec.OriginalFont != null)
                        {
                            t.font = rec.OriginalFont;
                            t.fontWeight = rec.OriginalFontWeight;
                        }
                        t.text = rec.Original;
                    }
                }

                foreach (var t in Resources.FindObjectsOfTypeAll<Text>())
                {
                    if (t == null || !t.gameObject.scene.IsValid()) continue;
                    if (SourceTable.TryGetValue(t, out var rec) &&
                        !string.IsNullOrEmpty(rec.Original) &&
                        t.text == rec.Translated)
                    {
                        t.text = rec.Original;
                    }
                }
            }
            finally
            {
                _replaying = false;
            }
        }

        private static void RememberOriginalFont(TMPro.TMP_Text t, TMPro.TMP_FontAsset cjkFont)
        {
            if (t == null || t.font == null || t.font == cjkFont) return;
            var rec = SourceTable.GetOrCreateValue(t);
            if (!rec.HasOriginalFont)
            {
                rec.OriginalFont = t.font;
                rec.OriginalFontWeight = t.fontWeight;
                rec.HasOriginalFont = true;
            }
        }

        internal static void Force(TMPro.TMP_Text t, string s)
        {
            if (t == null || string.IsNullOrEmpty(s)) return;
            var font = FontLoader.Assets.Count > 0 ? FontLoader.Assets[0] : null;
            if (font == null || !Translator.ContainsCjk(s)) return;
            RememberOriginalFont(t, font);
            if (t.font != font) t.font = font;
            if (t.fontWeight != TMPro.FontWeight.Bold) t.fontWeight = TMPro.FontWeight.Bold;
        }

        internal static void Force(TMPro.TMP_Text t, StringBuilder sb)
        {
            if (t == null || sb == null || sb.Length == 0) return;
            var font = FontLoader.Assets.Count > 0 ? FontLoader.Assets[0] : null;
            if (font == null || !Translator.ContainsCjk(sb)) return;
            RememberOriginalFont(t, font);
            if (t.font != font) t.font = font;
            if (t.fontWeight != TMPro.FontWeight.Bold) t.fontWeight = TMPro.FontWeight.Bold;
        }

        /// <summary>
        /// Full-scene fallback sweep for serialized prefab text that slipped past Awake hooks,
        /// or when a dictionary hot-reload brings in new translations.
        /// </summary>
        internal static void ScanActiveScene()
        {
            var tr = Translator.I;
            if (tr == null) return;

            foreach (var t in Resources.FindObjectsOfTypeAll<TMPro.TMP_Text>())
            {
                if (t == null || !t.gameObject.scene.IsValid()) continue;
                var orig = t.text;
                if (string.IsNullOrEmpty(orig) || MachineText.Skip(orig, t)) continue;
                var translated = TranslateFor(t, orig);
                if (translated != orig) t.text = translated;
            }

            foreach (var t in Resources.FindObjectsOfTypeAll<Text>())
            {
                if (t == null || !t.gameObject.scene.IsValid()) continue;
                var orig = t.text;
                if (string.IsNullOrEmpty(orig) || MachineText.Skip(orig, t)) continue;
                var translated = TranslateFor(t, orig);
                if (translated != orig) t.text = translated;
            }
        }
    }

    /// <summary>
    /// Translates a text component the moment it comes into existence.
    ///
    /// This is what replaced the old every-second full sweep. Serialized prefab text never
    /// goes through <c>set_text</c> - when a dialog prefab is instantiated its TMP component
    /// deserializes <c>m_Text</c> directly and nobody calls a setter - so the sweep existed
    /// to catch exactly these.
    ///
    /// The patch target matters more than it looks: <c>TMP_Text</c> does NOT declare Awake
    /// (that v1.4.3 mistake made HarmonyX log "Could not find method for type TMPro.TMP_Text
    /// and name Awake" and abort the patch chain, leaving the mod loaded but every hook
    /// unapplied). The method lives on the concrete <c>TextMeshProUGUI</c>, and it does not
    /// even call <c>base.Awake()</c> - so patching UIBehaviour would miss TMP entirely.
    /// </summary>
    [HarmonyPatch(typeof(TMPro.TextMeshProUGUI), "Awake")]
    internal static class TmpAwakePatch
    {
        private static void Postfix(TMPro.TextMeshProUGUI __instance)
        {
            Translate(__instance);
        }

        internal static void Translate(TMPro.TMP_Text t)
        {
            if (Translator.I == null || t == null) return;
            var s = t.text;
            if (string.IsNullOrEmpty(s) || MachineText.Skip(s, t)) return;
            var r = TmpHook.TranslateFor(t, s);
            if (r != s) t.text = r;
        }
    }

    /// <summary>3D TextMeshPro components, if the game ever uses them.</summary>
    [HarmonyPatch(typeof(TMPro.TextMeshPro), "Awake")]
    internal static class Tmp3DAwakePatch
    {
        private static void Postfix(TMPro.TextMeshPro __instance)
        {
            TmpAwakePatch.Translate(__instance);
        }
    }

    /// <summary>Legacy uGUI Text. It declares no Awake of its own, so the inherited
    /// UIBehaviour.Awake is the one that actually runs - and unlike TMP, this one is
    /// reached through the normal inheritance chain.</summary>
    [HarmonyPatch(typeof(UnityEngine.EventSystems.UIBehaviour), "Awake")]
    internal static class UiAwakePatch
    {
        private static void Postfix(UnityEngine.EventSystems.UIBehaviour __instance)
        {
            var t = __instance as Text;
            if (t == null || Translator.I == null) return;
            var s = t.text;
            if (string.IsNullOrEmpty(s) || MachineText.Skip(s, t)) return;
            var r = TmpHook.TranslateFor(t, s);
            if (r != s) t.text = r;
        }
    }

    [HarmonyPatch(typeof(TMPro.TMP_Text), "set_text")]
    internal static class TmpTextPatch
    {
        private static void Prefix(TMPro.TMP_Text __instance, ref string value)
        {
            if (Translator.I == null || string.IsNullOrEmpty(value)) return;
            if (MachineText.Skip(value, __instance)) return;
            value = TmpHook.TranslateFor(__instance, value);
        }

        private static void Postfix(TMPro.TMP_Text __instance, string value)
        {
            TmpHook.Force(__instance, value);
        }
    }

    [HarmonyPatch(typeof(TMPro.TMP_Text), "SetText", new Type[] { typeof(string) })]
    internal static class TmpSetTextPatch
    {
        private static void Prefix(TMPro.TMP_Text __instance, ref string sourceText)
        {
            if (Translator.I == null || string.IsNullOrEmpty(sourceText)) return;
            if (MachineText.Skip(sourceText, __instance)) return;
            sourceText = TmpHook.TranslateFor(__instance, sourceText);
        }

        private static void Postfix(TMPro.TMP_Text __instance, string sourceText)
        {
            TmpHook.Force(__instance, sourceText);
        }
    }

    /// <summary>
    /// The overload the property setter and most of the game's own calls funnel through.
    ///
    /// Missing this one cost a whole round: the craft Instructions dialog stayed English while
    /// every other panel translated, and untranslated.txt had NO record of the text at all -
    /// proof it never reached the translator. TMP declares SetText(string), SetText(string, bool)
    /// and a family of SetText(string, float...) format helpers; a widget that fills an empty
    /// prefab by calling SetText(text, syncInputBox) bypasses set_text entirely.
    /// </summary>
    [HarmonyPatch(typeof(TMPro.TMP_Text), "SetText", new Type[] { typeof(string), typeof(bool) })]
    internal static class TmpSetTextBoolPatch
    {
        private static void Prefix(TMPro.TMP_Text __instance, ref string sourceText)
        {
            if (Translator.I == null || string.IsNullOrEmpty(sourceText)) return;
            if (MachineText.Skip(sourceText, __instance)) return;
            sourceText = TmpHook.TranslateFor(__instance, sourceText);
        }

        private static void Postfix(TMPro.TMP_Text __instance, string sourceText)
        {
            TmpHook.Force(__instance, sourceText);
        }
    }

    [HarmonyPatch(typeof(TMPro.TMP_Text), "SetText", new Type[] { typeof(StringBuilder) })]
    internal static class TmpSetSbPatch
    {
        private static void Prefix(TMPro.TMP_Text __instance, StringBuilder sourceText)
        {
            if (Translator.I == null || sourceText == null || sourceText.Length == 0) return;
            var before = sourceText.ToString();
            if (MachineText.Skip(before, __instance)) return;
            var after = TmpHook.TranslateFor(__instance, before);
            if (after == before) return;
            sourceText.Clear();
            sourceText.Append(after);
        }

        private static void Postfix(TMPro.TMP_Text __instance, StringBuilder sourceText)
        {
            TmpHook.Force(__instance, sourceText);
        }
    }

    [HarmonyPatch(typeof(Text), "set_text")]
    internal static class UiTextPatch
    {
        private static void Prefix(Text __instance, ref string value)
        {
            if (Translator.I == null || string.IsNullOrEmpty(value)) return;
            if (MachineText.Skip(value, __instance)) return;
            value = TmpHook.TranslateFor(__instance, value);
        }
    }

    /// <summary>
    /// 游戏有些逻辑直接把 <c>TextWidget.Text</c> 当数据用：
    ///
    /// 1. 「绑定输入」对话框用 <c>CenterButtonText.Text == "Remove"</c> 判断该移除还是替换；
    /// 2. 贴纸/涂装分类用按钮上的文字去匹配 <c>textureItem.Category</c>；
    /// 3. 可折叠分区用 header 的显示文字当展开状态的字典 key。
    ///
    /// 这个 getter 在 Jundroo 包里返回的是 TMP 渲染后的文字，汉化改的就是它，于是
    /// 这些比较全部落空：按钮点了没反应、分类列表变空。逐个改调用点只能追着游戏
    /// 版本跑，所以这里从源头分开——getter 返回 TextWidget 自己保存的原始字符串
    /// <c>_text</c>，显示层仍由 TMP 钩子翻译。游戏逻辑看到英文源串，玩家看到中文。
    ///
    /// <c>_text</c> 为空时（例如只有 prefab 序列化文本、从没调用过 Text setter）
    /// 退回原 getter，保持旧行为。
    /// </summary>
    [HarmonyPatch]
    internal static class TextWidgetSourceTextPatch
    {
        private static AccessTools.FieldRef<object, string> _source;

        private static bool Prepare()
        {
            var type = AccessTools.TypeByName("Jundroo.Juicy.Widgets.TextWidget");
            if (type == null)
            {
                Debug.LogWarning("[SP2Chinese] TextWidget type not found; UI logic text stays translated");
                return false;
            }
            try
            {
                _source = AccessTools.FieldRefAccess<string>(type, "_text");
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SP2Chinese] TextWidget._text not accessible: " + e.Message);
                return false;
            }
            Debug.Log("[SP2Chinese] TextWidget source-text patch ready");
            return _source != null;
        }

        private static MethodBase TargetMethod()
        {
            var type = AccessTools.TypeByName("Jundroo.Juicy.Widgets.TextWidget");
            return type == null ? null : AccessTools.PropertyGetter(type, "Text");
        }

        private static bool Prefix(object __instance, ref string __result)
        {
            var source = _source(__instance);
            if (source == null) return true;
            __result = source;
            return false;
        }
    }
}
