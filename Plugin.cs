using System.IO;
using BepInEx;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SP2Chinese
{
    [BepInPlugin("sp2.zh", "SimplePlanes 2 简体中文", "1.0.0")]
    public class Plugin : BaseUnityPlugin
    {
        private string _dictPath;
        private string _logPath;
        private System.DateTime _mtime;
        private int _frame;

        private void Awake()
        {
            var dir = Path.GetDirectoryName(Info.Location);
            _dictPath = Path.Combine(dir, "dictionary_zh_cn.tsv");
            _logPath = Path.Combine(dir, "untranslated.txt");

            new Translator(_dictPath, _logPath);
            _mtime = File.GetLastWriteTime(_dictPath);

            var font = FontLoader.Setup();
            Logger.LogInfo(font == null ? "font fallback missing" : "font fallback ready");

            Harmony.CreateAndPatchAll(typeof(TmpTextPatch));
            Harmony.CreateAndPatchAll(typeof(UiTextPatch));

            SceneManager.sceneLoaded += (s, m) => Scan();
            Logger.LogInfo("SP2 chinese loaded");
        }

        private void Update()
        {
            if (++_frame % 60 != 0) return;
            Scan();
            var t = File.GetLastWriteTime(_dictPath);
            if (t != _mtime)
            {
                _mtime = t;
                Translator.I.Load(_dictPath);
                Scan();
            }
        }

        private void Scan()
        {
            foreach (var t in Resources.FindObjectsOfTypeAll<TMP_Text>())
            {
                if (!t.gameObject.scene.IsValid()) continue;
                var nv = Translator.I.Apply(t.text);
                if (nv != t.text) t.text = nv;
            }
            foreach (var t in Resources.FindObjectsOfTypeAll<UnityEngine.UI.Text>())
            {
                if (!t.gameObject.scene.IsValid()) continue;
                var nv = Translator.I.Apply(t.text);
                if (nv != t.text) t.text = nv;
            }
        }
    }
}
