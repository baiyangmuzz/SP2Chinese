using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace SP2Chinese
{
    /// <summary>
    /// 在游戏原生的 Rewired 键位系统里注册一个可重绑按键（默认 F1，位于「其他 / Other」分类），
    /// 用于游戏内一键切换中英文对照。玩家可以在「设置 → 控制」里像改游戏自带键位一样修改、
    /// 清空或恢复默认，改完后会由游戏自动写入 ControlInputData.xml。
    ///
    /// 使用固定高位 Action ID（90001），避免以后游戏官方新增按键时撞号串位；
    /// 卸载插件后 Rewired 读取旧 XML 时也会自动忽略未知 ID，不会破坏原版存档。
    /// </summary>
    internal static class ToggleKey
    {
        internal const int ActionId = 90001;
        internal const string ActionName = "SP2Chinese_Toggle";
        internal const string DescriptiveName = "Toggle Chinese Translation";
        private const int DefaultKeyCodeF1 = 282; // Rewired.KeyboardKeyCode.F1

        /// <summary>当前是否启用中文汉化。false 时处于英文原文对照模式。</summary>
        internal static bool Enabled { get; private set; } = true;

        /// <summary>实际注册到 Rewired 的 Action ID（通常为 90001，失败时为 -1）。</summary>
        internal static int RegisteredActionId { get; private set; } = -1;

        private static bool _pollInited;
        private static bool _pollReady;
        private static Func<bool> _isReady;
        private static PropertyInfo _reInputPlayers;
        private static MethodInfo _getPlayerById;
        private static MethodInfo _getButtonDownById;
        private static Func<int, bool> _getButtonDown;
        private static float _nextBindRetryRt;
        private static readonly object[] PlayerZeroArg = { 0 };

        internal static void RegisterInUserData(object inputManager)
        {
            if (inputManager == null) return;
            try
            {
                var imType = inputManager.GetType();
                var userDataProp = AccessTools.Property(imType, "userData");
                var userData = userDataProp != null ? userDataProp.GetValue(inputManager, null) : null;
                if (userData == null) return;

                var udType = userData.GetType();

                // 已经注册过就跳过（避免场景切换或多次 Awake 重复添加）。
                var getById = AccessTools.Method(udType, "GetActionById", new[] { typeof(int) });
                if (getById != null && getById.Invoke(userData, new object[] { ActionId }) != null)
                {
                    RegisteredActionId = ActionId;
                    return;
                }

                // 优先放进 Other 分类：在主菜单、设计器、飞行场景里都会常驻启用，且在控制界面可见。
                var actionCatId = ResolveCategoryId(udType, userData, "GetActionCategoryId", "Other", "Default");
                var mapCatId = ResolveCategoryId(udType, userData, "GetMapCategoryId", "Other", "Default");

                var counterField = AccessTools.Field(udType, "actionIdCounter");
                var addActionMethod = AccessTools.Method(udType, "AddAction", new[] { typeof(int) });
                var actionsField = AccessTools.Field(udType, "actions");
                if (counterField == null || addActionMethod == null || actionsField == null)
                {
                    Debug.LogWarning("[SP2Chinese] Rewired UserData layout changed; toggle key skipped");
                    return;
                }

                var actions = actionsField.GetValue(userData) as IList;
                if (actions == null) return;

                var prevCounter = (int)counterField.GetValue(userData);
                int beforeCount = actions.Count;
                try
                {
                    counterField.SetValue(userData, ActionId);
                    addActionMethod.Invoke(userData, new object[] { actionCatId });
                }
                finally
                {
                    counterField.SetValue(userData, prevCounter);
                }

                if (actions.Count <= beforeCount)
                {
                    Debug.LogWarning("[SP2Chinese] Rewired AddAction did not append an action");
                    return;
                }

                var action = actions[actions.Count - 1];
                var iaType = action.GetType();
                var idField = AccessTools.Field(iaType, "_id");
                int actualId = idField != null ? (int)idField.GetValue(action) : ActionId;

                SetField(iaType, action, "_name", ActionName);
                SetField(iaType, action, "_descriptiveName", DescriptiveName);
                SetField(iaType, action, "_userAssignable", true);
                SetField(iaType, action, "_categoryId", actionCatId);

                var actionTypeEnum = AccessTools.TypeByName("Rewired.InputActionType");
                if (actionTypeEnum != null)
                    SetField(iaType, action, "_type", Enum.ToObject(actionTypeEnum, 1)); // Button

                BindDefaultKeyboardKey(udType, userData, mapCatId, actionCatId, actualId);

                RegisteredActionId = actualId;
                Debug.Log("[SP2Chinese] Registered native Rewired keybind '" + ActionName +
                          "' (id=" + actualId + ", actionCat=" + actionCatId + ", mapCat=" + mapCatId + ", default=F1)");
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SP2Chinese] Failed to register Rewired toggle key: " + e.Message);
            }
        }

        private static int ResolveCategoryId(Type udType, object userData, string methodName, string primary, string fallback)
        {
            var m = AccessTools.Method(udType, methodName, new[] { typeof(string) });
            if (m == null) return 0;
            try
            {
                var id = (int)m.Invoke(userData, new object[] { primary });
                if (id >= 0) return id;
            }
            catch { }
            try
            {
                var id = (int)m.Invoke(userData, new object[] { fallback });
                if (id >= 0) return id;
            }
            catch { }
            return 0;
        }

        private static void BindDefaultKeyboardKey(Type udType, object userData, int mapCatId, int actionCatId, int actionId)
        {
            object kbMap = null;
            var getKbMap = AccessTools.Method(udType, "GetKeyboardMap", new[] { typeof(int), typeof(int) });
            if (getKbMap != null)
                kbMap = getKbMap.Invoke(userData, new object[] { mapCatId, 0 });

            if (kbMap == null)
            {
                var kbMapsField = AccessTools.Field(udType, "keyboardMaps");
                var kbMaps = kbMapsField != null ? kbMapsField.GetValue(userData) as IList : null;
                if (kbMaps != null)
                {
                    foreach (var m in kbMaps)
                    {
                        if (m == null) continue;
                        var catField = AccessTools.Field(m.GetType(), "categoryId");
                        if (catField != null && (int)catField.GetValue(m) == mapCatId)
                        {
                            kbMap = m;
                            break;
                        }
                    }
                }
            }

            if (kbMap == null)
            {
                Debug.LogWarning("[SP2Chinese] No Rewired KeyboardMap found for mapCat=" + mapCatId + "; key starts unbound");
                return;
            }

            var mapType = kbMap.GetType();
            var addElemMethod = AccessTools.Method(mapType, "AddActionElementMap", Type.EmptyTypes);
            var listField = AccessTools.Field(mapType, "actionElementMaps");
            if (addElemMethod == null || listField == null) return;

            var list = listField.GetValue(kbMap) as IList;
            if (list == null) return;

            int before = list.Count;
            addElemMethod.Invoke(kbMap, null);
            if (list.Count <= before) return;

            var elem = list[list.Count - 1];
            var eType = elem.GetType();
            SetField(eType, elem, "_actionCategoryId", actionCatId);
            SetField(eType, elem, "_actionId", actionId);
            SetField(eType, elem, "_elementIdentifierId", -1);

            var elemTypeEnum = AccessTools.TypeByName("Rewired.ControllerElementType");
            if (elemTypeEnum != null)
                SetField(eType, elem, "_elementType", Enum.ToObject(elemTypeEnum, 1)); // Button

            var keyCodeEnum = AccessTools.TypeByName("Rewired.KeyboardKeyCode");
            if (keyCodeEnum != null)
                SetField(eType, elem, "_keyboardKeyCode", Enum.ToObject(keyCodeEnum, DefaultKeyCodeF1));

            var poleEnum = AccessTools.TypeByName("Rewired.Pole");
            if (poleEnum != null)
                SetField(eType, elem, "_axisContribution", Enum.ToObject(poleEnum, 0)); // Positive
        }

        private static void SetField(Type t, object obj, string name, object value)
        {
            var f = AccessTools.Field(t, name);
            if (f != null) f.SetValue(obj, value);
        }

        private static void EnsurePollReflection()
        {
            if (_pollInited) return;
            _pollInited = true;

            var reInput = AccessTools.TypeByName("Rewired.ReInput");
            var playerType = AccessTools.TypeByName("Rewired.Player");
            if (reInput == null || playerType == null) return;

            var isReadyGetter = AccessTools.PropertyGetter(reInput, "isReady");
            _reInputPlayers = AccessTools.Property(reInput, "players");
            if (isReadyGetter == null || _reInputPlayers == null) return;

            _isReady = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), isReadyGetter);
            _getPlayerById = AccessTools.Method(_reInputPlayers.PropertyType, "GetPlayer", new[] { typeof(int) });
            _getButtonDownById = AccessTools.Method(playerType, "GetButtonDown", new[] { typeof(int) });
            _pollReady = _isReady != null && _getPlayerById != null && _getButtonDownById != null;
        }

        /// <summary>每帧检查一次 Rewired 按钮按下事件（强类型委托，零 GC 分配）。</summary>
        internal static void Update()
        {
            if (RegisteredActionId < 0) return;
            EnsurePollReflection();
            if (!_pollReady) return;

            try
            {
                if (!_isReady())
                {
                    _getButtonDown = null;
                    return;
                }

                if (_getButtonDown == null)
                {
                    var nowRt = Time.realtimeSinceStartup;
                    if (nowRt < _nextBindRetryRt) return;
                    var players = _reInputPlayers.GetValue(null, null);
                    if (players == null) { _nextBindRetryRt = nowRt + 1f; return; }
                    var player = _getPlayerById.Invoke(players, PlayerZeroArg);
                    if (player == null) { _nextBindRetryRt = nowRt + 1f; return; }
                    _getButtonDown = (Func<int, bool>)Delegate.CreateDelegate(
                        typeof(Func<int, bool>), player, _getButtonDownById);
                }

                if (!_getButtonDown(RegisteredActionId))
                    return;

                if (IsTypingInInputField()) return;

                Enabled = !Enabled;
                Debug.Log(Enabled
                    ? "[SP2Chinese] 汉化已恢复（简体中文）"
                    : "[SP2Chinese] 汉化已暂停（英文原文对照）");
                TmpHook.RefreshAllForToggle(Enabled);
            }
            catch
            {
                _getButtonDown = null;
                _nextBindRetryRt = Time.realtimeSinceStartup + 2f;
            }
        }

        private static bool IsTypingInInputField()
        {
            var es = EventSystem.current;
            if (es == null) return false;
            var go = es.currentSelectedGameObject;
            if (go == null) return false;

            var tmpInput = go.GetComponent<TMPro.TMP_InputField>();
            if (tmpInput != null && tmpInput.isFocused) return true;

            var uiInput = go.GetComponent<InputField>();
            if (uiInput != null && uiInput.isFocused) return true;

            return false;
        }
    }

    /// <summary>
    /// 在 Rewired.InputManager_Base.Awake 初始化键位表之前注入自定义 Action。
    /// </summary>
    [HarmonyPatch]
    internal static class RewiredInputManagerAwakePatch
    {
        private static bool Prepare()
        {
            return AccessTools.TypeByName("Rewired.InputManager_Base") != null;
        }

        private static MethodBase TargetMethod()
        {
            var t = AccessTools.TypeByName("Rewired.InputManager_Base");
            return t == null ? null : AccessTools.Method(t, "Awake");
        }

        private static void Prefix(object __instance)
        {
            ToggleKey.RegisterInUserData(__instance);
        }
    }

    /// <summary>
    /// SimplePlanes 2 的「控制设置」界面（ControlSettingsDialogScript.BuildRows）会通过
    /// GameInputs.IsActionInMapCategory(tab, actionName) 过滤要显示的行；未在 GameInputs
    /// 上声明属性的自定义 Action 默认返回 false，因此这里把我们的按键放进 Other（其他）页。
    /// </summary>
    [HarmonyPatch]
    internal static class GameInputsCategoryPatch
    {
        private static Type ResolveType()
        {
            return AccessTools.TypeByName("Assets.Scripts.Input.GameInputs")
                ?? AccessTools.TypeByName("GameInputs");
        }

        private static bool Prepare()
        {
            return ResolveType() != null;
        }

        private static MethodBase TargetMethod()
        {
            var t = ResolveType();
            return t == null ? null : AccessTools.Method(t, "IsActionInMapCategory", new[] { typeof(string), typeof(string) });
        }

        private static bool Prefix(string mapCategoryName, string actionName, ref bool __result)
        {
            if (string.Equals(actionName, ToggleKey.ActionName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(mapCategoryName, "Other", StringComparison.OrdinalIgnoreCase))
            {
                __result = true;
                return false;
            }
            return true;
        }
    }
}
