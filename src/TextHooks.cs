using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace SP2Chinese
{
    /// <summary>豁免 3D 世界空间文本、载具零件屏幕（MFD/Label）、输入框编辑值、XML 属性名、玩家/AI 呼号以及玩家聊天发言。</summary>
    internal static class MachineText
    {
        private static readonly object RoleNormal = new object();
        private static readonly object RoleExempt = new object();
        private static readonly object RoleChat = new object();
        private static readonly object RoleBilingual = new object();
        private static readonly ConditionalWeakTable<Component, object> WidgetRoleCache =
            new ConditionalWeakTable<Component, object>();

        private static object GetWidgetRole(Component c)
        {
            if (c == null) return RoleExempt;
            object cached;
            if (WidgetRoleCache.TryGetValue(c, out cached))
                return cached;

            var role = ComputeWidgetRole(c);
            WidgetRoleCache.Add(c, role);
            return role;
        }

        private static object ComputeWidgetRole(Component c)
        {
            if (c is TMPro.TMP_Text tmp)
            {
                var field = tmp.GetComponentInParent<TMPro.TMP_InputField>(true);
                if (field != null && ReferenceEquals(field.textComponent, tmp))
                    return field;
            }
            else if (c is Text uiText)
            {
                var field = uiText.GetComponentInParent<InputField>(true);
                if (field != null && ReferenceEquals(field.textComponent, uiText))
                    return field;
            }

            var kind = UiContext.ResolveWidgetRole(c);
            if (kind == 1) return RoleExempt;
            if (kind == 2) return RoleChat;
            if (kind == 3) return RoleBilingual;
            return RoleNormal;
        }

        internal static bool IsBilingual(Component c)
        {
            return c != null && ReferenceEquals(GetWidgetRole(c), RoleBilingual);
        }

        internal static bool Skip(string s, UnityEngine.Object owner)
        {
            // 3D 世界空间 TextMeshPro（座舱 Label / 贴纸文字等）属于玩家载具内容，不参与 2D 界面汉化。
            if (owner is TMPro.TextMeshPro) return true;
            if (MachineIdentifiers.Contains(s) &&
                (Translator.I == null || !Translator.I.HasContextOverride(s)))
                return true;

            if (owner is Component comp)
            {
                var role = GetWidgetRole(comp);
                if (ReferenceEquals(role, RoleExempt)) return true;
                if (role is TMPro.TMP_InputField tmpField)
                    return !tmpField.readOnly && tmpField.interactable;
                if (role is InputField uiField)
                    return !uiField.readOnly && uiField.interactable;
                if (ReferenceEquals(role, RoleChat) &&
                    s != null && s.IndexOf("> ", StringComparison.Ordinal) > 0)
                    return true;
            }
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
        private static Type _partScriptType;

        private static void EnsureInit()
        {
            if (_inited) return;
            _inited = true;
            _widgetType = AccessTools.TypeByName("Jundroo.Juicy.Widgets.Widget");
            if (_widgetType != null) _widgetIdProp = _widgetType.GetProperty("Id");
            _widgetScriptType = AccessTools.TypeByName("Jundroo.Juicy.WidgetScript");
            _partScriptType = AccessTools.TypeByName("Assets.Scripts.Craft.Parts.PartScript")
                ?? AccessTools.TypeByName("PartScript");
        }

        private static bool IsGameAssembly(Assembly asm)
        {
            if (asm == null) return true;
            var name = asm.GetName().Name;
            return string.Equals(name, "Game", StringComparison.Ordinal) ||
                   string.Equals(name, "Assembly-CSharp", StringComparison.Ordinal) ||
                   name.StartsWith("Jundroo.", StringComparison.Ordinal);
        }

        internal static int ResolveWidgetRole(Component c)
        {
            if (c == null) return 0;
            EnsureInit();

            // 挂在载具零件（PartScript，如 MFD 屏幕）下的文本一律豁免。
            if (_partScriptType != null && c.GetComponentInParent(_partScriptType) != null)
                return 1; // Exempt

            if (_widgetType == null || _widgetIdProp == null) return 0;

            var sawNameText = false;
            var sawPlainName = false;
            var sawValueText = false;
            var cur = c.transform;
            for (var depth = 0; depth < 24 && cur != null; depth++)
            {
                var go = cur.gameObject;
                if (go != null)
                {
                    var w = go.GetComponent(_widgetType);
                    if (w != null)
                    {
                        var id = _widgetIdProp.GetValue(w) as string;
                        if (!string.IsNullOrEmpty(id))
                        {
                            if (id == "player-name" || id == "logged-in-username" || id == "server-name-text")
                                return 1; // Exempt
                            if (id == "chat-messages" || id == "chat-preview-text")
                                return 2; // Chat
                            if (id == "autocomplete-value")
                                return 3; // Bilingual (Overload XML enum dropdown)
                            if (depth <= 2 && id == "name-text")
                                sawNameText = true;
                            if (depth <= 2 && id == "name")
                                sawPlainName = true;
                            if (depth <= 2 && id == "value-text")
                                sawValueText = true;
                            if (sawNameText && id == "target-root-container")
                                return 1; // Exempt
                            if (sawValueText && id == "spinner-theme")
                                return 1; // Exempt
                        }
                    }
                    if (_widgetScriptType != null)
                    {
                        var ws = go.GetComponent(_widgetScriptType);
                        if (ws != null)
                        {
                            if (!IsGameAssembly(ws.GetType().Assembly))
                                return 1; // Exempt third-party mod UI
                            if (sawPlainName && ws.GetType().Name == "PlayerListRowScript")
                                return 1; // Exempt
                        }
                    }
                }
                cur = cur.parent;
            }
            return 0;
        }

        internal static string Resolve(Component c)
        {
            if (c == null) return null;
            EnsureInit();
            var sb = new StringBuilder(128);
            var cur = c.transform;
            for (var depth = 0; depth < 24 && cur != null; depth++)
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
            var result = MachineIdentifiers.Contains(text)
                ? tr.ApplyContextOnly(text, () => UiContext.Resolve(c))
                : (tr.HasContextOverride(text)
                    ? tr.Apply(text, () => UiContext.Resolve(c))
                    : tr.Apply(text));
            if (result != text && c != null && MachineText.IsBilingual(c) &&
                !result.StartsWith(text, StringComparison.Ordinal))
            {
                result = string.Concat(text, "（", result, "）");
            }
            if (result != text && c != null)
            {
                var rec = SourceTable.GetOrCreateValue(c);
                rec.Original = text;
                rec.Translated = result;
            }
            return result;
        }

        internal static void SetTextNoRetranslate(TMPro.TMP_Text t, string text)
        {
            var prev = _replaying;
            _replaying = true;
            try { t.SetText(text); }
            finally { _replaying = prev; }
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
            FontLoader.EnsureText(s);
            RememberOriginalFont(t, font);
            if (t.font != font) t.font = font;
            if (t.fontWeight != TMPro.FontWeight.Bold) t.fontWeight = TMPro.FontWeight.Bold;
        }

        internal static void Force(TMPro.TMP_Text t, StringBuilder sb)
        {
            if (t == null || sb == null || sb.Length == 0) return;
            var font = FontLoader.Assets.Count > 0 ? FontLoader.Assets[0] : null;
            if (font == null || !Translator.ContainsCjk(sb)) return;
            FontLoader.EnsureText(sb);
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

    /// <summary>在 TextMeshProUGUI 创建时翻译序列化在 prefab 里的静态文本。</summary>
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

    /// <summary>拦截 TMP_Text.SetText(string, bool) 路径（许多面板直接调此重载而绕过 set_text）。</summary>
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
        private static bool Prefix(TMPro.TMP_Text __instance, StringBuilder sourceText)
        {
            if (Translator.I == null || sourceText == null || sourceText.Length == 0) return true;
            var before = sourceText.ToString();
            if (MachineText.Skip(before, __instance)) return true;
            var after = TmpHook.TranslateFor(__instance, before);
            if (after == before) return true;
            TmpHook.SetTextNoRetranslate(__instance, after);
            return false;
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
