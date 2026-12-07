// StringDictionaryPlugin.cs
// Frosty Editor plugin: build a complete picture of the game's localized strings.
//
//   Tools -> "String Dictionary..."
//
// ---------------------------------------------------------------------------
// THE PROBLEM THIS SOLVES
//
// Localization stores only  hash -> text.  The readable ID_ names exist ONLY as
// literal strings inside EBX assets. So:
//
//   - Export String List gives you   hash, text        (no names)
//   - Searching EBX gives you        name, asset       (no text)
//
// Neither half is usable alone. This plugin scans every EBX asset for Sid-style
// fields, hashes each name, and joins the result against an exported string list
// to produce the full picture:
//
//   ID_PLAY_SCR_SKIRMISH_SPLITSCREEN , 1A2B3C4D , "SPLIT SCREEN" , 2 assets
//
// It also lists ORPHANS - hashes that carry text but that no EBX asset names.
// "EWOK HUNT" (1C59EE66 and 2A048176) is expected to appear there, because the
// mode-select screen pulls mode names from a runtime data source rather than
// from a Sid field.
//
// ---------------------------------------------------------------------------
// HASH AUTO-CALIBRATION
//
// Frostbite's exact string-id hash is not documented here, so the plugin does
// not assume one. It tries several candidate functions, hashes every name it
// found, and counts how many land on a hash that actually exists in your string
// list. The candidate with the best hit rate wins, and the score is shown so you
// can see whether it really matched (expect a high percentage) or whether none
// of them fit (all scores near zero - tell the author, and add the correct
// function to Hashers below).
//
// If FrostySdk exposes its own hashing utility, that is tried first and will
// normally win outright.
//
// C# 5, single file, compiles with the .NET Framework's built-in csc.exe.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

using Frosty.Core;
using Frosty.Core.Attributes;
using Frosty.Core.Controls;
using Frosty.Core.Windows;
using FrostySdk.Ebx;
using FrostySdk.IO;
using FrostySdk.Managers;

using StringDictionaryPlugin;

[assembly: PluginDisplayName("String Dictionary")]
[assembly: PluginAuthor("Anonymous")]
[assembly: PluginVersion("1.0.0.0")]
[assembly: RegisterMenuExtension(typeof(StringDictMenuExtension))]

namespace StringDictionaryPlugin
{
    // ==================================================================
    public class StringRow
    {
        public string Id    { get; set; }
        public string Hash  { get; set; }
        public string Text  { get; set; }
        public string Where { get; set; }   // "3 assets: UI/... "
        public string Kind  { get; set; }   // NAMED / UNRESOLVED / ORPHAN
        public string Line  { get; set; }
        public string FirstAsset;
    }

    internal class RefEq : IEqualityComparer<object>
    {
        public new bool Equals(object a, object b) { return ReferenceEquals(a, b); }
        public int GetHashCode(object o) { return RuntimeHelpers.GetHashCode(o); }
    }

    // ==================================================================
    // Candidate hash functions. The right one is chosen by scoring against the
    // exported string list - see header.
    // ==================================================================
    public delegate uint Hasher(string s);

    public static class Hashes
    {
        // THE ONE THAT ACTUALLY WORKS for SW Battlefront II.
        //
        // Recovered by brute-forcing a parameter space against two confirmed
        // pairs (ID_PLAY_SCR_SKIRMISH_SPLITSCREEN -> C0519FDC "SPLIT SCREEN",
        // ID_NEWS_SCR_UNOPENED_TITLE -> 7F37F66D "UNOPENED CRATES"), then
        // validated at 117/117 against every ID_ name found in EBX.
        //
        // It is djb2 seeded with 0xFFFFFFFF rather than the usual 5381, which is
        // why every standard variant scores zero.
        public static uint Bf2(string s)
        {
            unchecked
            {
                uint h = 0xFFFFFFFF;
                byte[] b = Encoding.UTF8.GetBytes(s);
                for (int i = 0; i < b.Length; i++) h = h * 33 + b[i];
                return h;
            }
        }

        public static uint Fnv1(string s)
        {
            unchecked
            {
                uint h = 2166136261;
                for (int i = 0; i < s.Length; i++) { h = h * 16777619; h = h ^ (byte)s[i]; }
                return h;
            }
        }

        public static uint Fnv1a(string s)
        {
            unchecked
            {
                uint h = 2166136261;
                for (int i = 0; i < s.Length; i++) { h = h ^ (byte)s[i]; h = h * 16777619; }
                return h;
            }
        }

        public static uint Fnv1Lower(string s)  { return Fnv1(s.ToLowerInvariant()); }
        public static uint Fnv1aLower(string s) { return Fnv1a(s.ToLowerInvariant()); }

        // FNV-1 with the DICE offset basis seen in some Frostbite titles
        public static uint Fnv1Dice(string s)
        {
            unchecked
            {
                uint h = 5381;
                for (int i = 0; i < s.Length; i++) { h = h * 33; h = h ^ (byte)s[i]; }
                return h;
            }
        }

        public static uint Djb2(string s)
        {
            unchecked
            {
                uint h = 5381;
                for (int i = 0; i < s.Length; i++) h = ((h << 5) + h) + (byte)s[i];
                return h;
            }
        }

        public static uint Crc32(string s)
        {
            unchecked
            {
                uint[] t = CrcTable();
                uint h = 0xFFFFFFFF;
                for (int i = 0; i < s.Length; i++) h = (h >> 8) ^ t[(h ^ (byte)s[i]) & 0xFF];
                return ~h;
            }
        }

        private static uint[] crc;
        private static uint[] CrcTable()
        {
            if (crc != null) return crc;
            crc = new uint[256];
            unchecked
            {
                for (uint i = 0; i < 256; i++)
                {
                    uint c = i;
                    for (int k = 0; k < 8; k++) c = ((c & 1) != 0) ? (0xEDB88320 ^ (c >> 1)) : (c >> 1);
                    crc[i] = c;
                }
            }
            return crc;
        }

        // FrostySdk's own hashing utility, if we can find it by reflection.
        public static Hasher FromSdk(out string name)
        {
            name = null;
            try
            {
                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    string an = asm.GetName().Name;
                    if (an.IndexOf("Frosty", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    Type[] types;
                    try { types = asm.GetTypes(); } catch (Exception) { continue; }
                    for (int i = 0; i < types.Length; i++)
                    {
                        MethodInfo[] ms = types[i].GetMethods(BindingFlags.Public | BindingFlags.Static);
                        for (int j = 0; j < ms.Length; j++)
                        {
                            string mn = ms[j].Name;
                            if (mn != "HashString" && mn != "HashStringId" && mn != "Hash") continue;
                            ParameterInfo[] ps = ms[j].GetParameters();
                            if (ps.Length != 1 || ps[0].ParameterType != typeof(string)) continue;
                            if (ms[j].ReturnType != typeof(uint) && ms[j].ReturnType != typeof(int)) continue;
                            MethodInfo mi = ms[j];
                            name = types[i].Name + "." + mn;
                            return delegate(string s)
                            {
                                object r = mi.Invoke(null, new object[] { s });
                                return (r is int) ? unchecked((uint)(int)r) : (uint)r;
                            };
                        }
                    }
                }
            }
            catch (Exception) { }
            return null;
        }

        public static List<KeyValuePair<string, Hasher>> All()
        {
            List<KeyValuePair<string, Hasher>> l = new List<KeyValuePair<string, Hasher>>();
            string sdkName;
            Hasher sdk = FromSdk(out sdkName);
            if (sdk != null) l.Add(new KeyValuePair<string, Hasher>("SDK:" + sdkName, sdk));
            l.Add(new KeyValuePair<string, Hasher>("BF2 djb2/FFFFFFFF", Bf2));
            l.Add(new KeyValuePair<string, Hasher>("FNV-1",        Fnv1));
            l.Add(new KeyValuePair<string, Hasher>("FNV-1a",       Fnv1a));
            l.Add(new KeyValuePair<string, Hasher>("FNV-1 lower",  Fnv1Lower));
            l.Add(new KeyValuePair<string, Hasher>("FNV-1a lower", Fnv1aLower));
            l.Add(new KeyValuePair<string, Hasher>("FNV-1 x33",    Fnv1Dice));
            l.Add(new KeyValuePair<string, Hasher>("djb2",         Djb2));
            l.Add(new KeyValuePair<string, Hasher>("CRC32",        Crc32));
            return l;
        }
    }

    // ==================================================================
    // Frosty already knows how to turn an ID_ name into text - it does it every
    // time it renders a UI asset. Ask it, instead of reimplementing the hash.
    //
    // (Standard hashes were tested against a real 19,484-entry BF2 string list
    // and none matched: FNV-1, FNV-1a, djb2, CRC32 and lowercase variants all
    // scored 0/10 on known ids. The hash is custom, so reflection is the
    // reliable route and the candidate list is only a fallback.)
    // ==================================================================
    public static class Resolver
    {
        public static string How = "(not found)";
        private static object db;
        private static MethodInfo byName, byHash;
        private static Hasher sdkHash;

        public static void Init()
        {
            try
            {
                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type[] types;
                    try { types = asm.GetTypes(); } catch (Exception) { continue; }
                    for (int i = 0; i < types.Length; i++)
                    {
                        Type t = types[i];
                        if (t.Name.IndexOf("LocalizedStringDatabase", StringComparison.OrdinalIgnoreCase) < 0
                         && t.Name.IndexOf("LocalizedString", StringComparison.OrdinalIgnoreCase) < 0) continue;

                        object inst = null;
                        PropertyInfo cur = t.GetProperty("Current",
                            BindingFlags.Public | BindingFlags.Static);
                        if (cur != null) { try { inst = cur.GetValue(null, null); } catch (Exception) { } }
                        if (inst == null) continue;

                        MethodInfo[] ms = t.GetMethods(BindingFlags.Public | BindingFlags.Instance);
                        for (int j = 0; j < ms.Length; j++)
                        {
                            if (ms[j].Name != "GetString" || ms[j].ReturnType != typeof(string)) continue;
                            ParameterInfo[] ps = ms[j].GetParameters();
                            if (ps.Length != 1) continue;
                            if (ps[0].ParameterType == typeof(string)) byName = ms[j];
                            else if (ps[0].ParameterType == typeof(uint)) byHash = ms[j];
                        }
                        if (byName != null || byHash != null)
                        {
                            db = inst;
                            How = t.Name + (byName != null ? ".GetString(string)" : ".GetString(uint)");
                            break;
                        }
                    }
                    if (db != null) break;
                }
            }
            catch (Exception) { }

            string n;
            sdkHash = Hashes.FromSdk(out n);
            if (db != null && byName == null && sdkHash != null) How += " + " + n;
        }

        public static bool Available { get { return db != null && (byName != null || (byHash != null && sdkHash != null)); } }

        public static string Get(string id, out uint hash)
        {
            hash = 0;
            if (db == null) return null;
            try
            {
                if (byName != null)
                {
                    if (sdkHash != null) hash = sdkHash(id);
                    object r = byName.Invoke(db, new object[] { id });
                    return r as string;
                }
                if (byHash != null && sdkHash != null)
                {
                    hash = sdkHash(id);
                    object r = byHash.Invoke(db, new object[] { hash });
                    return r as string;
                }
            }
            catch (Exception) { }
            return null;
        }
    }

    // ==================================================================
    public static class Scanner
    {
        private static readonly Dictionary<Type, PropertyInfo[]> cache =
            new Dictionary<Type, PropertyInfo[]>();

        public static PropertyInfo[] Props(Type t)
        {
            lock (cache)
            {
                PropertyInfo[] p;
                if (cache.TryGetValue(t, out p)) return p;
                PropertyInfo[] all = t.GetProperties(BindingFlags.Public | BindingFlags.Instance);
                List<PropertyInfo> ok = new List<PropertyInfo>();
                for (int i = 0; i < all.Length; i++)
                    if (all[i].CanRead && all[i].GetIndexParameters().Length == 0) ok.Add(all[i]);
                p = ok.ToArray(); cache[t] = p; return p;
            }
        }

        // Any string-valued field that looks like a localization key.
        public static bool IsId(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length < 4) return false;
            if (!s.StartsWith("ID_", StringComparison.Ordinal)) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (!(char.IsLetterOrDigit(c) || c == '_')) return false;
            }
            return true;
        }

        public static void Collect(object o, int depth, HashSet<object> seen, List<string> found)
        {
            if (o == null || depth > 8) return;
            if (!o.GetType().IsValueType)
            {
                if (seen.Contains(o)) return;
                seen.Add(o);
            }

            PropertyInfo[] props = Props(o.GetType());
            for (int i = 0; i < props.Length; i++)
            {
                object v;
                try { v = props[i].GetValue(o, null); } catch (Exception) { continue; }
                if (v == null) continue;

                string s = null;
                if (v is string) s = (string)v;
                else if (v is CString) s = (string)(CString)v;

                if (s != null) { if (IsId(s)) found.Add(s); continue; }

                IList list = v as IList;
                if (list != null)
                {
                    for (int j = 0; j < list.Count; j++)
                    {
                        object e = list[j];
                        if (e == null) continue;
                        if (e is string) { if (IsId((string)e)) found.Add((string)e); continue; }
                        if (e is CString) { string cs = (string)(CString)e; if (IsId(cs)) found.Add(cs); continue; }
                        if (e is PointerRef) continue;              // objects visited separately
                        if (e.GetType().IsPrimitive || e is Guid) continue;
                        Collect(e, depth + 1, seen, found);
                    }
                    continue;
                }

                if (v is PointerRef) continue;
                if (v.GetType().IsPrimitive || v is Guid || v.GetType().IsEnum) continue;
                if (v is ResourceRef || v is FileRef || v is TypeRef || v is AssetClassGuid) continue;
                Collect(v, depth + 1, seen, found);
            }
        }
    }

    // ==================================================================
    public class OptionsWindow : Window
    {
        private static readonly Brush Bg  = new SolidColorBrush(Color.FromRgb(0x38,0x38,0x38));
        private static readonly Brush Fld = new SolidColorBrush(Color.FromRgb(0x25,0x25,0x25));
        private static readonly Brush Fg  = new SolidColorBrush(Color.FromRgb(0xDC,0xDC,0xDC));
        private static readonly Brush Dim = new SolidColorBrush(Color.FromRgb(0x9A,0x9A,0x9A));

        public string CsvPath = "";
        public string PathFilter = "";

        private TextBox csvBox, filterBox;

        public OptionsWindow()
        {
            Title = "String Dictionary";
            Width = 640; SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize; ShowInTaskbar = false; Background = Bg;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            try { Owner = Application.Current.MainWindow; } catch (Exception) { }

            StackPanel p = new StackPanel(); p.Margin = new Thickness(14);

            p.Children.Add(Label("Exported string list (hash,text) - from the localization plugin's "
                               + "\"Export String List\" button:"));
            Grid g = new Grid(); g.Margin = new Thickness(0,4,0,0);
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            csvBox = new TextBox(); csvBox.Background = Fld; csvBox.Foreground = Fg; csvBox.Height = 24;
            Grid.SetColumn(csvBox, 0); g.Children.Add(csvBox);
            Button browse = new Button(); browse.Content = "Browse..."; browse.Width = 84; browse.Height = 24;
            browse.Margin = new Thickness(6,0,0,0);
            browse.Click += delegate
            {
                Microsoft.Win32.OpenFileDialog d = new Microsoft.Win32.OpenFileDialog();
                d.Filter = "CSV files (*.csv)|*.csv|All files (*.*)|*.*";
                if (d.ShowDialog() == true) csvBox.Text = d.FileName;
            };
            Grid.SetColumn(browse, 1); g.Children.Add(browse);
            p.Children.Add(g);
            p.Children.Add(Note("Optional. Without it you get names only, no text, and no hash "
                              + "calibration."));

            p.Children.Add(Label("Only scan assets whose path starts with:"));
            filterBox = new TextBox(); filterBox.Background = Fld; filterBox.Foreground = Fg;
            filterBox.Height = 24; filterBox.Margin = new Thickness(0,4,0,0);
            p.Children.Add(filterBox);
            p.Children.Add(Note("Leave empty to scan everything - thorough, but it loads every EBX "
                              + "asset in the game and will take a while. \"UI/\" is a good first run."));

            StackPanel b = new StackPanel(); b.Orientation = Orientation.Horizontal;
            b.HorizontalAlignment = HorizontalAlignment.Right; b.Margin = new Thickness(0,14,0,0);
            Button ok = new Button(); ok.Content = "Build"; ok.Width = 90; ok.Height = 24; ok.IsDefault = true;
            ok.Click += delegate
            {
                CsvPath = csvBox.Text.Trim();
                PathFilter = filterBox.Text.Trim();
                DialogResult = true; Close();
            };
            Button cancel = new Button(); cancel.Content = "Cancel"; cancel.Width = 80; cancel.Height = 24;
            cancel.Margin = new Thickness(8,0,0,0); cancel.IsCancel = true;
            b.Children.Add(ok); b.Children.Add(cancel);
            p.Children.Add(b);
            Content = p;
        }

        private TextBlock Label(string t)
        { TextBlock b = new TextBlock(); b.Text = t; b.Foreground = Fg;
          b.TextWrapping = TextWrapping.Wrap; b.Margin = new Thickness(0,8,0,0); return b; }
        private TextBlock Note(string t)
        { TextBlock b = new TextBlock(); b.Text = t; b.Foreground = Dim; b.FontSize = 11;
          b.TextWrapping = TextWrapping.Wrap; b.Margin = new Thickness(0,3,0,0); return b; }
    }

    // ==================================================================
    public class ResultWindow : Window
    {
        private static readonly Brush Bg  = new SolidColorBrush(Color.FromRgb(0x2D,0x2D,0x2D));
        private static readonly Brush Fld = new SolidColorBrush(Color.FromRgb(0x25,0x25,0x25));
        private static readonly Brush Fg  = new SolidColorBrush(Color.FromRgb(0xDC,0xDC,0xDC));
        private static readonly Brush Dim = new SolidColorBrush(Color.FromRgb(0x9A,0x9A,0x9A));
        private static readonly Brush Bd  = new SolidColorBrush(Color.FromRgb(0x4A,0x4A,0x4A));

        private readonly List<StringRow> all;
        private List<StringRow> shown;
        private ListView list;
        private TextBox filter;
        private TextBlock status;
        private readonly string summary;

        public ResultWindow(List<StringRow> rows, string title, string summaryText)
        {
            all = rows; shown = rows; summary = summaryText;
            Title = title; Width = 1250; Height = 700; Background = Bg;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            try { Owner = Application.Current.MainWindow; } catch (Exception) { }

            Grid root = new Grid(); root.Margin = new Thickness(10);
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition());
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            filter = new TextBox(); filter.Background = Fld; filter.Foreground = Fg; filter.Height = 26;
            filter.Margin = new Thickness(0,0,0,8);
            filter.TextChanged += delegate { Apply(); };
            Grid.SetRow(filter, 0); root.Children.Add(filter);

            list = new ListView();
            list.Background = Fld; list.Foreground = Fg; list.BorderBrush = Bd;
            list.FontFamily = new FontFamily("Consolas, Courier New, monospace");
            list.FontSize = 12;
            GridView gv = new GridView();
            gv.Columns.Add(Col("Id",    400, "Id"));
            gv.Columns.Add(Col("Hash",   90, "Hash"));
            gv.Columns.Add(Col("Text",  400, "Text"));
            gv.Columns.Add(Col("Used by",290, "Where"));
            list.View = gv; list.ItemsSource = shown;
            Grid.SetRow(list, 1); root.Children.Add(list);

            Grid bot = new Grid(); bot.Margin = new Thickness(0,10,0,0);
            bot.ColumnDefinitions.Add(new ColumnDefinition());
            bot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            status = new TextBlock(); status.Foreground = Dim; status.FontSize = 11;
            status.VerticalAlignment = VerticalAlignment.Center; status.TextWrapping = TextWrapping.Wrap;
            status.Text = summary;
            Grid.SetColumn(status, 0); bot.Children.Add(status);
            StackPanel b = new StackPanel(); b.Orientation = Orientation.Horizontal;
            b.HorizontalAlignment = HorizontalAlignment.Right;
            b.Children.Add(Btn("Copy All", 90, delegate { CopyAll(); }, 0));
            b.Children.Add(Btn("Save CSV", 95, delegate { Save(); }, 8));
            Button cl = Btn("Close", 70, delegate { Close(); }, 8); cl.IsCancel = true; b.Children.Add(cl);
            Grid.SetColumn(b, 1); bot.Children.Add(b);
            Grid.SetRow(bot, 2); root.Children.Add(bot);
            Content = root;
        }

        private static GridViewColumn Col(string header, double w, string bind)
        {
            GridViewColumn c = new GridViewColumn();
            c.Header = header; c.Width = w;
            c.DisplayMemberBinding = new System.Windows.Data.Binding(bind);
            return c;
        }

        private Button Btn(string t, double w, RoutedEventHandler h, double m)
        { Button b = new Button(); b.Content = t; b.Width = w; b.Height = 24;
          b.Margin = new Thickness(m,0,0,0); b.Click += h; return b; }

        private void Apply()
        {
            string q = filter.Text.Trim();
            if (q.Length == 0) shown = all;
            else
            {
                shown = new List<StringRow>();
                for (int i = 0; i < all.Count; i++)
                {
                    StringRow r = all[i];
                    if ((r.Id ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0
                     || (r.Text ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0
                     || (r.Hash ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0
                     || (r.Where ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                        shown.Add(r);
                }
            }
            list.ItemsSource = shown;
            status.Text = shown.Count + " of " + all.Count + " shown.   " + summary;
        }

        private void CopyAll()
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < shown.Count; i++)
                sb.AppendLine(shown[i].Id + "\t" + shown[i].Hash + "\t" + shown[i].Text + "\t" + shown[i].Where);
            try { Clipboard.SetText(sb.ToString()); } catch (Exception) { }
        }

        private void Save()
        {
            Microsoft.Win32.SaveFileDialog d = new Microsoft.Win32.SaveFileDialog();
            d.Filter = "CSV files (*.csv)|*.csv|All files (*.*)|*.*";
            d.FileName = "string_dictionary.csv";
            if (d.ShowDialog() != true) return;
            try
            {
                using (StreamWriter w = new StreamWriter(d.FileName, false, Encoding.UTF8))
                {
                    w.WriteLine("Id,Hash,Text,Kind,UsedBy");
                    for (int i = 0; i < shown.Count; i++)
                        w.WriteLine(Q(shown[i].Id) + "," + Q(shown[i].Hash) + "," + Q(shown[i].Text)
                                  + "," + Q(shown[i].Kind) + "," + Q(shown[i].Where));
                }
                status.Text = "Saved to " + d.FileName;
            }
            catch (Exception ex) { MessageBox.Show("Could not save:\n" + ex.Message, "String Dictionary"); }
        }

        private static string Q(string v)
        {
            if (v == null) return "\"\"";
            return "\"" + v.Replace("\"", "\"\"").Replace("\r"," ").Replace("\n"," ") + "\"";
        }
    }

    // ==================================================================
    internal static class BuildAction
    {
        public static void Run()
        {
            OptionsWindow opt = new OptionsWindow();
            if (opt.ShowDialog() != true) return;

            // ---- load the exported string list -------------------------
            Dictionary<uint, string> table = new Dictionary<uint, string>();
            if (opt.CsvPath.Length > 0)
            {
                try { table = LoadCsv(opt.CsvPath); }
                catch (Exception ex)
                {
                    MessageBox.Show("Could not read the string list:\n" + ex.Message, "String Dictionary");
                    return;
                }
                if (table.Count == 0)
                {
                    MessageBox.Show("The string list parsed to zero entries.\n\n"
                        + "Expected lines shaped like:  0012E765,\"some text\"\n"
                        + "UTF-16 and UTF-8 are both handled.", "String Dictionary");
                    return;
                }
            }

            // ---- scan EBX ----------------------------------------------
            List<EbxAssetEntry> entries = new List<EbxAssetEntry>();
            foreach (EbxAssetEntry e in App.AssetManager.EnumerateEbx(""))
            {
                if (opt.PathFilter.Length > 0 &&
                    (e.Name == null || !e.Name.StartsWith(opt.PathFilter, StringComparison.OrdinalIgnoreCase)))
                    continue;
                entries.Add(e);
            }
            if (entries.Count == 0) { MessageBox.Show("No assets matched that path filter.", "String Dictionary"); return; }

            Dictionary<string, List<string>> uses = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            CancellationTokenSource cts = new CancellationTokenSource();
            int scanned = 0, failed = 0;

            FrostyTaskWindow.Show("Scanning assets for string ids", "",
                delegate(FrostyTaskWindow task)
                {
                    for (int i = 0; i < entries.Count; i++)
                    {
                        if (cts.IsCancellationRequested) break;
                        if ((i & 63) == 0)
                            task.Update(entries[i].Name, (i / (double)entries.Count) * 100.0d);
                        try
                        {
                            EbxAsset asset = App.AssetManager.GetEbx(entries[i]);
                            if (asset == null) continue;
                            scanned++;
                            HashSet<object> seen = new HashSet<object>(new RefEq());
                            List<string> found = new List<string>();
                            foreach (object o in asset.Objects)
                                if (o != null) Scanner.Collect(o, 0, seen, found);
                            for (int j = 0; j < found.Count; j++)
                            {
                                List<string> l;
                                if (!uses.TryGetValue(found[j], out l)) { l = new List<string>(); uses[found[j]] = l; }
                                if (!l.Contains(entries[i].Name)) l.Add(entries[i].Name);
                            }
                        }
                        catch (Exception) { failed++; }
                    }
                },
                true, delegate(FrostyTaskWindow t) { cts.Cancel(); });

            if (uses.Count == 0)
            {
                MessageBox.Show("Scanned " + scanned + " asset(s) and found no ID_ strings.\n\n"
                    + "Try a wider path filter.", "String Dictionary");
                return;
            }

            // ---- pick the hash function by scoring against the table ----
            List<string> names = new List<string>(uses.Keys);
            names.Sort(StringComparer.Ordinal);

            Resolver.Init();

            string hashName = "(none - no string list supplied)";
            Hasher hasher = null;
            int bestHits = 0;
            if (table.Count > 0 && !Resolver.Available)
            {
                List<KeyValuePair<string, Hasher>> cands = Hashes.All();
                for (int c = 0; c < cands.Count; c++)
                {
                    int hits = 0;
                    for (int i = 0; i < names.Count; i++)
                    {
                        uint h;
                        try { h = cands[c].Value(names[i]); } catch (Exception) { break; }
                        if (table.ContainsKey(h)) hits++;
                    }
                    if (hits > bestHits) { bestHits = hits; hasher = cands[c].Value; hashName = cands[c].Key; }
                }
                if (hasher == null) hashName = "(no candidate matched)";
            }

            // ---- build rows --------------------------------------------
            List<StringRow> rows = new List<StringRow>();
            HashSet<uint> claimed = new HashSet<uint>();

            for (int i = 0; i < names.Count; i++)
            {
                string id = names[i];
                List<string> where = uses[id];
                StringRow r = new StringRow();
                r.Id = id;
                r.FirstAsset = where.Count > 0 ? where[0] : "";
                r.Where = where.Count + (where.Count == 1 ? " asset: " : " assets: ") + r.FirstAsset;

                bool done = false;
                if (Resolver.Available)
                {
                    uint h;
                    string text = Resolver.Get(id, out h);
                    if (h != 0) { r.Hash = h.ToString("X8"); claimed.Add(h); }
                    if (!string.IsNullOrEmpty(text))
                    {
                        r.Text = text; r.Kind = "NAMED"; done = true;
                        // recover the hash by matching text back to the table
                        if (h == 0 && table.Count > 0)
                        {
                            foreach (KeyValuePair<uint, string> kv in table)
                                if (string.Equals(kv.Value, text, StringComparison.Ordinal))
                                { r.Hash = kv.Key.ToString("X8"); claimed.Add(kv.Key); break; }
                        }
                    }
                }
                if (!done && hasher != null)
                {
                    uint h = hasher(id);
                    r.Hash = h.ToString("X8");
                    string text;
                    if (table.TryGetValue(h, out text)) { r.Text = text; r.Kind = "NAMED"; claimed.Add(h); done = true; }
                }
                if (!done) { if (r.Text == null) r.Text = ""; r.Kind = "UNRESOLVED"; }
                rows.Add(r);
            }

            // orphans: text with no EBX asset naming it
            int orphans = 0;
            if (table.Count > 0 && (hasher != null || Resolver.Available))
            {
                foreach (KeyValuePair<uint, string> kv in table)
                {
                    if (claimed.Contains(kv.Key)) continue;
                    StringRow r = new StringRow();
                    r.Id = "(unnamed)"; r.Hash = kv.Key.ToString("X8"); r.Text = kv.Value;
                    r.Kind = "ORPHAN"; r.Where = "no EBX asset references this";
                    rows.Add(r); orphans++;
                }
            }

            rows.Sort(delegate(StringRow a, StringRow b)
            {
                int k = string.CompareOrdinal(a.Kind, b.Kind);
                if (k != 0) return k;
                return string.CompareOrdinal(a.Id ?? "", b.Id ?? "");
            });

            int resolved = 0;
            for (int i = 0; i < rows.Count; i++) if (rows[i].Kind == "NAMED") resolved++;
            double pct = names.Count > 0 ? (resolved * 100.0d / names.Count) : 0.0d;

            string method = Resolver.Available ? "Frosty: " + Resolver.How : "Hash: " + hashName;
            string summary = method
                + "  (" + resolved + "/" + names.Count + " resolved, " + pct.ToString("F1") + "%)"
                + "   |   " + orphans + " orphan(s), " + scanned + " asset(s) scanned"
                + (failed > 0 ? ", " + failed + " failed to load" : "");

            App.Logger.Log("[String Dictionary] {0}", summary);

            if (pct < 20.0d)
                MessageBox.Show("Only " + pct.ToString("F1") + "% of ids resolved to text.\n\n"
                    + "Names and usage are still correct - Text and Hash are not.\n\n"
                    + "Frosty's own string database could not be reached by reflection, and no "
                    + "candidate hash function matched. Standard hashes (FNV-1, FNV-1a, djb2, CRC32) "
                    + "are known NOT to match this game's table.",
                    "String Dictionary");

            new ResultWindow(rows, "String Dictionary", summary).Show();
        }

        // hash,"text"   - handles UTF-16 (what Frosty exports) and UTF-8
        private static Dictionary<uint, string> LoadCsv(string path)
        {
            Dictionary<uint, string> d = new Dictionary<uint, string>();
            Encoding enc = Encoding.UTF8;
            try
            {
                byte[] head = new byte[4];
                using (FileStream fs = File.OpenRead(path)) fs.Read(head, 0, 4);
                if (head[0] == 0xFF && head[1] == 0xFE) enc = Encoding.Unicode;
                else if (head[0] == 0xFE && head[1] == 0xFF) enc = Encoding.BigEndianUnicode;
                else if (head[1] == 0x00) enc = Encoding.Unicode;      // no BOM, but UTF-16LE shaped
            }
            catch (Exception) { }

            using (StreamReader sr = new StreamReader(path, enc, true))
            {
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    line = line.Trim();
                    if (line.Length == 0) continue;
                    int comma = line.IndexOf(',');
                    if (comma <= 0) continue;
                    string hs = line.Substring(0, comma).Trim().Trim('"');
                    string txt = line.Substring(comma + 1).Trim();
                    if (txt.Length >= 2 && txt[0] == '"' && txt[txt.Length - 1] == '"')
                        txt = txt.Substring(1, txt.Length - 2).Replace("\"\"", "\"");
                    uint h;
                    if (!uint.TryParse(hs, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out h)) continue;
                    d[h] = txt;
                }
            }
            return d;
        }
    }

    public class StringDictMenuExtension : MenuExtension
    {
        public override string TopLevelMenuName { get { return "Tools"; } }
        public override string SubLevelMenuName { get { return null; } }
        public override string MenuItemName { get { return "String Dictionary..."; } }
        public override ImageSource Icon
        {
            get
            {
                try
                {
                    return new ImageSourceConverter().ConvertFromString(
                        "pack://application:,,,/FrostyEditor;component/Images/Database.png") as ImageSource;
                }
                catch (Exception) { return null; }
            }
        }
        public override RelayCommand MenuItemClicked
        { get { return new RelayCommand(delegate(object o) { BuildAction.Run(); }); } }
    }
}
