// RevertFolderPlugin.cs  -  Frosty Editor 1.0.6.3
// Reverts every modified asset in a folder (optionally including subfolders) back to vanilla.
//
// Menu:        Tools -> Revert folder to vanilla...
// Right-click: on a FOLDER in the Data Explorer's folder tree -> "Revert this folder to vanilla..."
//              (also on any asset in the asset list: reverts that asset's folder)
//
// What it does:
//   - Finds every MODIFIED EBX and RES asset whose path is inside the folder, plus any modified
//     data CHUNK (video/texture data) used by an asset in the folder, even if the asset itself
//     looks unmodified (v1.2).
//   - Shows a preview list first. Nothing changes until you press "Revert".
//   - Reverts each one exactly like Frosty's own right-click "Revert"
//     (data + bundle changes + linked res/chunks).
//   - NEW assets (created in your project, no vanilla version) are listed but never touched.
//   - Writes a log of everything it did to Frosty's log window.
//
// Tip: close any open editor tabs for assets in that folder before reverting, and back up the
//      .fbproject first (File > Save, then copy the file).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Frosty.Core;
using Frosty.Core.Attributes;
using Frosty.Core.Controls;
using FrostySdk.Managers;

[assembly: PluginDisplayName("Revert Folder to Vanilla")]
[assembly: PluginAuthor("leean + Claude")]
[assembly: PluginVersion("1.2.0.0")]
[assembly: RegisterMenuExtension(typeof(RevertFolderPlugin.RevertFolderMenuExtension))]
[assembly: RegisterDataExplorerContextMenu(typeof(RevertFolderPlugin.RevertFolderContextMenuExtension))]

namespace RevertFolderPlugin
{
    public class RevertFolderMenuExtension : MenuExtension
    {
        // Frosty creates this object when it builds the main menu at start-up.
        // We use that moment to add our item to the folder tree's right-click menu.
        public RevertFolderMenuExtension()
        {
            FolderTreeHook.Start();
        }

        public override string TopLevelMenuName { get { return "Tools"; } }
        public override string MenuItemName { get { return "Revert folder to vanilla..."; } }
        public override RelayCommand MenuItemClicked
        {
            get
            {
                return new RelayCommand((o) =>
                {
                    RevertFolderWindow.ShowFor(RevertFolderCore.FolderOf(App.SelectedAsset));
                });
            }
        }
    }

    public class RevertFolderContextMenuExtension : DataExplorerContextMenuExtension
    {
        public override string ContextItemName { get { return "Revert this folder to vanilla..."; } }
        public override RelayCommand ContextItemClicked
        {
            get
            {
                return new RelayCommand((o) =>
                {
                    RevertFolderWindow.ShowFor(RevertFolderCore.FolderOf(App.SelectedAsset));
                });
            }
        }
    }

    internal class FoundAsset
    {
        public AssetEntry Entry;
        public string Kind;      // "ebx", "res" or "chunk"
        public string Note = "";  // for chunks: which asset uses it
        public bool IsNew;       // added in the project: no vanilla version, never touched
    }

    internal static class RevertFolderCore
    {
        public static string FolderOf(AssetEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.Name)) return "";
            int i = entry.Name.LastIndexOf('/');
            return i > 0 ? entry.Name.Substring(0, i) : "";
        }

        public static string Normalise(string folder)
        {
            if (folder == null) return "";
            folder = folder.Trim().Replace('\\', '/');
            while (folder.EndsWith("/")) folder = folder.Substring(0, folder.Length - 1);
            while (folder.StartsWith("/")) folder = folder.Substring(1);
            return folder;
        }

        static bool InFolder(string name, string folder, bool subfolders)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (!name.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)) return false;
            if (subfolders) return true;
            return name.IndexOf('/', folder.Length + 1) < 0;   // directly inside, not deeper
        }

        public static List<FoundAsset> Find(string folder, bool subfolders, bool chunks)
        {
            var list = new List<FoundAsset>();
            var seenChunks = new HashSet<Guid>();
            foreach (EbxAssetEntry e in App.AssetManager.EnumerateEbx())
            {
                if (!InFolder(e.Name, folder, subfolders)) continue;
                if (e.IsModified) list.Add(new FoundAsset { Entry = e, Kind = "ebx", IsNew = e.IsAdded });
                if (chunks && !e.IsAdded) AddModifiedChunks(e, list, seenChunks);
            }
            foreach (ResAssetEntry r in App.AssetManager.EnumerateRes())
            {
                if (!r.IsModified) continue;
                if (!InFolder(r.Name, folder, subfolders)) continue;
                list.Add(new FoundAsset { Entry = r, Kind = "res", IsNew = r.IsAdded });
            }
            return list.OrderBy(a => a.Kind).ThenBy(a => a.Entry.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        // Videos (MovieTexture2Asset), textures etc. keep their data in a chunk named by a Guid field
        // such as ChunkGuid / SubtitleChunkGuid. If that chunk was replaced but is no longer linked to
        // the asset, Frosty's normal Revert on the asset leaves it modified. This finds those chunks.
        static void AddModifiedChunks(EbxAssetEntry e, List<FoundAsset> list, HashSet<Guid> seen)
        {
            object root = null;
            try { root = App.AssetManager.GetEbx(e).RootObject; } catch { return; }
            if (root == null) return;
            foreach (PropertyInfo p in root.GetType().GetProperties())
            {
                if (p.PropertyType != typeof(Guid)) continue;
                if (p.Name.IndexOf("Chunk", StringComparison.OrdinalIgnoreCase) < 0) continue;
                Guid g;
                try { g = (Guid)p.GetValue(root, null); } catch { continue; }
                if (g == Guid.Empty || seen.Contains(g)) continue;
                seen.Add(g);
                ChunkAssetEntry c = null;
                try { c = App.AssetManager.GetChunkEntry(g); } catch { }
                if (c == null || !c.IsModified) continue;
                list.Add(new FoundAsset { Entry = c, Kind = "chunk", IsNew = c.IsAdded, Note = "(" + p.Name + " of " + e.Name + ")" });
            }
        }

        public static void TryRefreshExplorer()
        {
            // RefreshAll exists on the Data Explorer in Frosty 1.0.6.x; called by reflection so the
            // plugin still builds and runs if a build names it differently.
            try
            {
                object window = App.EditorWindow;
                if (window == null) return;
                PropertyInfo p = window.GetType().GetProperty("DataExplorer");
                object explorer = p != null ? p.GetValue(window) : null;
                if (explorer == null) return;
                foreach (string m in new[] { "RefreshAll", "RefreshItems" })
                {
                    MethodInfo mi = explorer.GetType().GetMethod(m, Type.EmptyTypes);
                    if (mi != null) { mi.Invoke(explorer, null); return; }
                }
            }
            catch { }
        }
    }

    // Adds "Revert this folder to vanilla..." to the right-click menu of the Data Explorer's FOLDER tree.
    internal static class FolderTreeHook
    {
        const string Tag_ = "RevertFolderPlugin.Item";
        static bool started;
        static DispatcherTimer timer;
        static int ticks;
        static readonly HashSet<TreeView> hooked = new HashSet<TreeView>();

        public static void Start()
        {
            if (started) return;
            started = true;
            try
            {
                timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle, Application.Current.Dispatcher);
                timer.Interval = TimeSpan.FromSeconds(2);
                timer.Tick += (s, e) =>
                {
                    ticks++;
                    try { HookAll(); } catch { }
                    if (ticks >= 60) timer.Stop();   // keep looking for 2 minutes (project load), then stop
                };
                timer.Start();
            }
            catch { }
        }

        static void HookAll()
        {
            foreach (Window w in Application.Current.Windows)
                foreach (TreeView tv in FindAll<TreeView>(w))
                    if (!hooked.Contains(tv) && IsFolderTree(tv)) Hook(tv);
        }

        static IEnumerable<T> FindAll<T>(DependencyObject root) where T : DependencyObject
        {
            if (root == null) yield break;
            int n = 0;
            try { n = VisualTreeHelper.GetChildrenCount(root); } catch { }
            for (int i = 0; i < n; i++)
            {
                DependencyObject c = VisualTreeHelper.GetChild(root, i);
                T hit = c as T;
                if (hit != null) yield return hit;
                foreach (T x in FindAll<T>(c)) yield return x;
            }
        }

        static bool IsFolderTree(TreeView tv)
        {
            // Frosty's folder tree holds "AssetPath" folder objects.
            foreach (object item in tv.Items)
                if (item != null && item.GetType().Name.IndexOf("AssetPath", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        static void Hook(TreeView tv)
        {
            hooked.Add(tv);
            // Right-click selects the folder under the mouse first (WPF doesn't do this by itself).
            tv.PreviewMouseRightButtonDown += (s, e) =>
            {
                TreeViewItem tvi = FindParent<TreeViewItem>(e.OriginalSource as DependencyObject);
                if (tvi != null) { tvi.IsSelected = true; tvi.Focus(); }
            };
            if (tv.ContextMenu == null) tv.ContextMenu = new ContextMenu();
            AddItem(tv.ContextMenu, tv);
            // If a folder row has its own menu, add our item there too.
            tv.ContextMenuOpening += (s, e) =>
            {
                FrameworkElement fe = FindParentWithMenu(e.OriginalSource as DependencyObject, tv);
                if (fe != null && fe.ContextMenu != null) AddItem(fe.ContextMenu, tv);
            };
            try { App.Logger.Log("[Revert Folder] Added 'Revert this folder to vanilla...' to the folder tree right-click menu."); } catch { }
        }

        static void AddItem(ContextMenu menu, TreeView tv)
        {
            foreach (object o in menu.Items)
            {
                MenuItem m = o as MenuItem;
                if (m != null && Equals(m.Tag, Tag_)) return;
            }
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());
            MenuItem item = new MenuItem { Header = "Revert this folder to vanilla...", Tag = Tag_ };
            item.Click += (s, e) => RevertFolderWindow.ShowFor(FolderPathOf(tv.SelectedItem));
            menu.Items.Add(item);
        }

        static T FindParent<T>(DependencyObject d) where T : DependencyObject
        {
            while (d != null)
            {
                T hit = d as T;
                if (hit != null) return hit;
                d = (d is Visual || d is System.Windows.Media.Media3D.Visual3D) ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
            }
            return null;
        }

        static FrameworkElement FindParentWithMenu(DependencyObject d, TreeView stop)
        {
            while (d != null && d != stop)
            {
                FrameworkElement fe = d as FrameworkElement;
                if (fe != null && fe.ContextMenu != null) return fe;
                d = (d is Visual || d is System.Windows.Media.Media3D.Visual3D) ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
            }
            return null;
        }

        // Reads the folder path from Frosty's folder object (AssetPath).
        public static string FolderPathOf(object node)
        {
            if (node == null) return "";
            try
            {
                PropertyInfo full = node.GetType().GetProperty("FullPath");
                if (full != null)
                {
                    string s = full.GetValue(node, null) as string;
                    if (!string.IsNullOrEmpty(s)) return RevertFolderCore.Normalise(s);
                }
                // Fallback: build it from PathName + Parent.
                var parts = new List<string>();
                object cur = node;
                while (cur != null)
                {
                    PropertyInfo pn = cur.GetType().GetProperty("PathName");
                    string name = pn != null ? pn.GetValue(cur, null) as string : null;
                    if (!string.IsNullOrEmpty(name)) parts.Insert(0, name);
                    PropertyInfo par = cur.GetType().GetProperty("Parent");
                    cur = par != null ? par.GetValue(cur, null) : null;
                }
                return RevertFolderCore.Normalise(string.Join("/", parts.ToArray()));
            }
            catch { return ""; }
        }
    }

    internal class RevertFolderWindow : Window
    {
        readonly TextBox folderBox;
        readonly CheckBox subBox;
        readonly CheckBox chunkBox;
        bool foundChunks = true;
        readonly TextBox listBox;
        readonly Button revertButton;
        List<FoundAsset> found = new List<FoundAsset>();
        string foundFolder = "";
        bool foundSub = true;

        public static void ShowFor(string folder)
        {
            var w = new RevertFolderWindow(folder);
            try { w.Owner = Application.Current.MainWindow; } catch { }
            w.ShowDialog();
        }

        RevertFolderWindow(string folder)
        {
            Title = "Revert folder to vanilla";
            Width = 820; Height = 560;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;

            var root = new DockPanel { Margin = new Thickness(10) };

            var top = new StackPanel();
            top.Children.Add(new TextBlock { Text = "Folder (as shown in the Data Explorer, e.g. Sound/VO/Logic):", Margin = new Thickness(0, 0, 0, 4) });
            folderBox = new TextBox { Text = folder ?? "", Margin = new Thickness(0, 0, 0, 6) };
            top.Children.Add(folderBox);
            subBox = new CheckBox { Content = "Include subfolders", IsChecked = true, Margin = new Thickness(0, 0, 0, 6) };
            top.Children.Add(subBox);
            chunkBox = new CheckBox { Content = "Also find modified data chunks used by these assets (videos, textures) - slower on big folders", IsChecked = true, Margin = new Thickness(0, 0, 0, 6) };
            top.Children.Add(chunkBox);
            var findButton = new Button { Content = "Find modified assets (preview)", Padding = new Thickness(10, 3, 10, 3), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8) };
            findButton.Click += (s, e) => DoFind();
            top.Children.Add(findButton);
            DockPanel.SetDock(top, Dock.Top);
            root.Children.Add(top);

            var bottom = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
            revertButton = new Button { Content = "Revert", Padding = new Thickness(16, 3, 16, 3), IsEnabled = false, Margin = new Thickness(0, 0, 8, 0) };
            revertButton.Click += (s, e) => DoRevert();
            var closeButton = new Button { Content = "Close", Padding = new Thickness(16, 3, 16, 3) };
            closeButton.Click += (s, e) => Close();
            bottom.Children.Add(revertButton);
            bottom.Children.Add(closeButton);
            DockPanel.SetDock(bottom, Dock.Bottom);
            root.Children.Add(bottom);

            listBox = new TextBox
            {
                IsReadOnly = true,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.NoWrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                Text = "Enter a folder and press \"Find modified assets (preview)\"."
            };
            root.Children.Add(listBox);

            Content = root;
        }

        void DoFind()
        {
            revertButton.IsEnabled = false;
            string folder = RevertFolderCore.Normalise(folderBox.Text);
            folderBox.Text = folder;
            if (folder.Length == 0)
            {
                listBox.Text = "Please enter a folder. (Reverting the whole game from here is deliberately not allowed.)";
                return;
            }

            bool sub = subBox.IsChecked == true;
            bool ch = chunkBox.IsChecked == true;
            found = RevertFolderCore.Find(folder, sub, ch);
            foundChunks = ch;
            foundFolder = folder; foundSub = sub;

            var toRevert = found.Where(a => !a.IsNew).ToList();
            var added = found.Where(a => a.IsNew).ToList();

            var sb = new StringBuilder();
            sb.AppendLine("Folder: " + folder + (sub ? "   (including subfolders)" : "   (this folder only)"));
            sb.AppendLine();
            sb.AppendLine("WILL BE REVERTED TO VANILLA: " + toRevert.Count);
            foreach (var a in toRevert) sb.AppendLine("  [" + a.Kind + "] " + a.Entry.Name + (a.Note.Length > 0 ? "  " + a.Note : ""));
            sb.AppendLine();
            sb.AppendLine("NEW assets (no vanilla version) - NOT touched: " + added.Count);
            foreach (var a in added) sb.AppendLine("  [" + a.Kind + "] " + a.Entry.Name + (a.Note.Length > 0 ? "  " + a.Note : ""));
            listBox.Text = sb.ToString();

            revertButton.IsEnabled = toRevert.Count > 0;
        }

        void DoRevert()
        {
            var toRevert = found.Where(a => !a.IsNew).ToList();
            if (toRevert.Count == 0) return;

            var answer = MessageBox.Show(this,
                "Revert " + toRevert.Count + " asset(s) in\n\n" + foundFolder + (foundSub ? "  (and subfolders)" : "") +
                "\n\nback to vanilla?\n\nThis cannot be undone inside Frosty. Make sure you have a backup of your .fbproject, " +
                "and close any open editor tabs for these assets first.",
                "Revert folder to vanilla", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) return;

            int done = 0, failed = 0;
            var log = new StringBuilder();
            App.Logger.Log("[Revert Folder] Reverting " + toRevert.Count + " asset(s) in " + foundFolder + (foundSub ? " (and subfolders)" : ""));

            foreach (var a in toRevert)
            {
                try
                {
                    if (!a.Entry.IsModified) { log.AppendLine("  already vanilla  [" + a.Kind + "] " + a.Entry.Name); continue; }
                    App.AssetManager.RevertAsset(a.Entry);
                    done++;
                    log.AppendLine("  reverted  [" + a.Kind + "] " + a.Entry.Name + (a.Note.Length > 0 ? "  " + a.Note : ""));
                    App.Logger.Log("[Revert Folder] reverted " + a.Entry.Name);
                }
                catch (Exception ex)
                {
                    failed++;
                    log.AppendLine("  FAILED    [" + a.Kind + "] " + a.Entry.Name + "  -> " + ex.Message);
                    App.Logger.Log("[Revert Folder] FAILED " + a.Entry.Name + ": " + ex.Message);
                }
            }

            RevertFolderCore.TryRefreshExplorer();

            // Show what is still modified afterwards, as a check.
            var still = RevertFolderCore.Find(foundFolder, foundSub, foundChunks).Where(x => !x.IsNew).ToList();

            var sb = new StringBuilder();
            sb.AppendLine("Done. Reverted: " + done + "   Failed: " + failed + "   Still modified afterwards: " + still.Count);
            sb.AppendLine();
            sb.Append(log);
            if (still.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Still modified (check these):");
                foreach (var x in still) sb.AppendLine("  [" + x.Kind + "] " + x.Entry.Name);
            }
            sb.AppendLine();
            sb.AppendLine("Remember: File > Save to keep the change.");
            listBox.Text = sb.ToString();
            revertButton.IsEnabled = false;
            App.Logger.Log("[Revert Folder] Done. Reverted " + done + ", failed " + failed + ", still modified " + still.Count);
        }
    }
}
