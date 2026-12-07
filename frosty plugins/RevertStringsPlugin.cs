// RevertStringsPlugin.cs  -  Frosty Editor 1.0.6.3
// Reverts every localized string you changed back to vanilla.
//
// Menu: Tools -> Revert all localized strings to vanilla...
//
//   1. "Find changed strings" lists every string you edited (id + current text). Nothing changes yet.
//   2. "Revert all" puts each one back to the game's original text.
//   3. It then checks again and lists anything still changed.
//
// It talks to Frosty's own localized string database (the one the string editor uses), by name,
// so it builds even if a method is spelled slightly differently in your Frosty build.
// Back up the .fbproject first, and close the string editor tab before reverting.
// Afterwards: File > Save.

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

[assembly: PluginDisplayName("Revert Localized Strings")]
[assembly: PluginAuthor("leean + Claude")]
[assembly: PluginVersion("1.0.0.0")]
[assembly: RegisterMenuExtension(typeof(RevertStringsPlugin.RevertStringsMenuExtension))]

namespace RevertStringsPlugin
{
    public class RevertStringsMenuExtension : MenuExtension
    {
        public override string TopLevelMenuName { get { return "Tools"; } }
        public override string MenuItemName { get { return "Revert all localized strings to vanilla..."; } }
        public override RelayCommand MenuItemClicked
        {
            get
            {
                return new RelayCommand((o) =>
                {
                    var w = new RevertStringsWindow();
                    try { w.Owner = Application.Current.MainWindow; } catch { }
                    w.ShowDialog();
                });
            }
        }
    }

    // Finds Frosty's string database and calls its methods by name.
    internal static class StringDb
    {
        public static object Get(out string error)
        {
            error = null;
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type t = null;
                try { t = asm.GetType("Frosty.Core.LocalizedStringDatabase"); } catch { }
                if (t == null) continue;
                PropertyInfo p = t.GetProperty("Current", BindingFlags.Public | BindingFlags.Static);
                if (p == null) continue;
                object db = p.GetValue(null, null);
                if (db != null) return db;
            }
            error = "Could not find Frosty's localized string database (Frosty.Core.LocalizedStringDatabase.Current).";
            return null;
        }

        static MethodInfo Find(object db, string[] names, Type[] args)
        {
            foreach (Type t in TypesOf(db))
                foreach (string n in names)
                {
                    MethodInfo m = t.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                        .FirstOrDefault(x => string.Equals(x.Name, n, StringComparison.OrdinalIgnoreCase) && Match(x.GetParameters(), args));
                    if (m != null) return m;
                }
            return null;
        }

        static IEnumerable<Type> TypesOf(object db)
        {
            yield return db.GetType();
            foreach (Type i in db.GetType().GetInterfaces()) yield return i;
        }

        static bool Match(ParameterInfo[] ps, Type[] args)
        {
            if (ps.Length != args.Length) return false;
            for (int i = 0; i < ps.Length; i++) if (ps[i].ParameterType != args[i]) return false;
            return true;
        }

        public static string Describe(object db)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Database type: " + db.GetType().FullName);
            foreach (MethodInfo m in db.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance).Where(x => x.DeclaringType != typeof(object)))
                sb.AppendLine("  " + m.ReturnType.Name + " " + m.Name + "(" + string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name).ToArray()) + ")");
            return sb.ToString();
        }

        // Returns the ids of all edited strings.
        public static List<uint> Modified(object db, out string how)
        {
            how = null;
            var result = new List<uint>();

            MethodInfo em = Find(db, new[] { "EnumerateModifiedStrings", "GetModifiedStrings", "EnumerateEditedStrings" }, Type.EmptyTypes);
            if (em != null)
            {
                how = em.Name;
                AddIds(em.Invoke(db, null), result);
                return result.Distinct().ToList();
            }

            MethodInfo all = Find(db, new[] { "EnumerateStrings" }, Type.EmptyTypes);
            MethodInfo edited = Find(db, new[] { "isStringEdited", "IsStringEdited", "IsStringModified", "isStringModified" }, new[] { typeof(uint) });
            if (all != null && edited != null)
            {
                how = all.Name + " + " + edited.Name;
                var ids = new List<uint>();
                AddIds(all.Invoke(db, null), ids);
                foreach (uint id in ids)
                    if ((bool)edited.Invoke(db, new object[] { id })) result.Add(id);
                return result.Distinct().ToList();
            }
            return null;
        }

        static void AddIds(object seq, List<uint> into)
        {
            IEnumerable e = seq as IEnumerable;
            if (e == null) return;
            foreach (object o in e)
            {
                if (o is uint) into.Add((uint)o);
                else if (o is int) into.Add(unchecked((uint)(int)o));
                else if (o != null)
                {
                    // Some builds return objects/pairs: look for an Id / Key / Hash field.
                    foreach (string n in new[] { "Id", "ID", "Key", "Hash", "StringId" })
                    {
                        PropertyInfo p = o.GetType().GetProperty(n);
                        if (p != null) { object v = p.GetValue(o, null); if (v is uint) { into.Add((uint)v); break; } if (v is int) { into.Add(unchecked((uint)(int)v)); break; } }
                        FieldInfo f = o.GetType().GetField(n);
                        if (f != null) { object v = f.GetValue(o); if (v is uint) { into.Add((uint)v); break; } if (v is int) { into.Add(unchecked((uint)(int)v)); break; } }
                    }
                }
            }
        }

        public static string Text(object db, uint id)
        {
            MethodInfo g = Find(db, new[] { "GetString" }, new[] { typeof(uint) });
            if (g == null) return "";
            try { return (g.Invoke(db, new object[] { id }) as string) ?? ""; } catch { return ""; }
        }

        public static MethodInfo Reverter(object db)
        {
            return Find(db, new[] { "RevertString", "RevertStringById", "ResetString" }, new[] { typeof(uint) });
        }
    }

    internal class RevertStringsWindow : Window
    {
        readonly TextBox box;
        readonly Button revertButton;
        List<uint> found = new List<uint>();
        object db;

        public RevertStringsWindow()
        {
            Title = "Revert localized strings to vanilla";
            Width = 900; Height = 560;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;

            var root = new DockPanel { Margin = new Thickness(10) };

            var top = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
            var findButton = new Button { Content = "Find changed strings (preview)", Padding = new Thickness(10, 3, 10, 3) };
            findButton.Click += (s, e) => DoFind();
            top.Children.Add(findButton);
            DockPanel.SetDock(top, Dock.Top);
            root.Children.Add(top);

            var bottom = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
            revertButton = new Button { Content = "Revert all", Padding = new Thickness(16, 3, 16, 3), IsEnabled = false, Margin = new Thickness(0, 0, 8, 0) };
            revertButton.Click += (s, e) => DoRevert();
            var closeButton = new Button { Content = "Close", Padding = new Thickness(16, 3, 16, 3) };
            closeButton.Click += (s, e) => Close();
            bottom.Children.Add(revertButton);
            bottom.Children.Add(closeButton);
            DockPanel.SetDock(bottom, Dock.Bottom);
            root.Children.Add(bottom);

            box = new TextBox
            {
                IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                Text = "Press \"Find changed strings (preview)\"."
            };
            root.Children.Add(box);
            Content = root;
        }

        static string Short(string s)
        {
            s = (s ?? "").Replace("\r", " ").Replace("\n", " ");
            return s.Length > 120 ? s.Substring(0, 120) + "..." : s;
        }

        void DoFind()
        {
            revertButton.IsEnabled = false;
            string err;
            db = StringDb.Get(out err);
            if (db == null) { box.Text = err; return; }

            string how;
            found = StringDb.Modified(db, out how);
            if (found == null)
            {
                box.Text = "Found the string database, but not a way to list changed strings.\r\n" +
                           "Please send this list to Claude so the plugin can be adjusted:\r\n\r\n" + StringDb.Describe(db);
                return;
            }

            var sb = new StringBuilder();
            sb.AppendLine("Changed strings: " + found.Count + "   (found with " + how + ")");
            if (StringDb.Reverter(db) == null)
                sb.AppendLine("WARNING: no RevertString method found - reverting won't work. Send Claude the method list:\r\n" + StringDb.Describe(db));
            sb.AppendLine();
            foreach (uint id in found.OrderBy(x => x))
                sb.AppendLine("  0x" + id.ToString("x8") + "  " + Short(StringDb.Text(db, id)));
            box.Text = sb.ToString();
            revertButton.IsEnabled = found.Count > 0 && StringDb.Reverter(db) != null;
        }

        void DoRevert()
        {
            if (db == null || found == null || found.Count == 0) return;
            MethodInfo revert = StringDb.Reverter(db);
            if (revert == null) return;

            var answer = MessageBox.Show(this,
                "Revert all " + found.Count + " changed localized string(s) back to vanilla?\n\n" +
                "This cannot be undone inside Frosty. Back up your .fbproject first, and close the string editor tab.",
                "Revert localized strings", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) return;

            int done = 0, failed = 0;
            var log = new StringBuilder();
            foreach (uint id in found)
            {
                try { revert.Invoke(db, new object[] { id }); done++; }
                catch (Exception ex)
                {
                    failed++;
                    Exception inner = ex.InnerException ?? ex;
                    log.AppendLine("  FAILED 0x" + id.ToString("x8") + ": " + inner.Message);
                }
            }
            try { App.Logger.Log("[Revert Strings] Reverted " + done + " localized string(s), failed " + failed + "."); } catch { }

            string how;
            List<uint> still = StringDb.Modified(db, out how) ?? new List<uint>();

            var sb = new StringBuilder();
            sb.AppendLine("Done. Reverted: " + done + "   Failed: " + failed + "   Still changed afterwards: " + still.Count);
            sb.Append(log);
            if (still.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Still changed:");
                foreach (uint id in still.OrderBy(x => x)) sb.AppendLine("  0x" + id.ToString("x8") + "  " + Short(StringDb.Text(db, id)));
            }
            sb.AppendLine();
            sb.AppendLine("Remember: File > Save to keep the change.");
            box.Text = sb.ToString();
            revertButton.IsEnabled = false;
            found = still;
        }
    }
}
