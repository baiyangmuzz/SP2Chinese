using HarmonyLib;
using TMPro;

namespace SP2Chinese
{
    internal static class TmpTextPatch
    {
        [HarmonyPatch(typeof(TMP_Text), "set_text")]
        [HarmonyPrefix]
        public static void SetText(ref string value)
        {
            var t = Translator.I.Apply(value);
            if (t != value) value = t;
        }
    }

    internal static class UiTextPatch
    {
        [HarmonyPatch(typeof(UnityEngine.UI.Text), "set_text")]
        [HarmonyPrefix]
        public static void SetText(ref string value)
        {
            var t = Translator.I.Apply(value);
            if (t != value) value = t;
        }
    }
}
