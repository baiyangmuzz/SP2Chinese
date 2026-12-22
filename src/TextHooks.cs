using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace SP2Chinese
{
    internal enum WidgetKind
    {
        Normal,
        GameProtected,
        Chat,
        Bilingual,
        ExternalOrWorld
    }

    /// <summary>
    /// 区分两件正交的事：
    /// 1) Skip：是否跳过翻译（3D 文本、零件屏幕、第三方 Mod UI、游戏本体输入框/玩家名/玩家聊天、机器标识符）。
    /// 2) PreserveFont：是否禁止替换字体与字重（仅限 3D 文本、零件屏幕与第三方 Mod UI）；
    ///    游戏本体的 2D 输入框、聊天与玩家名含中文时仍应用统一中文字体，保持与界面一致的清晰字重。
    /// </summary>
    internal static class MachineText
    {
        // 绑定至多 24 层祖先链签名：任一层祖先重新挂载或脱离都会使缓存立即失效；
        // 尚处于孤立未挂载状态（parent == null）的动态模板不缓存 Normal，防止 Awake 竞态。
        private sealed class CachedRole
        {
            public int HierarchyHash;
            public int Depth;
            public WidgetKind Kind;
            public TMPro.TMP_InputField TmpInput;
            public InputField UiInput;
        }

        private static readonly ConditionalWeakTable<Component, CachedRole> WidgetRoleCache =
            new ConditionalWeakTable<Component, CachedRole>();

        private static void ComputeHierarchyStamp(Transform tr, out int hash, out int depth)
        {
            unchecked
            {
                var h = 17;
                var d = 0;
                for (var cur = tr; cur != null && d < 24; cur = cur.parent, d++)
                    h = h * 31 + cur.GetInstanceID();
                hash = h;
                depth = d;
            }
        }

        private static CachedRole GetWidgetRole(Component c)
        {
            if (c == null) return new CachedRole { Kind = WidgetKind.ExternalOrWorld };
            var tr = c.transform;
            int hash, depth;
            ComputeHierarchyStamp(tr, out hash, out depth);

            CachedRole cached;
            if (WidgetRoleCache.TryGetValue(c, out cached) &&
                cached.HierarchyHash == hash &&
                cached.Depth == depth)
                return cached;

            var kind = UiContext.ResolveWidgetKind(c);
            TMPro.TMP_InputField tmpInput = null;
            InputField uiInput = null;
            if (kind != WidgetKind.ExternalOrWorld)
            {
                if (c is TMPro.TMP_Text tmp)
                {
                    var field = tmp.GetComponentInParent<TMPro.TMP_InputField>(true);
                    if (field != null && ReferenceEquals(field.textComponent, tmp))
                        tmpInput = field;
                }
                else if (c is Text uiText)
                {
                    var field = uiText.GetComponentInParent<InputField>(true);
                    if (field != null && ReferenceEquals(field.textComponent, uiText))
                        uiInput = field;
                }
            }

            if (tr != null && tr.parent == null && kind == WidgetKind.Normal &&
                tmpInput == null && uiInput == null)
            {
                return new CachedRole { HierarchyHash = hash, Depth = depth, Kind = kind };
            }

            if (cached == null)
            {
                cached = new CachedRole();
                WidgetRoleCache.Add(c, cached);
            }
            cached.HierarchyHash = hash;
            cached.Depth = depth;
            cached.Kind = kind;
            cached.TmpInput = tmpInput;
            cached.UiInput = uiInput;
            return cached;
        }

        internal static bool IsBilingual(Component c)
        {
            return c != null && GetWidgetRole(c).Kind == WidgetKind.Bilingual;
        }

        internal static bool PreserveFont(UnityEngine.Object owner)
        {
            if (owner == null || owner is TMPro.TextMeshPro) return true;
            if (owner is Component comp)
                return GetWidgetRole(comp).Kind == WidgetKind.ExternalOrWorld;
            return false;
        }

        private static bool IsPlayerChatMessage(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            if (s.IndexOf("> ", StringComparison.Ordinal) <= 0) return false;
            // VoteKickManager 将系统投票结果以服务端 ClientId 广播，渲染为 "<color=#ffffff>Null></color> ..."，放行翻译。
            if (s.StartsWith("<color=#ffffff>Null></color> ", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("Null> ", StringComparison.Ordinal))
                return false;
            return true;
        }

        internal static bool Skip(string s, UnityEngine.Object owner)
        {
            if (owner is TMPro.TextMeshPro) return true;
            if (MachineIdentifiers.Contains(s) &&
                (Translator.I == null || !Translator.I.HasContextOverride(s)))
                return true;

            if (owner is Component comp)
            {
                var role = GetWidgetRole(comp);
                if (role.Kind == WidgetKind.ExternalOrWorld || role.Kind == WidgetKind.GameProtected)
                    return true;
                if (role.TmpInput != null)
                    return !role.TmpInput.readOnly && role.TmpInput.interactable;
                if (role.UiInput != null)
                    return !role.UiInput.readOnly && role.UiInput.interactable;
                if (role.Kind == WidgetKind.Chat && IsPlayerChatMessage(s))
                    return true;
            }
            return false;
        }
    }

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

        internal static WidgetKind ResolveWidgetKind(Component c)
        {
            if (c == null) return WidgetKind.Normal;
            EnsureInit();

            if (_partScriptType != null && c.GetComponentInParent(_partScriptType) != null)
                return WidgetKind.ExternalOrWorld;

            if (_widgetType == null || _widgetIdProp == null) return WidgetKind.Normal;

            var sawNameText = false;
            var sawPlainName = false;
            var sawValueText = false;
            var matched = WidgetKind.Normal;
            var cur = c.transform;
            for (var depth = 0; depth < 24 && cur != null; depth++)
            {
                var go = cur.gameObject;
                if (go != null)
                {
                    if (_widgetScriptType != null)
                    {
                        var ws = go.GetComponent(_widgetScriptType);
                        if (ws != null)
                        {
                            if (!IsGameAssembly(ws.GetType().Assembly))
                                return WidgetKind.ExternalOrWorld;
                            if (matched == WidgetKind.Normal && sawPlainName &&
                                ws.GetType().Name == "PlayerListRowScript")
                                matched = WidgetKind.GameProtected;
                        }
                    }
                    if (matched == WidgetKind.Normal)
                    {
                        var w = go.GetComponent(_widgetType);
                        if (w != null)
                        {
                            var id = _widgetIdProp.GetValue(w) as string;
                            if (!string.IsNullOrEmpty(id))
                            {
                                if (id == "player-name" || id == "logged-in-username" || id == "server-name-text")
                                    matched = WidgetKind.GameProtected;
                                else if (id == "chat-messages" || id == "chat-preview-text")
                                    matched = WidgetKind.Chat;
                                else if (id == "autocomplete-value" || id == "output-id")
                                    matched = WidgetKind.Bilingual;
                                else
                                {
                                    if (depth <= 2 && id == "name-text")
                                        sawNameText = true;
                                    if (depth <= 2 && id == "name")
                                        sawPlainName = true;
                                    if (depth <= 2 && id == "value-text")
                                        sawValueText = true;
                                    if (sawNameText && id == "target-root-container")
                                        matched = WidgetKind.GameProtected;
                                    else if (sawValueText && id == "spinner-theme")
                                        matched = WidgetKind.GameProtected;
                                }
                            }
                        }
                    }
                }
                cur = cur.parent;
            }
            return matched;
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
                                sb.Append('#').Append(id);
                        }
                    }
                    if (_widgetScriptType != null)
                    {
                        var ws = go.GetComponent(_widgetScriptType);
                        if (ws != null)
                            sb.Append(':').Append(ws.GetType().Name);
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
            public float OriginalSize;
            public float FittedSize;

            public void ResetSize(TMPro.TMP_Text label)
            {
                if (FittedSize > 0 && Mathf.Approximately(label.fontSize, FittedSize))
                    label.fontSize = OriginalSize;
                FittedSize = 0;
            }
        }

        private static readonly ConditionalWeakTable<UnityEngine.Object, SourceRecord> SourceTable =
            new ConditionalWeakTable<UnityEngine.Object, SourceRecord>();

        private static bool _replaying;

        private static HashSet<TMPro.TextMeshProUGUI> PendingLayout = new HashSet<TMPro.TextMeshProUGUI>();
        private static HashSet<TMPro.TextMeshProUGUI> ProcessingLayout = new HashSet<TMPro.TextMeshProUGUI>();
        private static readonly List<TMPro.TextMeshProUGUI> DeferredLayout = new List<TMPro.TextMeshProUGUI>();

        // 在当帧 LateUpdate 直接处理 PendingLayout，避免样式重刷后渲染出 1 帧原始大字号。
        internal static void FitLabels()
        {
            if (PendingLayout.Count == 0) return;
            (ProcessingLayout, PendingLayout) = (PendingLayout, ProcessingLayout);
            foreach (var label in ProcessingLayout)
            {
                if (!label || !SourceTable.TryGetValue(label, out var record)) continue;
                record.ResetSize(label);
                if (!ToggleKey.Enabled || label.enableAutoSizing || string.IsNullOrEmpty(label.text)) continue;
                var rect = label.rectTransform;
                var height = rect.rect.height - label.margin.y - label.margin.w;
                var width = rect.rect.width - label.margin.x - label.margin.z;
                if (width <= 0 || height <= 0)
                {
                    if (label.gameObject.activeInHierarchy) DeferredLayout.Add(label);
                    continue;
                }

                float scale;
                if (IsReadout(label))
                {
                    var preferred = label.GetPreferredValues(label.text);
                    scale = Mathf.Min(width / preferred.x, height / preferred.y);
                }
                else
                {
                    if (label.text != record.Translated || !Translator.ContainsCjk(label.text) ||
                        !label.text.Contains("\n")) continue;
                    var preferred = label.GetPreferredValues(label.text, width, Mathf.Infinity);
                    var lines = 1;
                    foreach (var ch in label.text) if (ch == '\n') lines++;
                    scale = height / Mathf.Max(preferred.y, lines * label.fontSize * 1.3f);
                }
                if (scale >= 1f || scale <= 0f) continue;
                record.OriginalSize = label.fontSize;
                record.FittedSize = label.fontSize * Mathf.Clamp(scale * .96f, .65f, 1f);
                label.fontSize = record.FittedSize;
            }
            ProcessingLayout.Clear();
            if (DeferredLayout.Count > 0)
            {
                for (var i = 0; i < DeferredLayout.Count; i++) PendingLayout.Add(DeferredLayout[i]);
                DeferredLayout.Clear();
            }
        }

        private static bool IsReadout(TMPro.TMP_Text label) =>
            label.overflowMode == TMPro.TextOverflowModes.Truncate && !string.IsNullOrEmpty(label.text) &&
            label.text.Length <= 16 && char.IsDigit(label.text[0]) && !MachineText.Skip(label.text, label);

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

        private static void RestoreOriginalFont(TMPro.TMP_Text t, SourceRecord rec)
        {
            rec.ResetSize(t);
            if (rec.HasOriginalFont && rec.OriginalFont != null)
            {
                t.font = rec.OriginalFont;
                t.fontWeight = rec.OriginalFontWeight;
            }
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
                    if (!SourceTable.TryGetValue(t, out var rec)) continue;
                    rec.ResetSize(t);
                    if (!string.IsNullOrEmpty(rec.Original) &&
                        t.text == rec.Translated)
                    {
                        RestoreOriginalFont(t, rec);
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

        internal static void ApplyFontAfterSet(TMPro.TMP_Text t, string s)
        {
            QueueLayout(t);
            if (t == null || string.IsNullOrEmpty(s) || !Translator.ContainsCjk(s)) return;
            FontLoader.EnsureText(s);
            if (MachineText.PreserveFont(t)) return;
            ApplyPrimaryFont(t);
        }

        internal static void ApplyFontAfterSet(TMPro.TMP_Text t, StringBuilder sb)
        {
            QueueLayout(t);
            if (t == null || sb == null || sb.Length == 0 || !Translator.ContainsCjk(sb)) return;
            FontLoader.EnsureText(sb);
            if (MachineText.PreserveFont(t)) return;
            ApplyPrimaryFont(t);
        }

        private static void QueueLayout(TMPro.TMP_Text text)
        {
            if (!(text is TMPro.TextMeshProUGUI label) || !label) return;
            if (IsReadout(label)) SourceTable.GetOrCreateValue(label);
            if (SourceTable.TryGetValue(label, out var rec) && (rec.FittedSize > 0 ||
                label.overflowMode == TMPro.TextOverflowModes.Truncate ||
                (rec.Translated != null && rec.Translated.Contains("\n")))) PendingLayout.Add(label);
        }

        private static void ApplyPrimaryFont(TMPro.TMP_Text t)
        {
            var font = FontLoader.Assets.Count > 0 ? FontLoader.Assets[0] : null;
            if (font == null) return;
            RememberOriginalFont(t, font);
            if (t.font != font) t.font = font;
            if (t.fontWeight != TMPro.FontWeight.Bold) t.fontWeight = TMPro.FontWeight.Bold;
        }

        /// <summary>
        /// 场景扫描与热重载刷新：对已记录原文且内容未变的组件优先以原始英文重译，
        /// 确保词库热更新后当前屏幕上的旧译文立即刷新为新译文。
        /// </summary>
        internal static void ScanActiveScene()
        {
            var tr = Translator.I;
            if (tr == null) return;

            foreach (var t in Resources.FindObjectsOfTypeAll<TMPro.TMP_Text>())
            {
                if (t == null || !t.gameObject.scene.IsValid()) continue;
                var current = t.text;
                if (string.IsNullOrEmpty(current)) continue;

                SourceRecord rec;
                var fromSource = SourceTable.TryGetValue(t, out rec) &&
                                 !string.IsNullOrEmpty(rec.Original) &&
                                 current == rec.Translated;
                var orig = fromSource ? rec.Original : current;
                if (MachineText.Skip(orig, t)) continue;

                var translated = TranslateFor(t, orig);
                if (translated != current)
                {
                    if (fromSource && translated == orig) RestoreOriginalFont(t, rec);
                    t.text = translated;
                }
            }

            foreach (var t in Resources.FindObjectsOfTypeAll<Text>())
            {
                if (t == null || !t.gameObject.scene.IsValid()) continue;
                var current = t.text;
                if (string.IsNullOrEmpty(current)) continue;

                SourceRecord rec;
                var fromSource = SourceTable.TryGetValue(t, out rec) &&
                                 !string.IsNullOrEmpty(rec.Original) &&
                                 current == rec.Translated;
                var orig = fromSource ? rec.Original : current;
                if (MachineText.Skip(orig, t)) continue;

                var translated = TranslateFor(t, orig);
                if (translated != current) t.text = translated;
            }
        }
    }

    [HarmonyPatch(typeof(TMPro.TextMeshProUGUI), "Awake")]
    internal static class TmpAwakePatch
    {
        private static void Postfix(TMPro.TextMeshProUGUI __instance)
        {
            if (Translator.I == null || __instance == null) return;
            var s = __instance.text;
            if (string.IsNullOrEmpty(s)) return;
            if (MachineText.Skip(s, __instance))
            {
                TmpHook.ApplyFontAfterSet(__instance, s);
                return;
            }
            var r = TmpHook.TranslateFor(__instance, s);
            if (r != s) __instance.text = r;
            else TmpHook.ApplyFontAfterSet(__instance, s);
        }
    }

    /// <summary>仅挂在 UnityEngine.UI.Text 自身重写的 OnEnable 上，避免拦截全部 UIBehaviour。</summary>
    [HarmonyPatch(typeof(Text), "OnEnable")]
    internal static class UiTextOnEnablePatch
    {
        private static void Postfix(Text __instance)
        {
            if (__instance == null || Translator.I == null) return;
            var s = __instance.text;
            if (string.IsNullOrEmpty(s) || MachineText.Skip(s, __instance)) return;
            var r = TmpHook.TranslateFor(__instance, s);
            if (r != s) __instance.text = r;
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
            TmpHook.ApplyFontAfterSet(__instance, value);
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
            TmpHook.ApplyFontAfterSet(__instance, sourceText);
        }
    }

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
            TmpHook.ApplyFontAfterSet(__instance, sourceText);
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
            TmpHook.ApplyFontAfterSet(__instance, sourceText);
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
    /// 让 TextWidget.Text getter 返回游戏内部保留的原始字符串 _text，
    /// 避免游戏逻辑把翻译后的中文显示文本拿去匹配分类名、按钮名或折叠键。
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
