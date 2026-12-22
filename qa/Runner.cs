using System;
using System.Collections;
using System.IO;
using System.Linq;
using BepInEx;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace SP2Chinese.QA
{
    [BepInPlugin("sp2.zh.qa", "SP2Chinese.QA", "1.0.0")]
    [BepInDependency("sp2.zh")]
    public sealed class Runner : BaseUnityPlugin
    {
        private const string Menu = "Scenes.MainMenu.MainMenuUIScript";
        private const string Settings = "UI.Settings.SettingsDialogScript";
        private const string Controls = "UI.Settings.Controls.ControlSettingsDialogScript";
        private const string Designer = "Design.UI.DesignerUIScript";
        private const string Flight = "Flight.UI.FlightUIScript";
        private string directory;
        private int width, height;
        private FullScreenMode mode;
        private bool resized;
        private readonly System.Collections.Generic.List<string> runtimeErrors = new System.Collections.Generic.List<string>();
        private string phase = "startup";

        private void RecordError(string message, string trace, LogType kind)
        {
            if (kind != LogType.Exception && kind != LogType.Assert && kind != LogType.Error) return;
            var entry = $"[{phase}] {kind} {message}{Environment.NewLine}{trace}";
            if (runtimeErrors.Count < 100 && !runtimeErrors.Contains(entry)) runtimeErrors.Add(entry);
        }

        private static object Get(object obj, string key) =>
            AccessTools.Property(obj.GetType(), key).GetValue(obj);

        private static object Call(object obj, string method, params object[] args)
        {
            var match = obj.GetType().GetMethods(AccessTools.all)
                .Where(m => m.Name == method && !m.IsGenericMethod && !m.IsStatic)
                .Single(m => m.GetParameters().Length == args.Length && m.GetParameters()
                    .Select((p, i) => args[i] == null ? !p.ParameterType.IsValueType : p.ParameterType.IsInstanceOfType(args[i])).All(ok => ok));
            return match.Invoke(obj, args);
        }

        private static Component Page(string name) =>
            FindFirstObjectByType(AccessTools.TypeByName("Assets.Scripts." + name)) as Component;

        private static void Click(Component owner, string eventName, string id = null)
        {
            object widget = id == null ? null : Call(Get(owner, "Widget"), "FindWidget", id);
            if (id != null && widget == null) throw new InvalidOperationException(id);
            Call(owner, "On" + eventName + "Clicked", widget);
        }

        private static IEnumerator WaitPage(string name)
        {
            var until = Time.realtimeSinceStartup + 90;
            while (!Page(name))
            {
                if (Time.realtimeSinceStartup > until) throw new TimeoutException(name);
                yield return new WaitForSecondsRealtime(.25f);
            }
            yield return new WaitForSecondsRealtime(2);
        }

        private IEnumerator Sample(string page, Component scrollRoot = null)
        {
            phase = page;
            yield return new WaitForSecondsRealtime(.7f);
            yield return new WaitForEndOfFrame();
            Probe.Capture(directory, page);
            if (!scrollRoot) yield break;
            var index = 0;
            foreach (var scroll in scrollRoot.GetComponentsInChildren<ScrollRect>())
            {
                if (!scroll.vertical || !scroll.content || !scroll.isActiveAndEnabled) continue;
                var view = scroll.viewport ? scroll.viewport : (RectTransform)scroll.transform;
                if (view.rect.height < 1) continue;
                var steps = Mathf.CeilToInt((scroll.content.rect.height / view.rect.height - 1) / .85f);
                if (steps < 1) continue;
                if (steps > 60) throw new InvalidOperationException("Scroll extent " + steps);
                var origin = scroll.verticalNormalizedPosition;
                try
                {
                    for (int i = 0; i <= steps; i++)
                    {
                        var offset = 1f - (float)i / steps;
                        if (Math.Abs(offset - origin) < .001f) continue;
                        scroll.StopMovement();
                        scroll.verticalNormalizedPosition = offset;
                        yield return new WaitForSecondsRealtime(.25f);
                        yield return new WaitForEndOfFrame();
                        Probe.Capture(directory, page + "-scroll" + ++index);
                    }
                }
                finally { if (scroll) scroll.verticalNormalizedPosition = origin; }
            }
        }

        private IEnumerator Menus(string prefix)
        {
            var menu = Page(Menu);
            yield return Sample(prefix + "home");
            Click(menu, "Fly");
            yield return Sample(prefix + "fly");
            Click(menu, "CloseFlyDialog");
            yield return new WaitForSecondsRealtime(.6f);
            Click(menu, "Settings");
            yield return WaitPage(Settings);
            var settings = Page(Settings);
            yield return Sample(prefix + "game", settings);
            Click(settings, "QualityTab", "QualityButton");
            yield return Sample(prefix + "quality", settings);
            Click(settings, "ControlsTab");
            yield return WaitPage(Controls);
            var controls = Page(Controls);
            foreach (var category in new[] { "designer", "world", "character", "craft", "other" })
            {
                Click(controls, "Category", "category-" + category);
                yield return Sample(prefix + "controls-" + category, controls);
            }
            Click(controls, "Close");
            yield return new WaitForSecondsRealtime(.8f);
            if ((bool)Get(settings, "PendingChanges")) throw new InvalidOperationException("Settings changed");
            Click(settings, "Close");
            yield return new WaitForSecondsRealtime(.8f);
        }

        private IEnumerator Run()
        {
            yield return WaitPage(Menu);
            width = Screen.width;
            height = Screen.height;
            mode = Screen.fullScreenMode;
            yield return Menus("native-");
            foreach (var target in new[] { new Vector2Int(1280, 720), new Vector2Int(1600, 1000) })
            {
                resized = true;
                Screen.SetResolution(target.x, target.y, FullScreenMode.Windowed);
                yield return new WaitForSecondsRealtime(1);
                yield return Menus(target.x + "x" + target.y + "-");
            }
            Restore();
            yield return new WaitForSecondsRealtime(1);
            var game = AccessTools.Property(AccessTools.TypeByName("Assets.Scripts.Game"), "Instance").GetValue(null);
            var scenes = Get(game, "SceneManager");
            phase = "loading-designer";
            Call(scenes, "LoadDesigner", (object)null);
            yield return WaitPage(Designer);
            var designer = Page(Designer);
            yield return Sample("designer");
            var panels = Get(designer, "Flyouts");
            foreach (var key in new[] { "PartList", "SearchParts", "CraftProperties", "Environment", "UndoHistory", "Menu" })
            {
                var panel = Get(panels, key);
                if (panel == null) throw new InvalidOperationException(key);
                AccessTools.Property(panels.GetType(), "Selected").SetValue(panels, panel);
                yield return Sample("designer-" + key, panel as Component);
                if (key == "PartList")
                {
                    var list = Page("Design.UI.PartListPanelScript");
                    var categories = (IEnumerable)AccessTools.Field(list.GetType(), "_categories").GetValue(list);
                    var names = categories.Cast<object>().Select(c => (string)Get(c, "Name")).ToArray();
                    File.WriteAllLines(Path.Combine(directory, "categories.txt"), names);
                    for (var i = 0; i < names.Length; i++)
                    {
                        Call(list, "CategorySelected", names[i]);
                        yield return Sample("parts-" + i, designer);
                    }
                }
            }
            Call(scenes, "LoadMenu", (object)null);
            yield return WaitPage(Menu);
            phase = "loading-flight";
            Call(scenes, "LoadFlight", null, "__editor__.xml");
            yield return WaitPage(Flight);
            var flight = Page(Flight);
            yield return new WaitForSecondsRealtime(3);
            yield return Sample("flight");
            Call(flight, "ToggleMenu");
            yield return Sample("flight-menu");
            Call(flight, "ToggleMenu");
            yield return new WaitForSecondsRealtime(1);
            var scene = Page("Flight.FlightSceneScript");
            if ((bool)Get(Get(scene, "Designer"), "Active")) throw new InvalidOperationException("Flight designer active");
            phase = "leaving-flight";
            Call(scene, "ExitLevel");
            yield return WaitPage(Menu);
            yield return Sample("return");
        }

        private void Restore()
        {
            if (!resized) return;
            Screen.SetResolution(width, height, mode);
            resized = false;
        }

        private void OnDestroy() => Restore();

        private IEnumerator Start()
        {
            var root = Path.Combine(Paths.BepInExRootPath, "SP2Chinese.QA");
            var marker = Path.Combine(root, "request");
            if (!File.Exists(marker) || DateTime.UtcNow - File.GetLastWriteTimeUtc(marker) > TimeSpan.FromMinutes(5)) yield break;
            if (!Guid.TryParseExact(File.ReadAllText(marker).Trim(), "N", out var id)) yield break;
            directory = Path.Combine(root, id.ToString("N"));
            Directory.CreateDirectory(directory);
            File.Move(marker, Path.Combine(directory, "started"));
            Application.logMessageReceived += RecordError;
            var stack = new System.Collections.Generic.Stack<IEnumerator>();
            stack.Push(Run());
            string error = null;
            while (stack.Count > 0)
            {
                object next;
                try
                {
                    if (File.Exists(Path.Combine(directory, "stop"))) throw new OperationCanceledException();
                    var current = stack.Peek();
                    if (!current.MoveNext()) { stack.Pop(); continue; }
                    next = current.Current;
                    if (next is IEnumerator nested && !(next is CustomYieldInstruction))
                    {
                        stack.Push(nested);
                        continue;
                    }
                }
                catch (Exception ex) { error = ex.ToString(); break; }
                yield return next;
            }
            foreach (var item in stack) (item as IDisposable)?.Dispose();
            Restore();
            Application.logMessageReceived -= RecordError;
            if (runtimeErrors.Count > 0)
                File.WriteAllLines(Path.Combine(directory, "runtime-errors.txt"), runtimeErrors);
            File.WriteAllText(Path.Combine(directory, "result.txt"), error ?? "OK");
        }
    }
}
