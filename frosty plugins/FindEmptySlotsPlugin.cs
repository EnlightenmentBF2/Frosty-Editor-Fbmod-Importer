// FindEmptySlotsPlugin.cs  -  Frosty Editor 1.0.6.3
// Finds "empty slots" (nullptr entries inside lists) in every MODIFIED asset of the open project,
// and compares each one with the vanilla version of the same asset.
//
// Menu: Tools -> Find empty slots in modified assets...
//
// An empty entry in a list (Objects, Groups, Tracks, Clips, Kits, ...) is what crashed:
//   - Lando/Teal'c hero VO  (SW02_VO_Logic_Hero)
//   - Tatooine Cargo        (Levels/MP/Tatooine_01/ModeC_Logic)
// Vanilla assets sometimes contain empty entries on purpose, so the report only flags lists that have
// MORE empty entries than the vanilla asset (marked NEW). Read-only: it never changes anything.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Frosty.Core;
using Frosty.Core.Attributes;
using Frosty.Core.Controls;
using FrostySdk.Ebx;
using FrostySdk.IO;
using FrostySdk.Managers;

[assembly: PluginDisplayName("Find Empty Slots")]
[assembly: PluginAuthor("leean + Claude")]
[assembly: PluginVersion("1.0.0.0")]
[assembly: RegisterMenuExtension(typeof(FindEmptySlotsPlugin.FindEmptySlotsMenuExtension))]

namespace FindEmptySlotsPlugin
{
    public class FindEmptySlotsMenuExtension : MenuExtension
    {
        public override string TopLevelMenuName { get { return "Tools"; } }
        public override string MenuItemName { get { return "Find empty slots in modified assets..."; } }
        public override RelayCommand MenuItemClicked
        {
            get
            {
                return new RelayCommand((o) =>
                {
                    var w = new FindEmptySlotsWindow();
                    try { w.Owner = Application.Current.MainWindow; } catch { }
                    w.ShowDialog();
                });
            }
        }
    }

    internal static class Scanner
    {
        // key = "ObjectType.ListName" -> number of null entries (summed over all objects of that type)
        public static Dictionary<string, int> CountNulls(EbxAsset asset)
        {
            var result = new Dictionary<string, int>();
            if (asset == null) return result;
            foreach (object obj in asset.Objects)
            {
                if (obj == null) continue;
                Type t = obj.GetType();
                foreach (PropertyInfo p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (!p.PropertyType.IsGenericType) continue;
                    if (p.PropertyType.GetGenericArguments()[0] != typeof(PointerRef)) continue;
                    IList list = null;
                    try { list = p.GetValue(obj, null) as IList; } catch { }
                    if (list == null) continue;
                    int n = 0;
                    foreach (object e in list)
                        if (e is PointerRef && ((PointerRef)e).Type == PointerRefType.Null) n++;
                    if (n == 0) continue;
                    string key = t.Name + "." + p.Name;
                    int c; result.TryGetValue(key, out c); result[key] = c + n;
                }
            }
            return result;
        }

        public static EbxAsset Vanilla(EbxAssetEntry e)
        {
            // GetEbx(entry, getModified:false) returns the game's original asset in Frosty 1.0.6.x.
            try
            {
                MethodInfo m = App.AssetManager.GetType().GetMethod("GetEbx", new[] { typeof(EbxAssetEntry), typeof(bool) });
                if (m != null) return m.Invoke(App.AssetManager, new object[] { e, false }) as EbxAsset;
            }
            catch { }
            return null;
        }
    }

    internal class FindEmptySlotsWindow : Window
    {
        readonly TextBox box;
        readonly CheckBox allBox;

        public FindEmptySlotsWindow()
        {
            Title = "Find empty slots in modified assets";
            Width = 950; Height = 600;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            var root = new DockPanel { Margin = new Thickness(10) };

            var top = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
            var go = new Button { Content = "Scan", Padding = new Thickness(16, 3, 16, 3), Margin = new Thickness(0, 0, 12, 0) };
            go.Click += (s, e) => Scan();
            top.Children.Add(go);
            allBox = new CheckBox { Content = "Also show empty entries that vanilla has too", VerticalAlignment = VerticalAlignment.Center };
            top.Children.Add(allBox);
            DockPanel.SetDock(top, Dock.Top);
            root.Children.Add(top);

            var close = new Button { Content = "Close", Padding = new Thickness(16, 3, 16, 3), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
            close.Click += (s, e) => Close();
            DockPanel.SetDock(close, Dock.Bottom);
            root.Children.Add(close);

            box = new TextBox
            {
                IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                Text = "Press Scan. It checks every modified EBX asset in this project (read-only)."
            };
            root.Children.Add(box);
            Content = root;
        }

        void Scan()
        {
            var sb = new StringBuilder();
            int scanned = 0, flagged = 0, failed = 0;
            bool showAll = allBox.IsChecked == true;

            foreach (EbxAssetEntry e in App.AssetManager.EnumerateEbx().Where(x => x.IsModified).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            {
                scanned++;
                Dictionary<string, int> mod, van;
                try { mod = Scanner.CountNulls(App.AssetManager.GetEbx(e)); }
                catch (Exception ex) { failed++; sb.AppendLine("  (could not read) " + e.Name + " : " + ex.Message); continue; }
                if (mod.Count == 0) continue;

                van = e.IsAdded ? new Dictionary<string, int>() : Scanner.CountNulls(Scanner.Vanilla(e));
                var lines = new List<string>();
                foreach (var kv in mod.OrderBy(k => k.Key))
                {
                    int v; van.TryGetValue(kv.Key, out v);
                    bool isNew = kv.Value > v;
                    if (isNew || showAll)
                        lines.Add("    " + (isNew ? "NEW " : "    ") + kv.Key + ": " + kv.Value + " empty" + (e.IsAdded ? "  (new asset, no vanilla)" : "  (vanilla: " + v + ")"));
                }
                if (lines.Count == 0) continue;
                if (lines.Any(l => l.Contains("NEW "))) flagged++;
                sb.AppendLine(e.Name);
                foreach (string l in lines) sb.AppendLine(l);
            }

            string head = "Scanned " + scanned + " modified assets. Assets with NEW empty entries: " + flagged + (failed > 0 ? "   (unreadable: " + failed + ")" : "") + "\r\n\r\n";
            box.Text = head + (sb.Length > 0 ? sb.ToString() : "No empty entries found.");
            try { App.Logger.Log("[Find Empty Slots] " + head.Trim()); } catch { }
        }
    }
}
