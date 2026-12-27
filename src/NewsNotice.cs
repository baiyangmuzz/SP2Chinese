using System;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SP2Chinese
{
    /// <summary>
    /// 把汉化更新提示接入游戏原生 UI：
    /// 1. 进入主菜单时弹出一次原生「汉化更新」消息框（只读提示 + 「知道了」）；
    /// 2. 通过 Harmony 拦截 <c>NewsScript.SetNewsText</c> / <c>NewsScript.Start</c> /
    ///    <c>NewsScript.OnWidgetInitialized</c>，将提示拼在官方新闻原文前；
    /// 3. 给原生新闻按钮加 <c>news-button-unseen</c> 未读提醒，点击新闻按钮后（即使离线）清除。
    ///
    /// 事件驱动设计：反射元数据在 <see cref="Install"/> 一次性缓存；稳态后 <see cref="Tick"/>
    /// 为 O(1) 布尔短路，不在飞行/设计器或稳态主菜单中反复扫描全场景对象。
    /// </summary>
    internal static class NewsNotice
    {
        private static readonly ManualLogSource Log =
            BepInEx.Logging.Logger.CreateLogSource("SP2Chinese.NewsNotice");

        private const string MainMenuScene = "MainMenu";
        private const string UnseenClass = "news-button-unseen";
        private const string NoticePrefix = "【汉化更新】";
        private const int MaxEnsureAttempts = 5;

        // 一次性缓存的反射句柄，避免 Tick/回调路径重复查找类型与成员。
        private static Type _newsType;
        private static FieldInfo _newsTextField;
        private static FieldInfo _cachedWhatsNewField;
        private static Type _widgetType;
        private static PropertyInfo _widgetIdProp;
        private static MethodInfo _findParentWidgetMethod;
        private static MethodInfo _findWidgetMethod;
        private static MethodInfo _addClassMethod;
        private static MethodInfo _removeClassMethod;
        private static PropertyInfo _textProp;

        private static PropertyInfo _gameInstanceProp;
        private static PropertyInfo _userInterfaceProp;
        private static MethodInfo _createDialogMethod;

        // 运行态：追踪当前主菜单场景的 NewsScript 实例，尽量不走 FindObjectsOfTypeAll。
        private static MonoBehaviour _activeNewsScript;
        private static object _activeNewsButton;
        private static string _baseText;
        private static string _notice = "";
        private static string _noticeRemote = "";
        private static bool _dialogShown;
        private static bool _userOpenedNews;
        private static bool _appliedInScene;
        private static bool _markedInScene;
        private static int _ensureAttempts;
        private static float _nextEnsureRt;

        internal static void Install()
        {
            try
            {
                CacheReflection();
                if (_newsType == null || _newsTextField == null)
                {
                    Log.LogWarning("[SP2Chinese] NewsScript not found; news notice disabled");
                    return;
                }

                var harmony = new Harmony("sp2.zh.news");
                var patched = 0;

                MethodInfo setNews = AccessTools.Method(_newsType, "SetNewsText");
                if (setNews != null)
                {
                    harmony.Patch(setNews,
                        prefix: new HarmonyMethod(AccessTools.Method(typeof(NewsNotice), nameof(SetNewsTextPrefix))));
                    patched++;
                }

                MethodInfo init = AccessTools.Method(_newsType, "OnWidgetInitialized");
                if (init != null)
                {
                    harmony.Patch(init,
                        postfix: new HarmonyMethod(AccessTools.Method(typeof(NewsNotice), nameof(OnNewsInitializedPostfix))));
                    patched++;
                }

                MethodInfo start = AccessTools.Method(_newsType, "Start");
                if (start != null)
                {
                    harmony.Patch(start,
                        postfix: new HarmonyMethod(AccessTools.Method(typeof(NewsNotice), nameof(OnNewsStartPostfix))));
                    patched++;
                }

                Type mainMenuType = AccessTools.TypeByName("Assets.Scripts.Scenes.MainMenu.MainMenuUIScript");
                MethodInfo onNewsClicked = mainMenuType == null ? null : AccessTools.Method(mainMenuType, "OnNewsClicked");
                if (onNewsClicked != null)
                {
                    harmony.Patch(onNewsClicked,
                        postfix: new HarmonyMethod(AccessTools.Method(typeof(NewsNotice), nameof(OnNewsClickedPostfix))));
                    patched++;
                }

                Log.LogInfo("[SP2Chinese] news notice installed (" + patched + " hooks)");
            }
            catch (Exception e)
            {
                Log.LogWarning("[SP2Chinese] news notice install failed: " + e.Message);
            }
        }

        private static void CacheReflection()
        {
            _newsType = AccessTools.TypeByName("Assets.Scripts.Menu.MainMenu.NewsScript");
            if (_newsType != null)
            {
                _newsTextField = AccessTools.Field(_newsType, "_newsText");
                _cachedWhatsNewField = AccessTools.Field(_newsType, "_cachedWhatsNewText");
            }

            _widgetType = AccessTools.TypeByName("Jundroo.Juicy.Widgets.Widget");
            if (_widgetType != null)
            {
                _widgetIdProp = _widgetType.GetProperty("Id");
                _findParentWidgetMethod = FindStringMethod(_widgetType, "FindParentWidget");
                _findWidgetMethod = FindStringMethod(_widgetType, "FindWidget");
                _addClassMethod = FindStringMethod(_widgetType, "AddClass");
                _removeClassMethod = FindStringMethod(_widgetType, "RemoveClass");
            }

            Type textWidgetType = AccessTools.TypeByName("Jundroo.Juicy.Widgets.TextWidget");
            if (textWidgetType != null)
                _textProp = textWidgetType.GetProperty("Text");

            Type gameType = AccessTools.TypeByName("Assets.Scripts.Game");
            Type uiType = AccessTools.TypeByName("Assets.Scripts.UI.UserInterface");
            Type dialogType = AccessTools.TypeByName("Assets.Scripts.UI.MessageDialogScript");
            if (gameType != null && uiType != null && dialogType != null)
            {
                _gameInstanceProp = gameType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
                _userInterfaceProp = gameType.GetProperty("UserInterface");
                Type actionType = typeof(Action<>).MakeGenericType(dialogType);
                _createDialogMethod = uiType.GetMethod("CreateMessageDialog",
                    new[] { typeof(string), typeof(string), typeof(string), actionType });
            }
        }

        private static MethodInfo FindStringMethod(Type type, string name)
        {
            foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.IsGenericMethodDefinition || m.Name != name) continue;
                var ps = m.GetParameters();
                if (ps.Length == 1 && ps[0].ParameterType == typeof(string)) return m;
            }
            return null;
        }

        internal static void OnSceneLoaded(string sceneName)
        {
            _activeNewsScript = null;
            _activeNewsButton = null;
            _appliedInScene = false;
            _markedInScene = false;
            _ensureAttempts = 0;
            _nextEnsureRt = 0f;
            if (sceneName == MainMenuScene && !string.IsNullOrEmpty(_notice))
                TryEnsureInMainMenu();
        }

        internal static void SetNotice(string localVersion, string remoteVersion)
        {
            if (string.IsNullOrEmpty(remoteVersion)) return;
            remoteVersion = remoteVersion.Trim();
            if (remoteVersion == _noticeRemote && !string.IsNullOrEmpty(_notice)) return;

            _noticeRemote = remoteVersion;
            _notice = NoticePrefix + "v" + remoteVersion + " 可用（当前 v" + localVersion + "）。\n" +
                      "可以重新运行安装器，点「检查更新」自动升级；\n" +
                      "也可以到 GitHub Releases 或项目主页下载最新版。\n" +
                      "词库会继续自动更新，本提示只涉及插件本体。";
            _appliedInScene = false;
            _markedInScene = false;
            _ensureAttempts = 0;
            _nextEnsureRt = 0f;
            Log.LogInfo("[SP2Chinese] news notice set: remote " + remoteVersion);

            if (SceneManager.GetActiveScene().name == MainMenuScene)
                TryEnsureInMainMenu();
        }

        /// <summary>
        /// 仅在主菜单尚未完成提示注入/弹窗时做轻量补齐；全部完成后直接 O(1) 返回。
        /// </summary>
        internal static void Tick()
        {
            if (string.IsNullOrEmpty(_notice)) return;
            if (_dialogShown && _appliedInScene && (_markedInScene || _userOpenedNews)) return;
            if (_ensureAttempts >= MaxEnsureAttempts) return;
            var nowRt = Time.realtimeSinceStartup;
            if (nowRt < _nextEnsureRt) return;
            if (SceneManager.GetActiveScene().name != MainMenuScene) return;

            _ensureAttempts++;
            _nextEnsureRt = nowRt + (_ensureAttempts * 2f);
            TryEnsureInMainMenu();
        }

        private static void TryEnsureInMainMenu()
        {
            if (!_markedInScene && !_userOpenedNews)
                MarkNewsUnseen();

            if (!_dialogShown && TryShowDialog())
            {
                _dialogShown = true;
                Log.LogInfo("[SP2Chinese] update dialog shown");
            }

            if (!_appliedInScene)
            {
                object widget = GetLiveNewsTextWidget();
                if (widget != null && ApplyIfNeeded(widget))
                    _appliedInScene = true;
            }
        }

        /// <summary>
        /// 拦截 NewsScript.SetNewsText：保存游戏原文为 base，再把汉化提示顶到最前面。
        /// </summary>
        private static void SetNewsTextPrefix(MonoBehaviour __instance, ref string text)
        {
            try
            {
                if (__instance != null) _activeNewsScript = __instance;
                if (!string.IsNullOrEmpty(text))
                {
                    if (!string.IsNullOrEmpty(_notice) && text.Contains(_notice))
                    {
                        _appliedInScene = true;
                        return;
                    }
                    _baseText = text;
                }
                if (string.IsNullOrEmpty(_notice)) return;

                text = string.IsNullOrEmpty(text)
                    ? _notice
                    : _notice + "\n\n" + text;
                _appliedInScene = true;
            }
            catch (Exception e)
            {
                Log.LogWarning("[SP2Chinese] news notice prefix failed: " + e.Message);
            }
        }

        /// <summary>
        /// 捕获主菜单里的 NewsScript 实例与 news-button，省去全场景反射扫描。
        /// </summary>
        private static void OnNewsInitializedPostfix(MonoBehaviour __instance, object widget)
        {
            try
            {
                _activeNewsScript = __instance;
                _activeNewsButton = FindNewsButtonFromWidget(widget);
                if (!string.IsNullOrEmpty(_notice) && !_userOpenedNews)
                    MarkNewsUnseen();
            }
            catch (Exception e)
            {
                Log.LogWarning("[SP2Chinese] news init postfix failed: " + e.Message);
            }
        }

        /// <summary>
        /// 从飞行/设计器返回主菜单时，NewsScript.Start 直接用 _cachedWhatsNewText 覆盖 _newsText.Text，
        /// 不再走 SetNewsText；这里当帧补回汉化提示，且不丢失原新闻文本。
        /// </summary>
        private static void OnNewsStartPostfix(MonoBehaviour __instance)
        {
            try
            {
                _activeNewsScript = __instance;
                if (string.IsNullOrEmpty(_notice)) return;
                object textWidget = _newsTextField == null ? null : _newsTextField.GetValue(__instance);
                if (textWidget != null && ApplyIfNeeded(textWidget))
                    _appliedInScene = true;
            }
            catch (Exception e)
            {
                Log.LogWarning("[SP2Chinese] news start postfix failed: " + e.Message);
            }
        }

        /// <summary>
        /// 玩家点开新闻后即视为已读；即便处于离线状态（CurrentNotificationKey 为 null），
        /// 也同步清除未读提醒类，避免红点常驻消不掉。
        /// </summary>
        private static void OnNewsClickedPostfix(object widget)
        {
            try
            {
                _userOpenedNews = true;
                if (widget != null && _removeClassMethod != null)
                    _removeClassMethod.Invoke(widget, new object[] { UnseenClass });
            }
            catch (Exception e)
            {
                Log.LogWarning("[SP2Chinese] news clicked postfix failed: " + e.Message);
            }
        }

        /// <summary>原生消息框：只读提示 + 「知道了」，不打开任何链接。</summary>
        private static bool TryShowDialog()
        {
            try
            {
                if (_gameInstanceProp == null || _userInterfaceProp == null || _createDialogMethod == null)
                    return false;

                object game = _gameInstanceProp.GetValue(null);
                if (game == null) return false;
                object ui = _userInterfaceProp.GetValue(game);
                if (ui == null) return false;

                object dialog = _createDialogMethod.Invoke(ui, new object[] { _notice, "汉化更新", "知道了", null });
                return dialog != null;
            }
            catch (Exception e)
            {
                Log.LogWarning("[SP2Chinese] update dialog failed: " + e.Message);
                return false;
            }
        }

        private static bool ApplyIfNeeded(object widget)
        {
            if (widget == null || string.IsNullOrEmpty(_notice)) return false;

            string current = GetText(widget);
            if (current != null && current.Contains(_notice)) return true;

            // 保护游戏原新闻：优先用 _baseText，其次从 NewsScript._cachedWhatsNewText 或剥离旧提示后的当前文本兜底。
            string baseText = ResolveBaseText(current);
            if (!SetText(widget, string.IsNullOrEmpty(baseText)
                ? _notice
                : _notice + "\n\n" + baseText))
                return false;
            Log.LogInfo("[SP2Chinese] news notice applied to widget");
            return true;
        }

        private static string StripExistingNotice(string text)
        {
            if (string.IsNullOrEmpty(text) || !text.StartsWith(NoticePrefix, StringComparison.Ordinal))
                return text;
            var sep = text.IndexOf("\n\n", StringComparison.Ordinal);
            return sep >= 0 ? text.Substring(sep + 2) : "";
        }

        private static string ResolveBaseText(string current)
        {
            if (!string.IsNullOrEmpty(_baseText)) return _baseText;

            if (_cachedWhatsNewField != null)
            {
                try
                {
                    var cached = StripExistingNotice(_cachedWhatsNewField.GetValue(null) as string);
                    if (!string.IsNullOrEmpty(cached))
                    {
                        _baseText = cached;
                        return _baseText;
                    }
                }
                catch { }
            }

            var cleaned = StripExistingNotice(current);
            if (!string.IsNullOrEmpty(cleaned))
            {
                _baseText = cleaned;
                return _baseText;
            }

            return "";
        }

        private static object GetLiveNewsTextWidget()
        {
            if (_newsTextField == null) return null;

            // 快路径：优先用钩子捕获到的当前场景实例。
            if (_activeNewsScript != null && _activeNewsScript)
            {
                try
                {
                    object direct = _newsTextField.GetValue(_activeNewsScript);
                    if (direct != null) return direct;
                }
                catch { }
            }

            // 兜底：若 SetNotice 在钩子触发前调用且场景已加载，查一次当前场景的 NewsScript。
            try
            {
                if (_newsType == null) return null;
                object fallback = null;
                foreach (var obj in Resources.FindObjectsOfTypeAll(_newsType))
                {
                    var mb = obj as MonoBehaviour;
                    if (mb == null || !mb.gameObject.scene.IsValid()) continue;
                    object widget = _newsTextField.GetValue(mb);
                    if (widget == null) continue;
                    if (mb.gameObject.activeInHierarchy)
                    {
                        _activeNewsScript = mb;
                        return widget;
                    }
                    if (fallback == null)
                    {
                        _activeNewsScript = mb;
                        fallback = widget;
                    }
                }
                return fallback;
            }
            catch (Exception e)
            {
                Log.LogWarning("[SP2Chinese] find script widget failed: " + e.Message);
                return null;
            }
        }

        private static object FindNewsButtonFromWidget(object widget)
        {
            if (widget == null || _findParentWidgetMethod == null || _findWidgetMethod == null) return null;
            try
            {
                object mainUi = _findParentWidgetMethod.Invoke(widget, new object[] { "main-ui" });
                if (mainUi == null) return null;
                return _findWidgetMethod.Invoke(mainUi, new object[] { "news-button" });
            }
            catch { return null; }
        }

        private static void MarkNewsUnseen()
        {
            if (_addClassMethod == null) return;
            try
            {
                // 快路径：直接用初始化时缓存的 news-button。
                var btnMb = _activeNewsButton as MonoBehaviour;
                if (btnMb != null && btnMb && btnMb.gameObject.activeInHierarchy)
                {
                    _addClassMethod.Invoke(btnMb, new object[] { UnseenClass });
                    _markedInScene = true;
                    return;
                }

                if (_widgetType == null || _widgetIdProp == null) return;
                foreach (var obj in Resources.FindObjectsOfTypeAll(_widgetType))
                {
                    var mb = obj as MonoBehaviour;
                    if (mb == null || !mb.gameObject.scene.IsValid() || !mb.gameObject.activeInHierarchy) continue;
                    if ((_widgetIdProp.GetValue(mb) as string) == "news-button")
                    {
                        _activeNewsButton = mb;
                        _addClassMethod.Invoke(mb, new object[] { UnseenClass });
                        _markedInScene = true;
                        return;
                    }
                }
            }
            catch (Exception e)
            {
                Log.LogWarning("[SP2Chinese] mark news unseen failed: " + e.Message);
            }
        }

        private static string GetText(object widget)
        {
            try
            {
                PropertyInfo prop = _textProp ?? widget.GetType().GetProperty("Text");
                return prop == null ? null : prop.GetValue(widget) as string;
            }
            catch { return null; }
        }

        private static bool SetText(object widget, string text)
        {
            try
            {
                PropertyInfo prop = _textProp ?? widget.GetType().GetProperty("Text");
                if (prop == null) return false;
                prop.SetValue(widget, text);
                return true;
            }
            catch (Exception e)
            {
                Log.LogWarning("[SP2Chinese] set news text failed: " + e.Message);
                return false;
            }
        }
    }
}
