using System;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SP2Chinese
{
    /// <summary>
    /// 把汉化更新提示写进游戏原生「新闻」面板。
    ///
    /// 不创建任何按钮、不打开浏览器。NewsScript.SetNewsText 每次写入游戏新闻时，
    /// Postfix 把通知接在原文前面；同时给原生新闻按钮加未读提醒类。
    /// </summary>
    internal static class NewsNotice
    {
        private static readonly ManualLogSource Log =
            BepInEx.Logging.Logger.CreateLogSource("SP2Chinese.NewsNotice");

        private static Type _newsType;
        private static FieldInfo _newsTextField;
        private static object _newsWidget;
        private static string _baseText;
        private static string _notice = "";
        private static bool _markedUnseen;
        private static bool _dialogShown;

        internal static void Install()
        {
            try
            {
                _newsType = AccessTools.TypeByName("Assets.Scripts.Menu.MainMenu.NewsScript");
                if (_newsType == null)
                {
                    Log.LogWarning("[SP2Chinese] NewsScript not found; news notice disabled");
                    return;
                }
                _newsTextField = AccessTools.Field(_newsType, "_newsText");
                MethodInfo target = AccessTools.Method(_newsType, "SetNewsText");
                if (_newsTextField == null || target == null)
                {
                    Log.LogWarning("[SP2Chinese] NewsScript.SetNewsText not found; news notice disabled");
                    return;
                }
                MethodInfo prefix = AccessTools.Method(typeof(NewsNotice), nameof(SetNewsTextPrefix));
                new Harmony("sp2.zh.news").Patch(target, prefix: new HarmonyMethod(prefix));
                Log.LogInfo("[SP2Chinese] news notice installed");
            }
            catch (Exception e)
            {
                Log.LogWarning("[SP2Chinese] news notice install failed: " + e.Message);
            }
        }

        /// <summary>
        /// 直接改 NewsScript 即将写入的新闻文本：游戏原文存为 base，再把汉化提示顶到最前面。
        /// 这样无论游戏新闻请求什么时候完成，最终写进面板的都是「提示 + 原文」。
        /// </summary>
        private static void SetNewsTextPrefix(ref string text)
        {
            try
            {
                if (!string.IsNullOrEmpty(text)) _baseText = text;
                if (string.IsNullOrEmpty(_notice)) return;
                text = string.IsNullOrEmpty(text)
                    ? _notice
                    : _notice + "\n\n" + text;
            }
            catch (Exception e)
            {
                Log.LogWarning("[SP2Chinese] news notice prefix failed: " + e.Message);
            }
        }

        internal static void SetNotice(string localVersion, string remoteVersion)
        {
            if (string.IsNullOrEmpty(remoteVersion)) return;
            _notice = "【汉化更新】v" + remoteVersion + " 可用（当前 v" + localVersion + "）。\n" +
                      "可以重新运行安装器，点「检查更新」自动升级；\n" +
                      "也可以到 GitHub Releases 或项目主页下载最新版。\n" +
                      "词库会继续自动更新，本提示只涉及插件本体。";
            Log.LogInfo("[SP2Chinese] news notice set: remote " + remoteVersion);
            MarkNewsUnseen();
            object widget = FindScriptWidget();
            if (widget == null) TryFindWidget();
            if (widget != null) ApplyIfNeeded(widget);
        }

        /// <summary>原生消息框：只读提示 + 「知道了」，不打开任何链接。</summary>
        private static bool TryShowDialog()
        {
            try
            {
                Type gameType = AccessTools.TypeByName("Assets.Scripts.Game");
                Type uiType = AccessTools.TypeByName("Assets.Scripts.UI.UserInterface");
                Type dialogType = AccessTools.TypeByName("Assets.Scripts.UI.MessageDialogScript");
                if (gameType == null || uiType == null || dialogType == null) return false;

                object game = gameType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)
                                       ?.GetValue(null);
                if (game == null) return false;
                object ui = gameType.GetProperty("UserInterface")?.GetValue(game);
                if (ui == null) return false;

                Type actionType = typeof(Action<>).MakeGenericType(dialogType);
                MethodInfo create = uiType.GetMethod("CreateMessageDialog",
                    new[] { typeof(string), typeof(string), typeof(string), actionType });
                if (create == null) return false;

                object dialog = create.Invoke(ui, new object[] { _notice, "汉化更新", "知道了", null });
                return dialog != null;
            }
            catch (Exception e)
            {
                Log.LogWarning("[SP2Chinese] update dialog failed: " + e.Message);
                return false;
            }
        }

        private static void ApplyIfNeeded(object widget)
        {
            if (widget == null || string.IsNullOrEmpty(_notice)) return;
            string current = GetText(widget);
            if (current != null && current.Contains(_notice)) return;
            Apply(widget);
            Log.LogInfo("[SP2Chinese] news notice applied to widget");
        }

        private static void Apply(object widget)
        {
            if (widget == null || string.IsNullOrEmpty(_notice)) return;
            string baseText = string.IsNullOrEmpty(_baseText) ? "" : _baseText;
            SetText(widget, string.IsNullOrEmpty(baseText)
                ? _notice
                : _notice + "\n\n" + baseText);
        }

        /// <summary>从 NewsScript 实例的 _newsText 字段拿控件，优先活动实例（打开的面板）。</summary>
        private static object FindScriptWidget()
        {
            try
            {
                if (_newsType == null || _newsTextField == null) return null;
                object fallback = null;
                foreach (var obj in Resources.FindObjectsOfTypeAll(_newsType))
                {
                    var mb = obj as MonoBehaviour;
                    if (mb == null || !mb.gameObject.scene.IsValid()) continue;
                    object widget = _newsTextField.GetValue(mb);
                    if (widget == null) continue;
                    if (mb.gameObject.activeInHierarchy)
                    {
                        _newsWidget = widget;
                        return widget;
                    }
                    if (fallback == null) fallback = widget;
                }
                if (fallback != null) _newsWidget = fallback;
                return fallback;
            }
            catch (Exception e)
            {
                Log.LogWarning("[SP2Chinese] find script widget failed: " + e.Message);
                return null;
            }
        }

        private static void TryFindWidget()
        {
            try
            {
                Type widgetType = AccessTools.TypeByName("Jundroo.Juicy.Widgets.Widget");
                if (widgetType == null) return;
                PropertyInfo id = widgetType.GetProperty("Id");
                if (id == null) return;
                foreach (var obj in Resources.FindObjectsOfTypeAll(widgetType))
                {
                    var mb = obj as MonoBehaviour;
                    if (mb == null || !mb.gameObject.scene.IsValid()) continue;
                    if ((id.GetValue(mb) as string) != "news-text") continue;
                    _newsWidget = mb;
                    Apply(mb);
                    Log.LogInfo("[SP2Chinese] news notice applied to news-text");
                    return;
                }
            }
            catch (Exception e)
            {
                Log.LogWarning("[SP2Chinese] news widget lookup failed: " + e.Message);
            }
        }

        private static void MarkNewsUnseen()
        {
            try
            {
                Type widgetType = AccessTools.TypeByName("Jundroo.Juicy.Widgets.Widget");
                if (widgetType == null) return;
                PropertyInfo id = widgetType.GetProperty("Id");
                MethodInfo addClass = widgetType.GetMethod("AddClass", new[] { typeof(string) });
                if (id == null || addClass == null) return;
                foreach (var obj in Resources.FindObjectsOfTypeAll(widgetType))
                {
                    var mb = obj as MonoBehaviour;
                    if (mb == null || !mb.gameObject.scene.IsValid() || !mb.gameObject.activeInHierarchy) continue;
                    if ((id.GetValue(mb) as string) == "news-button")
                    {
                        addClass.Invoke(mb, new object[] { "news-button-unseen" });
                        _markedUnseen = true;
                        return;
                    }
                }
            }
            catch (Exception e)
            {
                Log.LogWarning("[SP2Chinese] mark news unseen failed: " + e.Message);
            }
        }

        /// <summary>每秒重试：面板打开后优先写活动实例；未读提醒也在这里补。</summary>
        internal static void Tick()
        {
            if (string.IsNullOrEmpty(_notice)) return;
            if (!_markedUnseen) MarkNewsUnseen();
            if (!_dialogShown && SceneManager.GetActiveScene().name == "MainMenu")
            {
                if (TryShowDialog())
                {
                    _dialogShown = true;
                    Log.LogInfo("[SP2Chinese] update dialog shown");
                }
            }
            object widget = FindScriptWidget();
            if (widget != null) ApplyIfNeeded(widget);
        }

        private static string GetText(object widget)
        {
            try { return widget.GetType().GetProperty("Text")?.GetValue(widget) as string; }
            catch { return null; }
        }

        private static void SetText(object widget, string text)
        {
            try { widget.GetType().GetProperty("Text")?.SetValue(widget, text); }
            catch (Exception e)
            {
                Log.LogWarning("[SP2Chinese] set news text failed: " + e.Message);
            }
        }
    }
}
