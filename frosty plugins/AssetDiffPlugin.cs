// AssetDiffPlugin.cs  -  v4
// Frosty Editor plugin: point at WHERE a human changed something.
//
//   Right-click a modified asset -> "Show Changes..."
//   Tools -> "Show Changes..."              (selected asset)
//   Tools -> "Show Changes in Project..."   (every modified asset)
//
// Output is deliberately minimal - array name, index, what happened:
//
//   Object[80], added
//   Object[45], changed
//   EventConnection[27], changed
//   PropertyConnection[12], changed
//   LinkConnection[3], changed
//
// No values, no field names. Open the asset in Frosty and go to that index.
// Indices are positions in the MODIFIED asset, except "removed", which can only
// be a position in the original.
//
// ---------------------------------------------------------------------------
// TWO RULES MAKE THIS ACCURATE
//
// 1. __InstanceGuid IS THE SLOT NUMBER, NOT AN IDENTITY.
//    Objects carry placeholder guids of the form
//        00000000-0000-0000-0000-0000000000XX
//    and Frosty rewrites the object list sorted by type name on save, so
//    inserting one object renumbers everything after it. Version 3 of this
//    plugin compared __InstanceGuid as an ordinary field. Because it differs
//    for nearly every object after a re-save, no object ever matched, every
//    object fell through to "pair leftovers in file order", and unrelated
//    objects got compared against each other. That produced ~180 phantom rows
//    for an edit that touched three things. __InstanceGuid is suppressed here
//    and must stay suppressed.
//
// 2. A POINTER RENDERS AS ITS TARGET'S TYPE NAME.
//    Encoding WHICH object a pointer targets (slot number, ordinal, canonical
//    id) always drifts when the list is renumbered, and the drift is noise.
//    Type names cannot drift. Pointers to real-guid objects print the guid too,
//    since a real guid is a genuine identity.
//
// Regression test: an unmodified asset compared with itself must produce ZERO
// rows. Run it before trusting any output.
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

using AssetDiffPlugin;

[assembly: PluginDisplayName("Asset Diff (Show Changes)")]
[assembly: PluginAuthor("Anonymous")]
[assembly: PluginVersion("4.0.0.0")]
[assembly: RegisterMenuExtension(typeof(DiffSelectedMenuExtension))]
[assembly: RegisterMenuExtension(typeof(DiffProjectMenuExtension))]
[assembly: RegisterDataExplorerContextMenu(typeof(DiffContextMenuItem))]

namespace AssetDiffPlugin
{
    // ==================================================================
    public static class DiffOptions
    {
        // Fields that move as a side effect of a re-save, never as a human edit.
        // __InstanceGuid is the slot number - see rule 1 in the header.
        public static readonly HashSet<string> Suppressed =
            new HashSet<string>(StringComparer.Ordinal) { "__InstanceGuid", "Flags" };

        // Arrays reported by name. Key = property name, Value = label printed.
        public static readonly string[][] Arrays = new string[][]
        {
            new string[] { "PropertyConnections", "PropertyConnection" },
            new string[] { "EventConnections",    "EventConnection"    },
            new string[] { "LinkConnections",     "LinkConnection"     },
            new string[] { "Components",          "Component"          },
            new string[] { "Elements",            "Element"            }
        };

        public static bool IsSuppressed(string field) { return Suppressed.Contains(field); }

        public static string Label(string propName)
        {
            for (int i = 0; i < Arrays.Length; i++)
                if (string.Equals(propName, Arrays[i][0], StringComparison.OrdinalIgnoreCase))
                    return Arrays[i][1];
            return null;
        }
    }

    // ==================================================================
    public class DiffRow
    {
        public string Asset { get; set; }
        public string Line  { get; set; }
        public string Sort  { get; set; }
        public EbxAssetEntry Entry;
    }

    internal class RefEq : IEqualityComparer<object>
    {
        public new bool Equals(object a, object b) { return ReferenceEquals(a, b); }
        public int GetHashCode(object o) { return RuntimeHelpers.GetHashCode(o); }
    }

    // ==================================================================
    public static class Util
    {
        public static ImageSource LoadIcon(string uri)
        {
            try { return new ImageSourceConverter().ConvertFromString(uri) as ImageSource; }
            catch (Exception) { return null; }
        }

        public static string InstanceGuid(object obj)
        {
            if (obj == null) return "";
            try
            {
                MethodInfo mi = obj.GetType().GetMethod("GetInstanceGuid");
                if (mi == null) return "";
                object g = mi.Invoke(obj, null);
                return (g == null) ? "" : g.ToString();
            }
            catch (Exception) { return ""; }
        }

        public static bool IsPlaceholder(string guid)
        {
            return !string.IsNullOrEmpty(guid)
                && guid.StartsWith("00000000-0000-0000-0000-", StringComparison.OrdinalIgnoreCase);
        }
    }

    // ==================================================================
    // Renders values to text. Pointers become TYPE NAMES - see rule 2.
    // ==================================================================
    public static class Renderer
    {
        private const int MaxDepth = 10;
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

        public static string Fingerprint(object o, int depth)
        {
            if (o == null || depth > MaxDepth) return "";
            StringBuilder sb = new StringBuilder(o.GetType().Name).Append('{');
            PropertyInfo[] props = Props(o.GetType());
            for (int i = 0; i < props.Length; i++)
            {
                if (DiffOptions.IsSuppressed(props[i].Name)) continue;
                object v;
                try { v = props[i].GetValue(o, null); } catch (Exception) { continue; }
                sb.Append(props[i].Name).Append('=').Append(Value(v, depth + 1)).Append(';');
            }
            return sb.Append('}').ToString();
        }

        public static string Value(object v, int depth)
        {
            if (v == null) return "~";
            if (depth > MaxDepth) return "~deep";

            IList list = v as IList;
            if (list != null && !(v is string))
            {
                StringBuilder sb = new StringBuilder("(");
                for (int i = 0; i < list.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(Value(list[i], depth + 1));
                }
                return sb.Append(')').ToString();
            }

            string leaf;
            if (Leaf(v, out leaf)) return leaf;

            StringBuilder o = new StringBuilder();
            PropertyInfo[] props = Props(v.GetType());
            for (int i = 0; i < props.Length; i++)
            {
                if (DiffOptions.IsSuppressed(props[i].Name)) continue;
                object pv;
                try { pv = props[i].GetValue(v, null); } catch (Exception) { continue; }
                o.Append(props[i].Name).Append('=').Append(Value(pv, depth + 1)).Append(';');
            }
            return o.ToString();
        }

        public static bool Leaf(object v, out string text)
        {
            text = null;
            if (v == null) return false;
            Type t = v.GetType();
            if (v is string)  { text = (string)v; return true; }
            if (v is CString) { string s = (string)(CString)v; text = s ?? ""; return true; }
            if (v is Guid)    { text = v.ToString(); return true; }
            if (t.IsEnum)     { text = v.ToString(); return true; }
            if (t.IsPrimitive || v is decimal)
            { text = Convert.ToString(v, CultureInfo.InvariantCulture); return true; }
            if (v is PointerRef)  { text = Pointer((PointerRef)v); return true; }
            if (v is ResourceRef) { text = ((ulong)(ResourceRef)v).ToString("X16"); return true; }
            if (v is FileRef || v is TypeRef || v is AssetClassGuid) { text = v.ToString(); return true; }
            return false;
        }

        public static string Pointer(PointerRef p)
        {
            try
            {
                if (p.Type == PointerRefType.Null) return "~null";
                if (p.Type == PointerRefType.Internal)
                {
                    object t = p.Internal;
                    if (t == null) return "~null";
                    string type = t.GetType().Name;
                    string g = Util.InstanceGuid(t);
                    if (g.Length > 0 && !Util.IsPlaceholder(g)) return type + "|" + g;
                    return type;      // no slot, no ordinal - see rule 2
                }
                EbxImportReference r = p.External;
                EbxAssetEntry e = App.AssetManager.GetEbxEntry(r.FileGuid);
                return "ebx:" + (e != null ? e.Name : r.FileGuid.ToString());
            }
            catch (Exception) { return "~ptr"; }
        }
    }

    // ==================================================================
    public class AssetDiffer
    {
        private const int LcsLimit = 3000;
        private List<DiffRow> rows;
        private EbxAssetEntry entry;

        public List<DiffRow> Diff(EbxAssetEntry inEntry)
        {
            rows = new List<DiffRow>();
            entry = inEntry;

            EbxAsset modified, original;
            try
            {
                modified = App.AssetManager.GetEbx(entry);
                original = App.AssetManager.GetEbx(entry, true);   // unmodified, on disk
            }
            catch (Exception ex) { Add("!", "ERROR: " + ex.Message); return rows; }
            if (modified == null || original == null) { Add("!", "ERROR: could not load both versions"); return rows; }

            List<object> A = All(original), B = All(modified);

            // ---- pair objects -------------------------------------------
            RefEq eq = new RefEq();
            HashSet<object> usedA = new HashSet<object>(eq), usedB = new HashSet<object>(eq);
            List<KeyValuePair<object, object>> pairs = new List<KeyValuePair<object, object>>();

            PairBy(A, B, usedA, usedB, pairs, true);    // real guid  = identity
            PairBy(A, B, usedA, usedB, null,  false);   // identical content: cancel, nothing to say

            // leftovers of the same type: these are the edited ones
            Dictionary<string, List<object>> lA = ByType(A, usedA), lB = ByType(B, usedB);
            foreach (KeyValuePair<string, List<object>> kv in lB)
            {
                List<object> la;
                if (!lA.TryGetValue(kv.Key, out la)) continue;
                int n = Math.Min(la.Count, kv.Value.Count);
                for (int i = 0; i < n; i++)
                {
                    pairs.Add(new KeyValuePair<object, object>(la[i], kv.Value[i]));
                    usedA.Add(la[i]); usedB.Add(kv.Value[i]);
                }
            }

            // ---- paths, the way Frosty shows them ------------------------
            Dictionary<object, string> pathB = BuildPaths(modified, B);
            Dictionary<object, string> pathA = BuildPaths(original, A);

            // Array rows first; they also tell us which new objects are already
            // accounted for, so we do not report the same addition twice.
            HashSet<object> reported = new HashSet<object>(eq);
            for (int i = 0; i < pairs.Count; i++)
                Walk(pairs[i].Key, pairs[i].Value, Path(pathB, pairs[i].Value), reported);

            // A brand new object that no tracked array mentions.
            for (int i = 0; i < B.Count; i++)
            {
                if (usedB.Contains(B[i]) || reported.Contains(B[i])) continue;
                string p = Path(pathB, B[i]);
                Emit(p, p, "added", B[i].GetType().Name);
            }
            for (int i = 0; i < A.Count; i++)
            {
                if (usedA.Contains(A[i])) continue;
                string p = Path(pathA, A[i]);
                Emit("zz" + p, p, "removed", A[i].GetType().Name);
            }
            // arrays on objects that matched exactly still need checking? no -
            // identical content means identical arrays by definition.

            rows.Sort(delegate(DiffRow x, DiffRow y) { return string.CompareOrdinal(x.Sort, y.Sort); });
            return rows;
        }

        private static List<object> All(EbxAsset a)
        {
            List<object> l = new List<object>();
            foreach (object o in a.Objects) if (o != null) l.Add(o);
            return l;
        }

        private static void PairBy(List<object> A, List<object> B,
                                   HashSet<object> usedA, HashSet<object> usedB,
                                   List<KeyValuePair<object, object>> outPairs, bool realGuid)
        {
            Dictionary<string, List<object>> a = Bucket(A, usedA, realGuid);
            Dictionary<string, List<object>> b = Bucket(B, usedB, realGuid);
            foreach (KeyValuePair<string, List<object>> kv in b)
            {
                List<object> la;
                if (!a.TryGetValue(kv.Key, out la)) continue;
                int n = Math.Min(la.Count, kv.Value.Count);
                for (int i = 0; i < n; i++)
                {
                    if (outPairs != null)
                        outPairs.Add(new KeyValuePair<object, object>(la[i], kv.Value[i]));
                    usedA.Add(la[i]); usedB.Add(kv.Value[i]);
                }
            }
        }

        private static Dictionary<string, List<object>> Bucket(List<object> objs,
                                                               HashSet<object> used, bool realGuid)
        {
            Dictionary<string, List<object>> d = new Dictionary<string, List<object>>(StringComparer.Ordinal);
            for (int i = 0; i < objs.Count; i++)
            {
                object o = objs[i];
                if (used.Contains(o)) continue;
                string g = Util.InstanceGuid(o);
                bool real = g.Length > 0 && !Util.IsPlaceholder(g);
                if (real != realGuid) continue;
                string key = real ? "g:" + g : "f:" + Renderer.Fingerprint(o, 0);
                List<object> l;
                if (!d.TryGetValue(key, out l)) { l = new List<object>(); d[key] = l; }
                l.Add(o);
            }
            return d;
        }

        private static Dictionary<string, List<object>> ByType(List<object> objs, HashSet<object> used)
        {
            Dictionary<string, List<object>> d = new Dictionary<string, List<object>>(StringComparer.Ordinal);
            for (int i = 0; i < objs.Count; i++)
            {
                if (used.Contains(objs[i])) continue;
                string t = objs[i].GetType().Name;
                List<object> l;
                if (!d.TryGetValue(t, out l)) { l = new List<object>(); d[t] = l; }
                l.Add(objs[i]);
            }
            return d;
        }

        // Paths as Frosty's property grid shows them: the root asset's own
        // arrays are bare ("EventConnections[27]"), and nested objects are
        // reached through the property that points at them
        // ("Object.Components[80]"). The SDK's flat object array is NOT shown
        // in the editor, so its indices are never used here.
        private static Dictionary<object, string> BuildPaths(EbxAsset asset, List<object> all)
        {
            RefEq eq = new RefEq();
            Dictionary<object, string> path = new Dictionary<object, string>(eq);

            List<object> roots = new List<object>();
            try
            {
                PropertyInfo rs = asset.GetType().GetProperty("RootObjects");
                if (rs != null)
                {
                    IEnumerable e = rs.GetValue(asset, null) as IEnumerable;
                    if (e != null) foreach (object o in e) if (o != null) roots.Add(o);
                }
                if (roots.Count == 0)
                {
                    PropertyInfo r = asset.GetType().GetProperty("RootObject");
                    if (r != null)
                    {
                        object o = r.GetValue(asset, null);
                        if (o != null) roots.Add(o);
                    }
                }
            }
            catch (Exception) { }
            if (roots.Count == 0 && all.Count > 0) roots.Add(all[0]);

            Queue<object> q = new Queue<object>();
            for (int i = 0; i < roots.Count; i++)
                if (!path.ContainsKey(roots[i])) { path[roots[i]] = ""; q.Enqueue(roots[i]); }

            while (q.Count > 0)
            {
                object cur = q.Dequeue();
                string basePath = path[cur];
                PropertyInfo[] props = Renderer.Props(cur.GetType());
                for (int i = 0; i < props.Length; i++)
                {
                    if (DiffOptions.IsSuppressed(props[i].Name)) continue;
                    object v;
                    try { v = props[i].GetValue(cur, null); } catch (Exception) { continue; }
                    if (v == null) continue;

                    IList list = v as IList;
                    if (list != null && !(v is string))
                    {
                        for (int j = 0; j < list.Count; j++)
                        {
                            object t = Target(list[j]);
                            if (t == null || path.ContainsKey(t)) continue;
                            path[t] = Join(basePath, props[i].Name) + "[" + j + "]";
                            q.Enqueue(t);
                        }
                        continue;
                    }

                    object c = Target(v);
                    if (c == null || path.ContainsKey(c)) continue;
                    path[c] = Join(basePath, props[i].Name);
                    q.Enqueue(c);
                }
            }
            return path;
        }

        private static object Target(object v)
        {
            if (v == null) return null;
            if (!(v is PointerRef)) return null;
            PointerRef p = (PointerRef)v;
            if (p.Type != PointerRefType.Internal) return null;
            return p.Internal;
        }

        private static string Join(string a, string b)
        {
            return string.IsNullOrEmpty(a) ? b : a + "." + b;
        }

        private static string Path(Dictionary<object, string> map, object o)
        {
            string p;
            if (map.TryGetValue(o, out p) && p.Length > 0) return p;
            if (p != null && p.Length == 0) return "(root)";
            return "(" + o.GetType().Name + ")";
        }

        // Report only what a human edits: values on this object, and members of
        // its arrays. No parent "something inside me changed" rows - that is a
        // consequence, not an edit.
        private void Walk(object a, object b, string path, HashSet<object> reported)
        {
            if (a == null || b == null || a.GetType() != b.GetType()) return;
            PropertyInfo[] props = Renderer.Props(b.GetType());

            for (int i = 0; i < props.Length; i++)
            {
                if (DiffOptions.IsSuppressed(props[i].Name)) continue;
                object va, vb;
                try { va = props[i].GetValue(a, null); vb = props[i].GetValue(b, null); }
                catch (Exception) { continue; }

                IList la = va as IList, lb = vb as IList;
                if (la != null && lb != null && !(vb is string))
                {
                    if (DiffOptions.Label(props[i].Name) == null) continue;
                    Compare(Join(path, props[i].Name), la, lb, reported);
                    continue;
                }

                string ta = Renderer.Value(va, 2), tb = Renderer.Value(vb, 2);
                if (string.Equals(ta, tb, StringComparison.Ordinal)) continue;
                Emit(Join(path, props[i].Name), Join(path, props[i].Name),
                     "changed", Pretty(vb));
            }
        }

        private void Compare(string path, IList a, IList b, HashSet<object> reported)
        {
            List<string> na = new List<string>(), nb = new List<string>();
            for (int i = 0; i < a.Count; i++) na.Add(Renderer.Value(a[i], 1));
            for (int i = 0; i < b.Count; i++) nb.Add(Renderer.Value(b[i], 1));

            if (na.Count > LcsLimit || nb.Count > LcsLimit)
            {
                int n = Math.Min(na.Count, nb.Count);
                for (int i = 0; i < n; i++)
                    if (na[i] != nb[i]) Member(path, i, "changed", a[i], b[i], reported);
                for (int i = n; i < nb.Count; i++) Member(path, i, "added", null, b[i], reported);
                for (int i = n; i < na.Count; i++) Member(path, i, "removed", a[i], null, reported);
                return;
            }

            int[,] dp = new int[na.Count + 1, nb.Count + 1];
            for (int i = na.Count - 1; i >= 0; i--)
                for (int j = nb.Count - 1; j >= 0; j--)
                    dp[i, j] = (na[i] == nb[j]) ? dp[i + 1, j + 1] + 1
                                                : Math.Max(dp[i + 1, j], dp[i, j + 1]);

            List<int> dels = new List<int>(), ins = new List<int>();
            int x = 0, y = 0;
            while (x < na.Count && y < nb.Count)
            {
                if (na[x] == nb[y]) { x++; y++; }
                else if (dp[x + 1, y] >= dp[x, y + 1]) { dels.Add(x); x++; }
                else { ins.Add(y); y++; }
            }
            while (x < na.Count) { dels.Add(x); x++; }
            while (y < nb.Count) { ins.Add(y); y++; }

            // a delete and an insert at the same spot is one edit
            int k = 0;
            while (k < dels.Count && k < ins.Count)
            { Member(path, ins[k], "changed", a[dels[k]], b[ins[k]], reported); k++; }
            for (int m = k; m < ins.Count; m++)
                Member(path, ins[m], "added", null, b[ins[m]], reported);
            for (int m = k; m < dels.Count; m++)
                Member(path, dels[m], "removed", a[dels[m]], null, reported);
        }

        // Which field moved, and what it now holds. Up to 3, to keep one line.
        private static string Detail(object a, object b)
        {
            if (a == null || b == null || a.GetType() != b.GetType()) return Pretty(b);
            string leaf;
            if (Renderer.Leaf(b, out leaf)) return Pretty(b);

            List<string> bits = new List<string>();
            PropertyInfo[] props = Renderer.Props(b.GetType());
            for (int i = 0; i < props.Length && bits.Count < 3; i++)
            {
                if (DiffOptions.IsSuppressed(props[i].Name)) continue;
                object fa, fb;
                try { fa = props[i].GetValue(a, null); fb = props[i].GetValue(b, null); }
                catch (Exception) { continue; }
                if (fb is IList && !(fb is string)) continue;
                string ta = Renderer.Value(fa, 2), tb = Renderer.Value(fb, 2);
                if (string.Equals(ta, tb, StringComparison.Ordinal)) continue;
                bits.Add(props[i].Name + " = " + Pretty(fb));
            }
            return string.Join(", ", bits.ToArray());
        }

        // Human-readable value: ebx paths keep their path, internal pointers
        // show the target type, everything else prints as-is.
        private static string Pretty(object v)
        {
            if (v == null) return "";
            string s;
            if (!Renderer.Leaf(v, out s)) s = v.GetType().Name;

            if (s.StartsWith("ebx:", StringComparison.Ordinal)) s = s.Substring(4);
            else
            {
                int bar = s.IndexOf('|');
                if (bar > 0) s = s.Substring(0, bar);   // Type|guid -> Type
            }
            if (s.Length > 90) s = s.Substring(0, 90) + "...";
            return s;
        }

        // One array member. Marks the pointed-at object as reported so it is not
        // announced a second time as a bare new object.
        private void Member(string path, int index, string what, object oldV, object newV,
                            HashSet<object> reported)
        {
            object t = Target(newV);
            if (t != null && reported != null) reported.Add(t);

            string detail;
            if (what == "changed")      detail = Detail(oldV, newV);
            else if (what == "added")   detail = Pretty(newV);
            else                        detail = Pretty(oldV);

            Emit(path + "[" + index.ToString("D6") + "]", path + "[" + index + "]", what, detail);
        }

        private void Emit(string sort, string path, string what, string detail)
        {
            string line = path + ", " + what;
            if (!string.IsNullOrEmpty(detail)) line += ", " + detail;
            Add(sort, line);
        }

        private void Add(string sort, string line)
        {
            DiffRow r = new DiffRow();
            r.Asset = entry.Name; r.Sort = sort; r.Line = line; r.Entry = entry;
            rows.Add(r);
        }
    }

    // ==================================================================
    public class DiffWindow : Window
    {
        private static readonly Brush Bg  = new SolidColorBrush(Color.FromRgb(0x2D,0x2D,0x2D));
        private static readonly Brush Fld = new SolidColorBrush(Color.FromRgb(0x25,0x25,0x25));
        private static readonly Brush Fg  = new SolidColorBrush(Color.FromRgb(0xDC,0xDC,0xDC));
        private static readonly Brush Dim = new SolidColorBrush(Color.FromRgb(0x9A,0x9A,0x9A));
        private static readonly Brush Bd  = new SolidColorBrush(Color.FromRgb(0x4A,0x4A,0x4A));

        private readonly List<DiffRow> rows;
        private ListView list;
        private TextBlock status;

        public DiffWindow(List<DiffRow> r, string title)
        {
            rows = r;
            Title = title; Width = 620; Height = 620; Background = Bg;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            try { Owner = Application.Current.MainWindow; } catch (Exception) { }

            Grid root = new Grid(); root.Margin = new Thickness(10);
            root.RowDefinitions.Add(new RowDefinition());
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            list = new ListView();
            list.Background = Fld; list.Foreground = Fg; list.BorderBrush = Bd;
            list.FontFamily = new FontFamily("Consolas, Courier New, monospace");
            list.FontSize = 13;
            list.MouseDoubleClick += delegate { Reveal(); };
            GridView gv = new GridView();
            GridViewColumn c = new GridViewColumn();
            c.Header = "Change"; c.Width = 560;
            c.DisplayMemberBinding = new System.Windows.Data.Binding("Line");
            gv.Columns.Add(c);
            list.View = gv; list.ItemsSource = rows;
            Grid.SetRow(list, 0); root.Children.Add(list);

            Grid bot = new Grid(); bot.Margin = new Thickness(0,10,0,0);
            bot.ColumnDefinitions.Add(new ColumnDefinition());
            bot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            status = new TextBlock(); status.Foreground = Dim; status.FontSize = 11;
            status.VerticalAlignment = VerticalAlignment.Center; status.TextWrapping = TextWrapping.Wrap;
            status.Text = rows.Count + " change(s). Indices are positions in the modified asset.";
            Grid.SetColumn(status, 0); bot.Children.Add(status);

            StackPanel b = new StackPanel(); b.Orientation = Orientation.Horizontal;
            b.HorizontalAlignment = HorizontalAlignment.Right;
            b.Children.Add(Btn("Show in Explorer", 120, delegate { Reveal(); }, 0));
            b.Children.Add(Btn("Copy All", 85, delegate { CopyAll(); }, 8));
            b.Children.Add(Btn("Save", 70, delegate { Save(); }, 8));
            Button cl = Btn("Close", 70, delegate { Close(); }, 8); cl.IsCancel = true; b.Children.Add(cl);
            Grid.SetColumn(b, 1); bot.Children.Add(b);
            Grid.SetRow(bot, 1); root.Children.Add(bot);
            Content = root;
        }

        private Button Btn(string t, double w, RoutedEventHandler h, double m)
        { Button b = new Button(); b.Content = t; b.Width = w; b.Height = 24;
          b.Margin = new Thickness(m,0,0,0); b.Click += h; return b; }

        private void Reveal()
        {
            DiffRow r = list.SelectedItem as DiffRow;
            if (r == null || r.Entry == null) return;
            try
            {
                FrostyDataExplorer ex = App.EditorWindow.DataExplorer;
                if (ex != null) ex.SelectAsset(r.Entry);
                Window m = Application.Current.MainWindow; if (m != null) m.Activate();
            }
            catch (Exception e) { MessageBox.Show("Could not reveal:\n" + e.Message, "Asset Diff"); }
        }

        private void CopyAll()
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < rows.Count; i++) sb.AppendLine(rows[i].Line);
            try { Clipboard.SetText(sb.ToString()); status.Text = "Copied " + rows.Count + " line(s)."; }
            catch (Exception) { }
        }

        private void Save()
        {
            if (rows.Count == 0) { MessageBox.Show("Nothing to save.", "Asset Diff"); return; }
            Microsoft.Win32.SaveFileDialog d = new Microsoft.Win32.SaveFileDialog();
            d.Title = "Save change list";
            d.Filter = "Text files (*.txt)|*.txt|All files (*.*)|*.*";
            d.FileName = "asset_changes.txt";
            if (d.ShowDialog() != true) return;
            try
            {
                using (StreamWriter w = new StreamWriter(d.FileName, false, Encoding.UTF8))
                    for (int i = 0; i < rows.Count; i++) w.WriteLine(rows[i].Line);
                status.Text = "Saved to " + d.FileName;
            }
            catch (Exception ex) { MessageBox.Show("Could not save:\n" + ex.Message, "Asset Diff"); }
        }
    }

    // ==================================================================
    internal static class DiffAction
    {
        public static void One()
        {
            EbxAssetEntry e = App.SelectedAsset as EbxAssetEntry;
            if (e == null) { MessageBox.Show("Select an asset first.", "Asset Diff"); return; }
            if (!e.IsModified &&
                MessageBox.Show("That asset is not modified.\n\nCompare anyway? "
                    + "(a clean asset must produce ZERO rows - this is the regression test)",
                    "Asset Diff", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            Show(new AssetDiffer().Diff(e), "Changes - " + e.Filename);
        }

        public static void All()
        {
            List<EbxAssetEntry> mods = new List<EbxAssetEntry>(App.AssetManager.EnumerateEbx("", true));
            if (mods.Count == 0) { MessageBox.Show("No modified EBX assets in this project.", "Asset Diff"); return; }

            List<DiffRow> rows = new List<DiffRow>();
            CancellationTokenSource cts = new CancellationTokenSource();
            FrostyTaskWindow.Show("Comparing Modified Assets", "",
                delegate(FrostyTaskWindow task)
                {
                    AssetDiffer d = new AssetDiffer();
                    for (int i = 0; i < mods.Count; i++)
                    {
                        if (cts.IsCancellationRequested) break;
                        task.Update(mods[i].Name, (i / (double)mods.Count) * 100.0d);
                        try
                        {
                            List<DiffRow> r = d.Diff(mods[i]);
                            if (r.Count == 0) continue;
                            DiffRow h = new DiffRow();
                            h.Asset = mods[i].Name; h.Sort = "";
                            h.Line = "=== " + mods[i].Name + " ==="; h.Entry = mods[i];
                            rows.Add(h); rows.AddRange(r);
                        }
                        catch (Exception ex) { App.Logger.Log("[Asset Diff] {0}: {1}", mods[i].Name, ex.Message); }
                    }
                },
                true, delegate(FrostyTaskWindow task) { cts.Cancel(); });
            Show(rows, "Changes - whole project (" + mods.Count + " asset(s))");
        }

        private static void Show(List<DiffRow> rows, string title)
        {
            if (rows.Count == 0) { MessageBox.Show("No differences found.", "Asset Diff"); return; }
            App.Logger.Log("[Asset Diff] {0} change(s)", rows.Count);
            new DiffWindow(rows, title).Show();
        }
    }

    public class DiffSelectedMenuExtension : MenuExtension
    {
        public override string TopLevelMenuName { get { return "Tools"; } }
        public override string SubLevelMenuName { get { return null; } }
        public override string MenuItemName { get { return "Show Changes..."; } }
        public override ImageSource Icon
        { get { return Util.LoadIcon("pack://application:,,,/FrostyEditor;component/Images/Compile.png"); } }
        public override RelayCommand MenuItemClicked
        { get { return new RelayCommand(delegate(object o) { DiffAction.One(); }); } }
    }

    public class DiffProjectMenuExtension : MenuExtension
    {
        public override string TopLevelMenuName { get { return "Tools"; } }
        public override string SubLevelMenuName { get { return null; } }
        public override string MenuItemName { get { return "Show Changes in Project..."; } }
        public override ImageSource Icon
        { get { return Util.LoadIcon("pack://application:,,,/FrostyEditor;component/Images/Database.png"); } }
        public override RelayCommand MenuItemClicked
        { get { return new RelayCommand(delegate(object o) { DiffAction.All(); }); } }
    }

    public class DiffContextMenuItem : DataExplorerContextMenuExtension
    {
        public override string ContextItemName { get { return "Show Changes..."; } }
        public override ImageSource Icon
        { get { return Util.LoadIcon("pack://application:,,,/FrostyEditor;component/Images/Compile.png"); } }
        public override RelayCommand ContextItemClicked
        { get { return new RelayCommand(delegate(object o) { DiffAction.One(); }); } }
    }
}
