// XmlImportSyncPlugin.cs
// Frosty Editor 1.0.6.3 plugin: import an XML export into an asset and make the
// asset's OBJECT LIST match the XML - adding objects the XML has and the asset
// lacks, removing objects the asset has and the XML lacks - then write every
// field from the XML.
//
//   Tools -> "Import XML (sync objects)..."
//   Right-click an asset -> "Import XML (sync objects)..."
//
// ---------------------------------------------------------------------------
// WHY THE STRICT IMPORTER COULD NOT ADD OBJECTS
//
//   In Frosty 1.0.6.3 the method is
//       public void AddObject(dynamic obj, bool root = false)       (EbxReader.cs)
//   i.e. TWO parameters. The strict importer looked for AddObject(object) and
//   then for any AddObject with ONE parameter, found neither, and every commit
//   that needed a new object failed with "could not add ... to the asset".
//   It also never removed objects, never set an instance guid on placeholder
//   objects (so they collided with internal id 0), never called asset.Update()
//   (so new external references never reached the dependency list), and could
//   not read BoxedValueRef / TypeRef / FileRef / ResourceRef values, so an
//   InterfaceDescriptor field like  <Value>CString "IAICargoV01"</Value>
//   was skipped.
//
// ---------------------------------------------------------------------------
// WHAT THIS ONE DOES (same rules Frosty's own editor uses)
//
//   MATCH        root  : the XML's first object  <->  the asset's root object
//                guid  : real guid  -> same guid in the asset
//                slot  : 00000000-0000-0000-0000-XXXXXXXXXXXX placeholders
//                        -> (type, ordinal within that type)
//
//   ADD          objects only in the XML are created from the SDK type library.
//                Real guid  -> AssetClassGuid(guid, -1)
//                Placeholder-> AssetClassGuid(Guid.Empty, -1)   (stays internal)
//                then  asset.AddObject(obj, false)  - Frosty assigns the id.
//
//   REMOVE       objects only in the asset are removed from it.
//
//   REPLACE      same real guid, different type -> old removed, new created
//                with that guid.
//
//   WRITE        every field in the XML, including BoxedValueRef, TypeRef,
//                FileRef, ResourceRef, enums, structs and arrays.
//
//   FINISH       dangling internal pointers are cleared, asset.Update() runs
//                (what the property grid does after every edit), then
//                AssetManager.ModifyEbx.
//
//   A DRY RUN always runs first and lists every ADD / REMOVE / REPLACE / ERROR.
//   Nothing touches the asset unless the dry run had zero errors and you say yes.
//
// ---------------------------------------------------------------------------
// v1.1 - FROSTY'S HIDDEN TEXT COPIES OF HASH NUMBERS
//
//   Next to some hash numbers Frosty keeps a hidden text copy (stock XML
//   exports leave it out; a reflection export shows it):
//       PropertyConnection / LinkConnection
//           SourceFieldId -> SourceField "0x0b87df4b",  TargetFieldId -> TargetField
//       KitLimitation
//           MaxCountProperty -> MaxCount, PriceProperty -> Price,
//           EnabledAtStageProperty -> EnabledAtStage
//       DataField / EventSpec (where this Frosty keeps one)   Id -> Name
//   After the project is saved and reopened the TEXT COPY WINS. v1.0 built
//   each list item on a copy of the old item and wrote only the number, so
//   the old text stayed and the number went back on reopen (seen on the
//   Cargo hero price links, Nov 2026: Rebel links reverted to the values of
//   the prefab they were duplicated from, Empire links to an older step).
//
//   With "Keep Frosty's hidden text copies in step" on (the default):
//     - a text copy in the XML is written before the numbers, so a number
//       the XML gives is written last and wins;
//     - when an item has been built, a text copy that no longer stands for
//       its number becomes "0x%08x" of the number. An EMPTY copy is left
//       empty: Frosty then keeps the number, as it does for new items;
//     - if the XML gives a text copy but not its number, the number is
//       taken from the text ("0x..." hex, otherwise the FNV-1 hash);
//     - after the writes, every object the XML touched is checked again.
//   The dry run lists which types keep copies and how many it set.
//
// C# 5, single file, compiles with the .NET Framework's built-in csc.exe the
// same way as XmlImportStrictPlugin. Both plugins can be installed together.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Xml.Linq;

using Frosty.Core;
using Frosty.Core.Attributes;
using FrostySdk;
using FrostySdk.Ebx;
using FrostySdk.IO;
using FrostySdk.Managers;

using XmlImportSyncPlugin;

[assembly: PluginDisplayName("XML Import (sync objects)")]
[assembly: PluginAuthor("Anonymous")]
[assembly: PluginVersion("1.1.0.0")]
[assembly: RegisterMenuExtension(typeof(SyncImportMenuExtension))]
[assembly: RegisterDataExplorerContextMenu(typeof(SyncImportContextMenuItem))]

namespace XmlImportSyncPlugin
{
    // ==================================================================
    public class SyncMsg
    {
        public string Kind { get; set; }   // ADD / REMOVE / REPLACE / SKIP / WARN / ERROR / INFO
        public string Text { get; set; }
        public string Line { get { return Kind.PadRight(8) + Text; } }
    }

    internal class RefEq : IEqualityComparer<object>
    {
        public new bool Equals(object a, object b) { return ReferenceEquals(a, b); }
        public int GetHashCode(object o) { return RuntimeHelpers.GetHashCode(o); }
    }

    public class SyncOptions
    {
        public bool CreateMissing = true;     // add objects the XML has and the asset lacks
        public bool RemoveExtra = true;       // remove objects the asset has and the XML lacks
        public bool ReplaceTypeChanged = true;// same guid, different type -> replace
        public bool AdoptRootGuid = false;    // give the asset's root the XML root's guid
        public bool KeepAssetName = true;     // never overwrite the root object's Name
        public bool AllowMissingExternal = false; // write nullptr for refs to assets not in the project
        public bool SyncNameCopies = true;    // keep Frosty's hidden text copies of hash numbers in step (v1.1)
    }

    // ==================================================================
    internal static class U
    {
        private static readonly Dictionary<Type, PropertyInfo[]> cache = new Dictionary<Type, PropertyInfo[]>();

        public static PropertyInfo[] Props(Type t)
        {
            lock (cache)
            {
                PropertyInfo[] p;
                if (cache.TryGetValue(t, out p)) return p;
                PropertyInfo[] all = t.GetProperties(BindingFlags.Public | BindingFlags.Instance);
                List<PropertyInfo> ok = new List<PropertyInfo>();
                for (int i = 0; i < all.Length; i++)
                    if (all[i].GetIndexParameters().Length == 0) ok.Add(all[i]);
                p = ok.ToArray(); cache[t] = p; return p;
            }
        }

        public static PropertyInfo Prop(Type t, string name)
        {
            PropertyInfo[] ps = Props(t);
            for (int i = 0; i < ps.Length; i++)
                if (string.Equals(ps[i].Name, name, StringComparison.Ordinal)) return ps[i];
            for (int i = 0; i < ps.Length; i++)
                if (string.Equals(ps[i].Name, name, StringComparison.OrdinalIgnoreCase)) return ps[i];
            return null;
        }

        public static bool HasAttr(MemberInfo m, string attrTypeName)
        {
            try
            {
                object[] a = m.GetCustomAttributes(true);
                for (int i = 0; i < a.Length; i++)
                    if (a[i].GetType().Name == attrTypeName) return true;
            }
            catch (Exception) { }
            return false;
        }

        public static AssetClassGuid GetGuid(object o)
        {
            MethodInfo mi = o.GetType().GetMethod("GetInstanceGuid", Type.EmptyTypes);
            if (mi == null) return new AssetClassGuid(Guid.Empty, -1);
            return (AssetClassGuid)mi.Invoke(o, null);
        }

        public static void SetGuid(object o, AssetClassGuid g)
        {
            MethodInfo mi = o.GetType().GetMethod("SetInstanceGuid");
            if (mi == null) throw new InvalidOperationException(o.GetType().Name + " has no SetInstanceGuid");
            mi.Invoke(o, new object[] { g });
        }

        public static bool IsPlaceholder(string guid)
        {
            return string.IsNullOrEmpty(guid)
                || guid.StartsWith("00000000-0000-0000-0000-", StringComparison.OrdinalIgnoreCase);
        }

        public static string Describe(object o)
        {
            if (o == null) return "(null)";
            AssetClassGuid g = GetGuid(o);
            return o.GetType().Name + " " + g.ToString();
        }

        // "[Type] guid"  |  "[Ebx] Some/Path [guid]"  |  "nullptr"
        public static bool ParsePointer(string s, out string kind, out string path, out string guid)
        {
            kind = null; path = ""; guid = "";
            if (s == null) return false;
            s = s.Trim();
            if (s.Length == 0 || s == "nullptr" || s == "(none)") { kind = "null"; return true; }
            if (!s.StartsWith("[", StringComparison.Ordinal)) return false;
            int close = s.IndexOf(']');
            if (close < 0) return false;
            string tag = s.Substring(1, close - 1).Trim();
            string rest = s.Substring(close + 1).Trim();
            if (string.Equals(tag, "Ebx", StringComparison.OrdinalIgnoreCase))
            {
                kind = "ebx";
                if (rest.StartsWith("BadRef", StringComparison.Ordinal)) { kind = "badref"; path = rest; return true; }
                int lb = rest.LastIndexOf('[');
                int rb = rest.LastIndexOf(']');
                if (lb >= 0 && rb > lb)
                {
                    path = rest.Substring(0, lb).Trim();
                    guid = rest.Substring(lb + 1, rb - lb - 1).Trim();
                }
                else guid = rest;
                return true;
            }
            kind = "internal";
            path = tag;        // type name of the target, informational
            guid = rest;
            return true;
        }
    }

    // ==================================================================
    // v1.1 - Frosty's hidden text copies of hash numbers (see the header).
    // A pair is a text field (string or CString) next to an int/uint field:
    //     X  <->  XId          SourceField <-> SourceFieldId
    //     X  <->  XProperty    Price <-> PriceProperty
    //     Name  <->  Id        DataField, EventSpec (where kept)
    // A pair is "confirmed" when the text field is marked hidden/transient,
    // or when the number is an EBX field and the text is not. An unconfirmed
    // pair is only ever changed when its text is a "0x..." number.
    // ==================================================================
    internal class NameCopyPair
    {
        public PropertyInfo Number;   // the game's field, int or uint
        public PropertyInfo Text;     // Frosty's copy, string or CString
        public bool Confirmed;
    }

    internal static class NameCopies
    {
        private static readonly Dictionary<Type, NameCopyPair[]> cache = new Dictionary<Type, NameCopyPair[]>();

        public static NameCopyPair[] For(Type t)
        {
            lock (cache)
            {
                NameCopyPair[] r;
                if (cache.TryGetValue(t, out r)) return r;
                List<NameCopyPair> found = new List<NameCopyPair>();
                PropertyInfo[] ps = U.Props(t);
                for (int i = 0; i < ps.Length; i++)
                {
                    PropertyInfo m = ps[i];
                    if (m.PropertyType != typeof(string) && m.PropertyType != typeof(CString)) continue;
                    if (!m.CanRead || !m.CanWrite) continue;
                    string[] names = m.Name == "Name"
                        ? new string[] { "Id" }
                        : new string[] { m.Name + "Id", m.Name + "Property" };
                    for (int k = 0; k < names.Length; k++)
                    {
                        PropertyInfo n = Exact(ps, names[k]);
                        if (n == null || !n.CanRead || !n.CanWrite) continue;
                        if (n.PropertyType != typeof(int) && n.PropertyType != typeof(uint)) continue;
                        NameCopyPair p = new NameCopyPair();
                        p.Number = n;
                        p.Text = m;
                        p.Confirmed = U.HasAttr(m, "IsTransientAttribute") || U.HasAttr(m, "IsHiddenAttribute")
                            || (U.HasAttr(n, "EbxFieldMetaAttribute") && !U.HasAttr(m, "EbxFieldMetaAttribute"));
                        found.Add(p);
                        break;
                    }
                }
                r = found.ToArray();
                cache[t] = r;
                return r;
            }
        }

        private static PropertyInfo Exact(PropertyInfo[] ps, string name)
        {
            for (int i = 0; i < ps.Length; i++)
                if (string.Equals(ps[i].Name, name, StringComparison.Ordinal)) return ps[i];
            return null;
        }

        private static bool IsCopyField(Type t, string name)
        {
            NameCopyPair[] ps = For(t);
            for (int i = 0; i < ps.Length; i++)
                if (string.Equals(ps[i].Text.Name, name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // Text copies first, so a number the XML gives is written after its copy.
        public static List<XElement> TextFirst(Type t, List<XElement> subs)
        {
            if (For(t).Length == 0) return subs;
            List<XElement> first = new List<XElement>();
            List<XElement> rest = new List<XElement>();
            for (int i = 0; i < subs.Count; i++)
            {
                if (IsCopyField(t, subs[i].Name.LocalName)) first.Add(subs[i]);
                else rest.Add(subs[i]);
            }
            first.AddRange(rest);
            return first;
        }

        // Frostbite field-name hash (FNV-1, 32 bit): "Out" -> 0x0b87df4b
        public static uint Fnv1(string s)
        {
            byte[] b = Encoding.UTF8.GetBytes(s);
            uint h = 5381;
            unchecked { for (int i = 0; i < b.Length; i++) h = (h * 33u) ^ b[i]; }
            return h;
        }

        private static bool TryHex(string s, out uint v)
        {
            v = 0;
            s = s.Trim();
            if (s.Length < 3 || s.Length > 10 || !s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return false;
            return uint.TryParse(s.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out v);
        }

        // the number a text copy stands for: "0x..." hex, otherwise the hash of the name
        private static uint FromText(string s)
        {
            uint v;
            if (TryHex(s, out v)) return v;
            return Fnv1(s.Trim());
        }

        private static string TextOf(object v)
        {
            if (v == null) return null;
            string s = v.ToString();
            return s == null ? null : s.Trim();
        }

        private static bool GetNumber(object o, PropertyInfo p, out uint num)
        {
            num = 0;
            object v;
            try { v = p.GetValue(o, null); } catch (Exception) { return false; }
            if (v is int) { num = unchecked((uint)(int)v); return true; }
            if (v is uint) { num = (uint)v; return true; }
            return false;
        }

        private static void SetNumber(object o, PropertyInfo p, uint num)
        {
            object v = p.PropertyType == typeof(int) ? (object)unchecked((int)num) : (object)num;
            p.SetValue(o, v, null);
        }

        private static void SetText(object o, PropertyInfo p, string s)
        {
            object v = p.PropertyType == typeof(CString) ? (object)new CString(s) : (object)s;
            p.SetValue(o, v, null);
        }

        private static void Count(Dictionary<string, int> tally, object o, PropertyInfo p)
        {
            if (tally == null) return;
            string key = o.GetType().Name + "." + p.Name;
            int c;
            tally.TryGetValue(key, out c);
            tally[key] = c + 1;
        }

        // One value. xmlNames = the fields the XML wrote on it (null = not known).
        public static void Fix(object o, HashSet<string> xmlNames, Dictionary<string, int> copies, Dictionary<string, int> fromText)
        {
            if (o == null) return;
            NameCopyPair[] pairs = For(o.GetType());
            for (int i = 0; i < pairs.Length; i++)
            {
                NameCopyPair p = pairs[i];
                uint num;
                if (!GetNumber(o, p.Number, out num)) continue;
                string text;
                try { text = TextOf(p.Text.GetValue(o, null)); } catch (Exception) { continue; }
                if (string.IsNullOrEmpty(text)) continue;   // no copy kept: Frosty keeps the number

                if (p.Confirmed && xmlNames != null
                    && xmlNames.Contains(p.Text.Name) && !xmlNames.Contains(p.Number.Name))
                {
                    // the XML gave the text copy but not the number: the number follows the text
                    uint want = FromText(text);
                    if (want != num)
                    {
                        try { SetNumber(o, p.Number, want); Count(fromText, o, p.Number); }
                        catch (Exception) { }
                    }
                    continue;
                }

                uint has;
                bool hex = TryHex(text, out has);
                if (hex ? has == num : Fnv1(text) == num) continue;   // already stands for this number
                if (!hex && !p.Confirmed) continue;                    // not recognisably a copy
                try
                {
                    SetText(o, p.Text, "0x" + num.ToString("x8"));
                    SetNumber(o, p.Number, num);                       // in case the copy's setter changed it
                    Count(copies, o, p.Text);
                }
                catch (Exception) { }
            }
        }

        // A value and everything inside it: lists and nested structs. Never
        // follows a pointer, so it stays inside the object it starts from.
        public static void FixDeep(object o, Dictionary<string, int> copies, HashSet<object> seen, int depth)
        {
            if (o == null || depth > 40) return;
            Type t = o.GetType();
            if (IsPlain(t)) return;
            if (!t.IsValueType && !seen.Add(o)) return;
            IList list = o as IList;
            if (list != null)
            {
                for (int i = 0; i < list.Count; i++) FixDeep(list[i], copies, seen, depth + 1);
                return;
            }
            Fix(o, null, copies, null);
            PropertyInfo[] ps = U.Props(t);
            for (int i = 0; i < ps.Length; i++)
            {
                if (!ps[i].CanRead || IsPlain(ps[i].PropertyType)) continue;
                object v;
                try { v = ps[i].GetValue(o, null); } catch (Exception) { continue; }
                if (v != null && !IsPlain(v.GetType())) FixDeep(v, copies, seen, depth + 1);
            }
        }

        private static bool IsPlain(Type t)
        {
            return t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(CString) || t == typeof(decimal)
                || t == typeof(Guid) || t == typeof(PointerRef) || t == typeof(BoxedValueRef) || t == typeof(TypeRef)
                || t == typeof(FileRef) || t == typeof(ResourceRef) || t == typeof(AssetClassGuid);
        }

        public static string Tally(Dictionary<string, int> d)
        {
            return string.Join(", ", d.OrderBy(delegate(KeyValuePair<string, int> kv) { return kv.Key; })
                .Select(delegate(KeyValuePair<string, int> kv) { return kv.Key + " x" + kv.Value; }).ToArray());
        }
    }

    // ==================================================================
    internal class XObj
    {
        public string TypeName;
        public string Guid;          // as written in the XML
        public bool Placeholder;
        public int OrdinalInType;    // among placeholder objects of this type (root excluded)
        public bool IsRoot;
        public XElement Xml;
        public object Target;        // live or created object
        public bool Created;
    }

    // ==================================================================
    public class SyncImporter
    {
        public List<SyncMsg> Log = new List<SyncMsg>();
        public SyncOptions Opt = new SyncOptions();
        public bool DryRun = true;

        public int Adds, Removes, Replaces, Writes, Errors, Warns, TypeOnlyBoxes;
        public readonly SortedSet<string> MissingAssets = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

        private EbxAssetEntry entry;
        private EbxAsset asset;
        private object liveRoot;

        private readonly List<XObj> xobjs = new List<XObj>();
        private readonly Dictionary<string, XObj> xmlByGuid = new Dictionary<string, XObj>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, object> liveByGuid = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, object> liveByKey = new Dictionary<string, object>(StringComparer.Ordinal);
        private readonly HashSet<object> matchedLive = new HashSet<object>(new RefEq());

        // two-phase commit: nothing below is applied until the plan is clean
        private readonly List<object> toAdd = new List<object>();
        private readonly List<object> toRemove = new List<object>();      // extras
        private readonly List<object> toReplaceOut = new List<object>();  // type changed
        private readonly List<Action> writes = new List<Action>();
        private string adoptRootGuid;                                     // null = keep

        // v1.1: Frosty's hidden text copies of hash numbers
        private readonly Dictionary<string, int> copiesSet = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly Dictionary<string, int> numbersFromText = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly HashSet<Type> copyTypes = new HashSet<Type>();
        private static readonly string[] TypesKnownToKeepCopies = { "PropertyConnection", "LinkConnection", "KitLimitation" };

        private bool currentObjectIsNew;
        private object current;      // value being replaced (for "unchanged" checks)
        private static readonly object NoValue = new object();

        public bool Failed { get { return Errors > 0; } }

        private void L(string kind, string text)
        {
            SyncMsg m = new SyncMsg(); m.Kind = kind; m.Text = text; Log.Add(m);
            if (kind == "ERROR") Errors++;
            else if (kind == "WARN") Warns++;
        }

        // ------------------------------------------------------------------
        public bool Run(EbxAssetEntry e, string xmlPath)
        {
            entry = e;
            try { asset = App.AssetManager.GetEbx(entry); }
            catch (Exception ex) { L("ERROR", "could not load asset: " + ex.Message); return false; }
            if (asset == null) { L("ERROR", "could not load asset"); return false; }

            List<object> live = asset.Objects.ToList();
            if (live.Count == 0) { L("ERROR", "asset has no objects"); return false; }
            liveRoot = asset.RootObject;

            XDocument doc;
            try
            {
                string text = File.ReadAllText(xmlPath);
                text = text.TrimStart('\uFEFF');
                if (text.TrimStart().StartsWith("<?xml", StringComparison.Ordinal))
                {
                    int end = text.IndexOf("?>", StringComparison.Ordinal);
                    if (end >= 0) text = text.Substring(end + 2);
                }
                doc = XDocument.Parse("<root>" + text + "</root>", LoadOptions.PreserveWhitespace);
            }
            catch (Exception ex) { L("ERROR", "XML parse failed: " + ex.Message); return false; }

            ParseXml(doc);
            if (xobjs.Count == 0) { L("ERROR", "the XML holds no objects"); return false; }
            IndexLive(live);

            // ---- PLAN (touches nothing) --------------------------------
            MatchRoot();
            MatchRest();
            FindExtras(live);
            if (Failed) { L("INFO", "aborted during planning - the asset was NOT touched"); return false; }

            PlanWrites();
            if (TypeOnlyBoxes > 0)
                L("INFO", TypeOnlyBoxes + " DataField Value(s) written as a TypeRef to the class the ValueRef points at"
                          + " (the XML gives the type name only, e.g. <Value>TextureAsset </Value>)");
            if (MissingAssets.Count > 0)
                L("INFO", MissingAssets.Count + " referenced asset(s) are not in this project: "
                          + string.Join(", ", MissingAssets.ToArray()));
            if (Opt.SyncNameCopies) LogCopies();
            if (Failed) { L("INFO", "aborted during planning - the asset was NOT touched"); return false; }

            string plan = Adds + " add, " + Removes + " remove, " + Replaces + " replace, "
                        + Writes + " field write(s), " + Warns + " warning(s)";
            if (DryRun) { L("INFO", "DRY RUN - " + plan + ". Nothing was touched."); return true; }

            // ---- COMMIT -------------------------------------------------
            try
            {
                for (int i = 0; i < toReplaceOut.Count; i++) RemoveFully(toReplaceOut[i]);
                for (int i = 0; i < toAdd.Count; i++) asset.AddObject(toAdd[i], false);
                for (int i = 0; i < writes.Count; i++) writes[i]();

                if (Opt.SyncNameCopies)
                {
                    // second look, now that every write is in: fields written
                    // straight onto objects, and nested structs
                    Dictionary<string, int> late = new Dictionary<string, int>(StringComparer.Ordinal);
                    HashSet<object> seenCopies = new HashSet<object>(new RefEq());
                    for (int i = 0; i < xobjs.Count; i++)
                        if (xobjs[i].Target != null) NameCopies.FixDeep(xobjs[i].Target, late, seenCopies, 0);
                    if (late.Count > 0)
                        L("INFO", "after writing, more hidden text copies set to match their numbers: " + NameCopies.Tally(late));
                }

                if (adoptRootGuid != null)
                {
                    AssetClassGuid old = U.GetGuid(liveRoot);
                    U.SetGuid(liveRoot, new AssetClassGuid(new Guid(adoptRootGuid), old.InternalId));
                }

                for (int i = 0; i < toRemove.Count; i++) RemoveFully(toRemove[i]);

                int cleared = ScrubDanglingPointers();
                if (cleared > 0) L("WARN", cleared + " pointer(s) to removed objects were cleared to nullptr");

                // Update() keeps root objects and whatever they own, drops the
                // rest, and nulls connection pointers to what it dropped. Mark
                // every XML object that nothing owns as a root first, exactly
                // as the original file had it.
                int roots = MarkUnownedAsRoots();
                if (roots > 0) L("INFO", roots + " object(s) nothing owns kept as root objects");

                asset.Update();

                // Update() drops objects nothing points at. If the XML has an
                // object that nothing points at (a root object in the source),
                // put it back as a root.
                int restored = RestoreDropped();
                if (restored > 0) { L("INFO", restored + " unreferenced root object(s) kept as roots"); asset.Update(); }

                App.AssetManager.ModifyEbx(entry.Name, asset);
            }
            catch (Exception ex)
            {
                Exception inner = ex is TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
                L("ERROR", "commit failed: " + inner.GetType().Name + ": " + inner.Message);
                L("INFO", "COMMIT FAILED PART-WAY - close Frosty WITHOUT saving the project");
                return false;
            }

            L("INFO", "asset written and marked modified - " + plan);
            return true;
        }

        // ------------------------------------------------------------------
        private void ParseXml(XDocument doc)
        {
            Dictionary<string, int> ord = new Dictionary<string, int>(StringComparer.Ordinal);
            bool first = true;
            foreach (XElement el in doc.Root.Elements())
            {
                XAttribute ga = el.Attribute("Guid");
                XObj o = new XObj();
                o.TypeName = el.Name.LocalName;
                o.Guid = ga != null ? ga.Value.Trim() : "";
                o.Placeholder = U.IsPlaceholder(o.Guid);
                o.Xml = el;
                o.IsRoot = first;
                if (o.Placeholder && !first)
                {
                    int n; ord.TryGetValue(o.TypeName, out n);
                    o.OrdinalInType = n; ord[o.TypeName] = n + 1;
                }
                first = false;

                if (o.Guid.Length > 0)
                {
                    if (xmlByGuid.ContainsKey(o.Guid))
                        L("ERROR", "the XML lists guid " + o.Guid + " twice");
                    else xmlByGuid[o.Guid] = o;
                }
                xobjs.Add(o);
            }
            L("INFO", xobjs.Count + " object(s) in the XML, root " + (xobjs.Count > 0 ? xobjs[0].TypeName : "-"));
        }

        private void IndexLive(List<object> live)
        {
            Dictionary<string, int> ord = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < live.Count; i++)
            {
                object o = live[i];
                if (o == null) continue;
                AssetClassGuid g = U.GetGuid(o);
                if (g.IsExported) liveByGuid[g.ExportedGuid.ToString()] = o;
                if (ReferenceEquals(o, liveRoot)) continue;
                if (!g.IsExported)
                {
                    string tn = o.GetType().Name;
                    int n; ord.TryGetValue(tn, out n);
                    liveByKey[tn + "#" + n] = o; ord[tn] = n + 1;
                }
            }
            L("INFO", live.Count + " object(s) in the asset, root " + liveRoot.GetType().Name);
        }

        // ------------------------------------------------------------------
        private void MatchRoot()
        {
            XObj x = xobjs[0];
            if (!string.Equals(x.TypeName, liveRoot.GetType().Name, StringComparison.Ordinal))
            {
                L("ERROR", "root type differs - XML root is " + x.TypeName + ", this asset's root is "
                         + liveRoot.GetType().Name + ". Import into an asset of the same type.");
                return;
            }
            x.Target = liveRoot;
            matchedLive.Add(liveRoot);

            AssetClassGuid lg = U.GetGuid(liveRoot);
            if (!x.Placeholder && (!lg.IsExported
                || !string.Equals(lg.ExportedGuid.ToString(), x.Guid, StringComparison.OrdinalIgnoreCase)))
            {
                if (Opt.AdoptRootGuid)
                {
                    adoptRootGuid = x.Guid;
                    L("INFO", "root guid " + lg.ToString() + " will become the XML's " + x.Guid);
                }
                else
                {
                    L("INFO", "root guid differs (XML " + x.Guid + ", asset " + lg.ToString()
                            + ") - keeping the asset's; XML pointers to the XML root map to it");
                }
            }
        }

        private void MatchRest()
        {
            for (int i = 1; i < xobjs.Count; i++)
            {
                XObj x = xobjs[i];
                object live = null;
                if (!x.Placeholder) liveByGuid.TryGetValue(x.Guid, out live);
                else liveByKey.TryGetValue(x.TypeName + "#" + x.OrdinalInType, out live);

                if (live != null && ReferenceEquals(live, liveRoot))
                {
                    L("ERROR", x.TypeName + " " + x.Guid + " has the guid of this asset's root object");
                    continue;
                }

                if (live != null && string.Equals(live.GetType().Name, x.TypeName, StringComparison.Ordinal))
                {
                    x.Target = live;
                    matchedLive.Add(live);
                    continue;
                }

                if (live != null)
                {
                    // same real guid, different type
                    if (!Opt.ReplaceTypeChanged)
                    {
                        L("ERROR", "type changed at " + x.Guid + ": asset has " + live.GetType().Name
                                 + ", XML has " + x.TypeName + " (enable 'replace' to swap it)");
                        continue;
                    }
                    toReplaceOut.Add(live);
                    matchedLive.Add(live);
                    Replaces++;
                    L("REPLACE", live.GetType().Name + " -> " + x.TypeName + " " + x.Guid);
                }
                else if (!Opt.CreateMissing)
                {
                    L("ERROR", "missing in the asset: " + x.TypeName + " " + x.Guid + " (enable 'add')");
                    continue;
                }

                object made = Create(x.TypeName);
                if (made == null)
                {
                    L("ERROR", "cannot create " + x.TypeName + " - type not in this game's SDK");
                    continue;
                }
                try
                {
                    U.SetGuid(made, x.Placeholder
                        ? new AssetClassGuid(Guid.Empty, -1)
                        : new AssetClassGuid(new Guid(x.Guid), -1));
                }
                catch (Exception ex) { L("ERROR", "cannot set guid on " + x.TypeName + ": " + ex.Message); continue; }

                x.Target = made; x.Created = true;
                toAdd.Add(made);
                if (live == null)
                {
                    Adds++;
                    L("ADD", x.TypeName + " " + (x.Placeholder ? "(internal, XML slot " + x.Guid.Substring(Math.Max(0, x.Guid.Length - 4)) + ")" : x.Guid));
                }
            }
        }

        private void FindExtras(List<object> live)
        {
            for (int i = 0; i < live.Count; i++)
            {
                object o = live[i];
                if (o == null || matchedLive.Contains(o)) continue;
                if (Opt.RemoveExtra)
                {
                    toRemove.Add(o);
                    Removes++;
                    AssetClassGuid g = U.GetGuid(o);
                    L("REMOVE", U.Describe(o) + (g.IsExported ? "   (exported - other assets may point at this guid)" : ""));
                }
                else
                {
                    L("WARN", "kept, not in the XML: " + U.Describe(o)
                            + " (Frosty drops it on save if nothing points at it)");
                }
            }
        }

        private static object Create(string typeName)
        {
            try
            {
                Type t = TypeLibrary.GetType(typeName);
                if (t == null) return null;
                return Activator.CreateInstance(t);
            }
            catch (Exception) { return null; }
        }

        // ------------------------------------------------------------------
        private void PlanWrites()
        {
            for (int i = 0; i < xobjs.Count; i++)
            {
                XObj x = xobjs[i];
                if (x.Target == null) continue;
                currentObjectIsNew = x.Created;
                foreach (XElement f in x.Xml.Elements())
                {
                    string name = f.Name.LocalName;
                    if (name.StartsWith("__", StringComparison.Ordinal)) continue;
                    PropertyInfo p = U.Prop(x.Target.GetType(), name);
                    if (p == null)
                    {
                        L(x.Created ? "WARN" : "SKIP", x.TypeName + "." + name + " - no such field in this SDK");
                        continue;
                    }
                    if (x.IsRoot && Opt.KeepAssetName && name == "Name")
                    {
                        object cur = null;
                        try { cur = p.GetValue(x.Target, null); } catch (Exception) { }
                        string curS = cur == null ? "" : cur.ToString();
                        if (curS != f.Value)
                            L("INFO", "kept this asset's own Name '" + curS + "' (XML has '" + f.Value + "')");
                        continue;
                    }
                    try { SetProp(x.Target, p, f, x.TypeName + "." + name, true); }
                    catch (Exception ex) { L("ERROR", x.TypeName + "." + name + " - " + ex.Message); }
                }
            }
        }

        // deferred == true  : queue the write (live object, applied at commit)
        // deferred == false : apply now (a brand-new detached value being built)
        private void SetProp(object owner, PropertyInfo p, XElement f, string where, bool deferred)
        {
            Type pt = p.PropertyType;
            object cur = null;
            try { cur = p.GetValue(owner, null); } catch (Exception) { }

            // ---- arrays ------------------------------------------------
            if (cur == null && typeof(IList).IsAssignableFrom(pt) && f.Elements("member").Any())
            {
                // a null list (never seen in generated SDK types, which
                // initialise every list) - attach a new one first
                object made = Blank(pt);
                if (made != null && p.CanWrite)
                {
                    Queue(delegate { p.SetValue(owner, made, null); }, deferred);
                    cur = made;
                }
            }
            IList list = cur as IList;
            if (list != null)
            {
                Type et = ElementType(pt);
                if (et == null) { L("SKIP", where + " - unknown element type"); return; }
                List<XElement> members = f.Elements("member").ToList();
                List<object> built = new List<object>(members.Count);
                for (int i = 0; i < members.Count; i++)
                {
                    current = (i < list.Count) ? list[i] : null;
                    object v;
                    if (!IsLeaf(et) && members[i].HasElements)
                    {
                        // Build the element on a COPY of the matching existing
                        // element, so any field the XML cannot express (or that
                        // reads as "unchanged") keeps its current value.
                        object template = PickTemplate(list, i, et, members[i]);
                        v = ReadStruct(et, members[i], where + "[" + i + "]", template);
                    }
                    else v = ReadValue(et, members[i], where + "[" + i + "]");
                    if (v == NoValue) v = (i < list.Count) ? list[i] : Blank(et);
                    built.Add(v);
                }
                bool same = built.Count == list.Count;
                for (int i = 0; same && i < built.Count; i++)
                    same = ReferenceEquals(built[i], list[i]) || (list[i] != null && LeafEquals(list[i], built[i]));
                if (same) return;                                   // unchanged

                IList target = list;
                Action write = delegate
                {
                    while (target.Count > built.Count) target.RemoveAt(target.Count - 1);
                    while (target.Count < built.Count) target.Add(Blank(et));
                    for (int i = 0; i < built.Count; i++) target[i] = built[i];
                };
                Queue(write, deferred);
                return;
            }

            // ---- nested struct (generated structs are classes) ----------
            if (!IsLeaf(pt) && f.HasElements)
            {
                object inst = cur;
                bool fresh = false;
                if (inst == null) { inst = Blank(pt); fresh = true; }
                if (inst == null) { L("SKIP", where + " - cannot construct " + pt.Name); return; }
                XElement body = Unwrap(f, inst.GetType());
                foreach (XElement sub in body.Elements())
                {
                    PropertyInfo sp = U.Prop(inst.GetType(), sub.Name.LocalName);
                    if (sp == null) { L(currentObjectIsNew ? "WARN" : "SKIP", where + "." + sub.Name.LocalName + " - no such field"); continue; }
                    SetProp(inst, sp, sub, where + "." + sub.Name.LocalName, deferred && !fresh);
                }
                if ((fresh || pt.IsValueType) && p.CanWrite)
                {
                    object boxed = inst;
                    Queue(delegate { p.SetValue(owner, boxed, null); }, deferred);
                }
                return;
            }

            // ---- leaf ---------------------------------------------------
            current = cur;
            object val = ReadValue(pt, f, where);
            if (val == NoValue) return;
            if (cur != null && LeafEquals(cur, val)) return;     // unchanged
            if (!p.CanWrite) { L("SKIP", where + " - read only"); return; }
            object v2 = val;
            Queue(delegate { p.SetValue(owner, v2, null); }, deferred);
        }

        private static bool LeafEquals(object a, object b)
        {
            if (a == null || b == null) return false;
            if (a.GetType() != b.GetType()) return false;
            if (a is PointerRef)
            {
                PointerRef x = (PointerRef)a, y = (PointerRef)b;
                if (x.Type != y.Type) return false;
                if (x.Type == PointerRefType.Internal) return ReferenceEquals(x.Internal, y.Internal);
                if (x.Type == PointerRefType.External)
                    return x.External.FileGuid == y.External.FileGuid && x.External.ClassGuid == y.External.ClassGuid;
                return true;
            }
            if (a is BoxedValueRef || a is TypeRef) return ReferenceEquals(a, b);
            if (IsLeaf(a.GetType())) return a.Equals(b);
            return false;   // structs: generated Equals compares by value, but be conservative
        }

        private void Queue(Action a, bool deferred)
        {
            if (deferred) { writes.Add(a); Writes++; }
            else a();
        }

        // <Size><Vec2>..</Vec2></Size>  ->  <Vec2>  when Vec2 is a type wrapper
        private static XElement Unwrap(XElement f, Type t)
        {
            List<XElement> kids = f.Elements().ToList();
            if (kids.Count != 1) return f;
            XElement only = kids[0];
            if (U.Prop(t, only.Name.LocalName) != null) return f;   // a real field
            if (!only.HasElements) return f;
            return only;
        }

        // ------------------------------------------------------------------
        private static readonly string[] KeyFields = { "Id", "NameHash", "Name", "Key", "Hash" };

        private object PickTemplate(IList list, int index, Type et, XElement member)
        {
            XElement body = Unwrap(member, et);
            for (int k = 0; k < KeyFields.Length; k++)
            {
                PropertyInfo kp = U.Prop(et, KeyFields[k]);
                XElement kx = body.Element(KeyFields[k]);
                if (kp == null || kx == null || kx.HasElements) continue;
                string want = kx.Value.Trim();
                object wantV = ReadScalar(kp.PropertyType, want);
                for (int i = 0; i < list.Count; i++)
                {
                    object e = list[i];
                    if (e == null || e.GetType() != et) continue;
                    object have;
                    try { have = kp.GetValue(e, null); } catch (Exception) { continue; }
                    if (have == null) continue;
                    if (wantV != null ? wantV.Equals(have) : string.Equals(have.ToString(), want, StringComparison.Ordinal))
                        return e;
                }
                return null;   // keyed, and no existing element has this key: a new element
            }
            if (index < list.Count && list[index] != null && list[index].GetType() == et) return list[index];
            return null;
        }

        private object ReadStruct(Type t, XElement f, string where, object template)
        {
            object inst = template != null ? DeepClone(template) : Blank(t);
            if (inst == null) { L("SKIP", where + " - cannot construct " + t.Name); return NoValue; }
            XElement body = Unwrap(f, inst.GetType());
            List<XElement> subs = body.Elements().ToList();
            if (Opt.SyncNameCopies) subs = NameCopies.TextFirst(inst.GetType(), subs);
            foreach (XElement sub in subs)
            {
                PropertyInfo sp = U.Prop(inst.GetType(), sub.Name.LocalName);
                if (sp == null) continue;
                try { SetProp(inst, sp, sub, where + "." + sub.Name.LocalName, false); }
                catch (Exception ex) { L("ERROR", where + " - " + ex.Message); }
            }
            // v1.1: the item was built on a copy of the old one, so its hidden
            // text copies may still describe the old numbers - bring them in line
            if (Opt.SyncNameCopies) SyncCopies(inst, subs);
            return inst;
        }

        private void SyncCopies(object inst, List<XElement> subs)
        {
            copyTypes.Add(inst.GetType());
            HashSet<string> named = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < subs.Count; i++) named.Add(subs[i].Name.LocalName);
            NameCopies.Fix(inst, named, copiesSet, numbersFromText);
            NameCopies.FixDeep(inst, copiesSet, new HashSet<object>(new RefEq()), 0);   // nested structs
        }

        private void LogCopies()
        {
            foreach (Type t in copyTypes.OrderBy(delegate(Type x) { return x.Name; }))
            {
                NameCopyPair[] ps = NameCopies.For(t);
                if (ps.Length > 0)
                {
                    List<string> parts = new List<string>();
                    for (int i = 0; i < ps.Length; i++) parts.Add(ps[i].Text.Name + " = " + ps[i].Number.Name);
                    L("INFO", t.Name + " keeps hidden text copies: " + string.Join(", ", parts.ToArray()));
                }
                else if (TypesKnownToKeepCopies.Contains(t.Name))
                {
                    L("WARN", t.Name + ": no hidden text copy recognised next to its numbers - the numbers are written,"
                            + " but check them after a save + reopen");
                }
            }
            if (copiesSet.Count > 0)
                L("INFO", "hidden text copies set to match their numbers (so the numbers survive save + reopen): "
                          + NameCopies.Tally(copiesSet));
            if (numbersFromText.Count > 0)
                L("INFO", "numbers taken from a text copy the XML gave without its number: "
                          + NameCopies.Tally(numbersFromText));
        }

        // Copy of a struct value (generated structs are classes). Leaves,
        // PointerRefs and immutable refs are shared; nested structs and lists
        // are copied so building on the copy never touches the live asset.
        private static object DeepClone(object o)
        {
            if (o == null) return null;
            Type t = o.GetType();
            if (t.IsValueType || t == typeof(string) || t == typeof(BoxedValueRef) || t == typeof(TypeRef)) return o;
            IList src = o as IList;
            if (src != null)
            {
                IList dst = (IList)Activator.CreateInstance(t);
                for (int i = 0; i < src.Count; i++) dst.Add(DeepClone(src[i]));
                return dst;
            }
            object copy;
            try { copy = Activator.CreateInstance(t); } catch (Exception) { return o; }
            foreach (PropertyInfo p in U.Props(t))
            {
                if (!p.CanRead || !p.CanWrite) continue;
                try { p.SetValue(copy, DeepClone(p.GetValue(o, null)), null); } catch (Exception) { }
            }
            return copy;
        }

        private object ReadValue(Type t, XElement f, string where)
        {
            if (!IsLeaf(t) && f.HasElements && !typeof(IList).IsAssignableFrom(t))
            {
                object inst = Blank(t);
                if (inst == null) { L("SKIP", where + " - cannot construct " + t.Name); return NoValue; }
                XElement body = Unwrap(f, inst.GetType());
                foreach (XElement sub in body.Elements())
                {
                    PropertyInfo sp = U.Prop(inst.GetType(), sub.Name.LocalName);
                    if (sp == null) continue;
                    try { SetProp(inst, sp, sub, where + "." + sub.Name.LocalName, false); }
                    catch (Exception ex) { L("ERROR", where + " - " + ex.Message); }
                }
                return inst;
            }

            if (f.HasElements && IsLeaf(t))
            {
                L(currentObjectIsNew ? "ERROR" : "SKIP", where + " - expected a value, found child elements");
                return NoValue;
            }

            string raw = f.Value;
            string s = raw.Trim();

            if (t == typeof(PointerRef)) return ReadPointer(s, where);
            if (t == typeof(string)) return raw;
            if (t == typeof(CString)) return new CString(raw);
            if (t == typeof(BoxedValueRef)) return ReadBoxed(s, where);
            if (t == typeof(TypeRef))
            {
                TypeRef tr = ReadTypeRef(s);
                TypeRef ct = current as TypeRef;
                if (ct != null && string.Equals(ct.Name ?? "", tr.Name ?? "", StringComparison.OrdinalIgnoreCase))
                    return NoValue;   // unchanged - keep the original (guid-backed) TypeRef
                return tr;
            }
            if (t == typeof(FileRef)) return new FileRef(Unquote(StripPrefix(s, "FileRef")));
            if (t == typeof(ResourceRef))
            {
                ulong r;
                if (ParseHex(s, out r)) return new ResourceRef(r);
                return Bad(where, "bad ResourceRef: " + s);
            }
            object leaf = ReadScalar(t, s);
            if (leaf != null) return leaf;
            if (IsScalar(t)) return Bad(where, "bad " + t.Name + " value: " + s);

            L(currentObjectIsNew ? "ERROR" : "SKIP", where + " - unsupported type " + t.Name);
            return NoValue;
        }

        private object Bad(string where, string msg)
        {
            L("ERROR", where + " - " + msg);
            return NoValue;
        }

        private object ReadPointer(string s, string where)
        {
            string kind, path, guid;
            if (!U.ParsePointer(s, out kind, out path, out guid))
                return Bad(where, "unreadable pointer: " + s);
            if (kind == "null") return new PointerRef();
            if (kind == "badref") return Bad(where, "the XML itself has a broken reference: " + s);

            if (kind == "ebx")
            {
                Guid cls;
                if (!Guid.TryParse(guid, out cls)) return Bad(where, "bad ebx guid: " + guid);

                EbxAssetEntry ext = null;
                if (path.Length > 0)
                {
                    try { ext = App.AssetManager.GetEbxEntry(path); } catch (Exception) { }
                }
                if (ext == null)
                {
                    MissingAssets.Add(path.Length > 0 ? path : guid);
                    if (Opt.AllowMissingExternal)
                    {
                        L("WARN", where + " - '" + path + "' is not in this project, written as nullptr");
                        return new PointerRef();
                    }
                    if (currentObjectIsNew)
                        return Bad(where, "'" + path + "' is not in this project (add or rename that asset first)");
                    L("SKIP", where + " - '" + path + "' is not in this project, left unchanged");
                    return NoValue;
                }

                if (current is PointerRef)
                {
                    PointerRef c = (PointerRef)current;
                    if (c.Type == PointerRefType.External && c.External.ClassGuid == cls && c.External.FileGuid == ext.Guid)
                        return NoValue;
                }
                EbxImportReference imp = new EbxImportReference();
                imp.FileGuid = ext.Guid;
                imp.ClassGuid = cls;
                return new PointerRef(imp);
            }

            object tgt = Resolve(guid);
            if (tgt == null) return Bad(where, "pointer target " + s + " is not in the XML or the asset");
            return new PointerRef(tgt);
        }

        private object Resolve(string guid)
        {
            XObj x;
            if (xmlByGuid.TryGetValue(guid, out x)) return x.Target;
            // not in the XML: allow a live exported object the plan keeps
            object o;
            if (liveByGuid.TryGetValue(guid, out o) && !toRemove.Contains(o) && !toReplaceOut.Contains(o)) return o;
            return null;
        }

        // ---- BoxedValueRef ------------------------------------------------
        //   CString "text"   Int32 4   Float32 7.5   Boolean True
        //   TeamId Team2     LinearTransform ((1,0,0),(0,1,0),(0,0,1),(0,0,0))
        //   (empty) = no value
        private object ReadBoxed(string s, string where)
        {
            if (s.Length == 0 || s == "(null)" || s == "nullptr" || s.StartsWith("BoxedValueRef '(null)'", StringComparison.Ordinal))
                return new BoxedValueRef();

            if (s.StartsWith("BoxedValueRef '", StringComparison.Ordinal))
            {
                // Frosty's stock exporter writes the type only, never the value
                if (current is BoxedValueRef && ((BoxedValueRef)current).Value != null) return NoValue;
                if (currentObjectIsNew) return Bad(where, "boxed value has no data in the XML (" + s + ")");
                return NoValue;
            }

            int sp = s.IndexOf(' ');
            string kind = sp < 0 ? s : s.Substring(0, sp);
            string rest = sp < 0 ? "" : s.Substring(sp + 1).Trim();

            object val = null;
            EbxFieldType ft;
            switch (kind)
            {
                case "CString": val = new CString(Unquote(rest)); ft = EbxFieldType.CString; break;
                case "String": val = Unquote(rest); ft = EbxFieldType.String; break;
                case "Boolean": val = ReadScalar(typeof(bool), rest); ft = EbxFieldType.Boolean; break;
                case "Int8": val = ReadScalar(typeof(sbyte), rest); ft = EbxFieldType.Int8; break;
                case "UInt8": val = ReadScalar(typeof(byte), rest); ft = EbxFieldType.UInt8; break;
                case "Int16": val = ReadScalar(typeof(short), rest); ft = EbxFieldType.Int16; break;
                case "UInt16": val = ReadScalar(typeof(ushort), rest); ft = EbxFieldType.UInt16; break;
                case "Int32": val = ReadScalar(typeof(int), rest); ft = EbxFieldType.Int32; break;
                case "UInt32": val = ReadScalar(typeof(uint), rest); ft = EbxFieldType.UInt32; break;
                case "Int64": val = ReadScalar(typeof(long), rest); ft = EbxFieldType.Int64; break;
                case "UInt64": val = ReadScalar(typeof(ulong), rest); ft = EbxFieldType.UInt64; break;
                case "Float32": val = ReadScalar(typeof(float), rest); ft = EbxFieldType.Float32; break;
                case "Float64": val = ReadScalar(typeof(double), rest); ft = EbxFieldType.Float64; break;
                case "Guid": val = ReadScalar(typeof(Guid), rest); ft = EbxFieldType.Guid; break;
                case "TypeRef": val = ReadTypeRef(rest); ft = EbxFieldType.TypeRef; break;
                case "FileRef": val = new FileRef(Unquote(rest)); ft = EbxFieldType.FileRef; break;
                default:
                    {
                        Type et = null;
                        try { et = TypeLibrary.GetType(kind); } catch (Exception) { }

                        // "TextureAsset " - a type name and no data. In the IAO
                        // exports this appears on exactly the DataFields whose
                        // ValueRef points at an asset, naming that asset's class:
                        // the box holds a TypeRef to the field's type.
                        if (rest.Length == 0 && (et == null || !et.IsEnum))
                        {
                            BoxedValueRef cb = current as BoxedValueRef;
                            TypeRef ctr = cb != null ? cb.Value as TypeRef : null;
                            if (ctr != null && string.Equals(ctr.Name ?? "", kind, StringComparison.OrdinalIgnoreCase))
                                return NoValue;   // unchanged
                            TypeOnlyBoxes++;
                            return new BoxedValueRef(ReadTypeRef(kind), EbxFieldType.TypeRef);
                        }

                        if (et == null) return Bad(where, "boxed value of unknown type '" + kind + "'");
                        if (et.IsEnum)
                        {
                            try { val = Enum.Parse(et, rest, true); }
                            catch (Exception) { return Bad(where, "bad " + kind + " value: " + rest); }
                            ft = EbxFieldType.Enum;
                        }
                        else
                        {
                            string err;
                            val = ReadTuple(et, rest, out err);
                            if (val == null) return Bad(where, "cannot read boxed " + kind + " '" + rest + "': " + err);
                            ft = EbxFieldType.Struct;
                        }
                        break;
                    }
            }
            if (val == null) return Bad(where, "bad boxed " + kind + " value: " + rest);

            BoxedValueRef c = current as BoxedValueRef;
            if (c != null && c.Value != null && c.Type == ft && c.Value.GetType() == val.GetType())
            {
                if (c.Value.Equals(val)) return NoValue;
                TypeRef a = c.Value as TypeRef, b = val as TypeRef;
                if (a != null && b != null && string.Equals(a.Name ?? "", b.Name ?? "", StringComparison.OrdinalIgnoreCase))
                    return NoValue;
            }
            return new BoxedValueRef(val, ft);
        }

        // "((1,0,0),(0,1,0),(0,0,1),(0.125,0,0))" -> struct, fields in declaration order
        private object ReadTuple(Type t, string text, out string err)
        {
            err = null;
            int pos = 0;
            object tree = ParseTuple(text, ref pos);
            if (tree == null) { err = "not a ( , ) tuple"; return null; }
            return BuildFromTuple(t, tree, out err);
        }

        private static object ParseTuple(string s, ref int pos)
        {
            while (pos < s.Length && char.IsWhiteSpace(s[pos])) pos++;
            if (pos >= s.Length) return null;
            if (s[pos] != '(')
            {
                int start = pos;
                while (pos < s.Length && s[pos] != ',' && s[pos] != ')') pos++;
                return s.Substring(start, pos - start).Trim();
            }
            pos++;
            List<object> items = new List<object>();
            while (true)
            {
                object item = ParseTuple(s, ref pos);
                if (item == null) return null;
                items.Add(item);
                while (pos < s.Length && char.IsWhiteSpace(s[pos])) pos++;
                if (pos >= s.Length) return null;
                if (s[pos] == ',') { pos++; continue; }
                if (s[pos] == ')') { pos++; return items; }
                return null;
            }
        }

        private object BuildFromTuple(Type t, object node, out string err)
        {
            err = null;
            string leaf = node as string;
            if (leaf != null)
            {
                object v = ReadScalar(t, leaf);
                if (v == null) err = "bad " + t.Name + " '" + leaf + "'";
                return v;
            }
            List<object> items = (List<object>)node;
            object inst = Blank(t);
            if (inst == null) { err = "cannot construct " + t.Name; return null; }
            PropertyInfo[] ps = U.Props(t).Where(delegate(PropertyInfo p)
            {
                return p.CanWrite && !U.HasAttr(p, "IsHiddenAttribute") && !U.HasAttr(p, "IsTransientAttribute");
            }).OrderBy(delegate(PropertyInfo p) { return p.MetadataToken; }).ToArray();
            if (ps.Length != items.Count)
            {
                err = t.Name + " has " + ps.Length + " field(s), the text has " + items.Count;
                return null;
            }
            for (int i = 0; i < ps.Length; i++)
            {
                object v = BuildFromTuple(ps[i].PropertyType, items[i], out err);
                if (v == null) return null;
                ps[i].SetValue(inst, v, null);
            }
            return inst;
        }

        // A TypeRef is stored by the type's guid in this game. Build it the
        // same way the reader does, so it saves back as the guid.
        private static TypeRef ReadTypeRef(string s)
        {
            s = Unquote(StripPrefix(s, "TypeRef"));
            if (s.Length == 0 || s == "(null)") return new TypeRef();
            Guid g;
            if (Guid.TryParse(s, out g)) return new TypeRef(g);
            Guid tg = Guid.Empty;
            try { tg = TypeLibrary.Reflection.LookupGuid(s); } catch (Exception) { }
            if (tg != Guid.Empty) return new TypeRef(tg);
            return new TypeRef(s);
        }

        private static string StripPrefix(string s, string prefix)
        {
            if (s.StartsWith(prefix + " ", StringComparison.Ordinal)) return s.Substring(prefix.Length + 1).Trim();
            return s;
        }

        private static string Unquote(string s)
        {
            s = s.Trim();
            if (s.Length >= 2 && ((s[0] == '"' && s[s.Length - 1] == '"') || (s[0] == '\'' && s[s.Length - 1] == '\'')))
                return s.Substring(1, s.Length - 2);
            return s;
        }

        // ---- scalars -------------------------------------------------------
        // Frosty writes byte as X2, ushort as X4, ulong as X16 (bare hex), and
        // int/uint as 0x%08x when no string matches the hash, otherwise
        // "name [XXXXXXXX]". Everything else is decimal.
        private static object ReadScalar(Type t, string s)
        {
            try
            {
                if (t == typeof(bool))
                {
                    if (string.Equals(s, "True", StringComparison.OrdinalIgnoreCase)) return true;
                    if (string.Equals(s, "False", StringComparison.OrdinalIgnoreCase)) return false;
                    return null;
                }
                if (t == typeof(Guid)) { Guid g; return Guid.TryParse(s, out g) ? (object)g : null; }
                if (t.IsEnum)
                {
                    try { return Enum.Parse(t, s, true); } catch (Exception) { return null; }
                }
                if (t == typeof(float) || t == typeof(double))
                {
                    double d;
                    string v = s.Replace("\u221E", "Infinity");
                    if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out d)
                        && !double.TryParse(v.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out d))
                        return null;
                    if (t == typeof(float)) return (float)d;
                    return d;
                }
                if (!IsInteger(t)) return null;

                // "Name [0000ABCD]"
                if (s.EndsWith("]", StringComparison.Ordinal))
                {
                    int lb = s.LastIndexOf('[');
                    if (lb > 0) s = "0x" + s.Substring(lb + 1, s.Length - lb - 2).Trim();
                }

                ulong u;
                bool neg = false;
                if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || s.StartsWith("-0x", StringComparison.OrdinalIgnoreCase))
                {
                    neg = s[0] == '-';
                    if (!ulong.TryParse(s.Substring(neg ? 3 : 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out u)) return null;
                }
                else
                {
                    int width = t == typeof(byte) ? 2 : t == typeof(ushort) ? 4 : t == typeof(ulong) ? 16 : 0;
                    if (width > 0 && s.Length == width && IsAllHex(s))
                    {
                        if (!ulong.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out u)) return null;
                    }
                    else
                    {
                        long l;
                        if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out l)) u = unchecked((ulong)l);
                        else if (!ulong.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out u)) return null;
                    }
                }
                if (neg) u = unchecked((ulong)(-(long)u));
                unchecked
                {
                    if (t == typeof(byte)) return (byte)u;
                    if (t == typeof(sbyte)) return (sbyte)u;
                    if (t == typeof(short)) return (short)u;
                    if (t == typeof(ushort)) return (ushort)u;
                    if (t == typeof(int)) return (int)u;
                    if (t == typeof(uint)) return (uint)u;
                    if (t == typeof(long)) return (long)u;
                    if (t == typeof(ulong)) return u;
                }
            }
            catch (Exception) { }
            return null;
        }

        private static bool IsInteger(Type t)
        {
            return t == typeof(byte) || t == typeof(sbyte) || t == typeof(short) || t == typeof(ushort)
                || t == typeof(int) || t == typeof(uint) || t == typeof(long) || t == typeof(ulong);
        }

        private static bool IsScalar(Type t)
        {
            return IsInteger(t) || t == typeof(float) || t == typeof(double) || t == typeof(bool)
                || t == typeof(Guid) || t.IsEnum;
        }

        private static bool ParseHex(string s, out ulong u)
        {
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s.Substring(2);
            return ulong.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out u);
        }

        private static bool IsAllHex(string s)
        {
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))) return false;
            }
            return s.Length > 0;
        }

        private static bool IsLeaf(Type t)
        {
            return t == typeof(string) || t == typeof(CString) || t == typeof(Guid) || t == typeof(PointerRef)
                || t == typeof(BoxedValueRef) || t == typeof(TypeRef) || t == typeof(FileRef)
                || t == typeof(ResourceRef) || t.IsEnum || t.IsPrimitive || t == typeof(decimal);
        }

        private static Type ElementType(Type listType)
        {
            if (listType.IsGenericType)
            {
                Type[] a = listType.GetGenericArguments();
                if (a.Length == 1) return a[0];
            }
            if (listType.IsArray) return listType.GetElementType();
            return null;
        }

        private static object Blank(Type t)
        {
            if (t == typeof(string)) return "";
            if (t == typeof(CString)) return new CString("");
            if (t == typeof(BoxedValueRef)) return new BoxedValueRef();
            if (t == typeof(TypeRef)) return new TypeRef();
            try { return Activator.CreateInstance(t); }
            catch (Exception) { return null; }
        }

        // ------------------------------------------------------------------
        // commit helpers
        // ------------------------------------------------------------------

        // EbxAsset.RemoveObject only decrements a reference count, so an object
        // that something still counts is not removed. Remove it outright.
        private void RemoveFully(object o)
        {
            FieldInfo fo = typeof(EbxAsset).GetField("objects", BindingFlags.NonPublic | BindingFlags.Instance);
            FieldInfo fr = typeof(EbxAsset).GetField("refCounts", BindingFlags.NonPublic | BindingFlags.Instance);
            if (fo != null && fr != null)
            {
                List<object> objs = (List<object>)fo.GetValue(asset);
                List<int> refs = (List<int>)fr.GetValue(asset);
                for (int i = objs.Count - 1; i >= 0; i--)
                {
                    if (!ReferenceEquals(objs[i], o)) continue;
                    if (i == 0) throw new InvalidOperationException("refusing to remove the root object");
                    objs.RemoveAt(i);
                    if (i < refs.Count) refs.RemoveAt(i);
                }
                return;
            }
            for (int n = 0; n < 16 && asset.Objects.Contains(o, new RefEq()); n++) asset.RemoveObject(o);
        }

        // Objects reachable from a root through OWNING pointers survive
        // Update(); pointers marked [IsReference] (connection Source/Target)
        // do not own. Anything the XML lists that is not reachable becomes a
        // root (refCount 0), which is what a freshly read file has for it.
        private int MarkUnownedAsRoots()
        {
            FieldInfo fo = typeof(EbxAsset).GetField("objects", BindingFlags.NonPublic | BindingFlags.Instance);
            FieldInfo fr = typeof(EbxAsset).GetField("refCounts", BindingFlags.NonPublic | BindingFlags.Instance);
            if (fo == null || fr == null) return 0;
            List<object> objs = (List<object>)fo.GetValue(asset);
            List<int> refs = (List<int>)fr.GetValue(asset);

            HashSet<object> present = new HashSet<object>(objs, new RefEq());
            HashSet<object> reached = new HashSet<object>(new RefEq());
            Queue<object> work = new Queue<object>();
            for (int i = 0; i < objs.Count; i++)
                if (i == 0 || (i < refs.Count && refs[i] == 0)) { reached.Add(objs[i]); work.Enqueue(objs[i]); }

            HashSet<object> seenValues = new HashSet<object>(new RefEq());
            while (work.Count > 0) Own(work.Dequeue(), present, reached, work, seenValues, 0);

            int n = 0;
            for (int x = 0; x < xobjs.Count; x++)
            {
                object o = xobjs[x].Target;
                if (o == null || reached.Contains(o)) continue;
                for (int i = 0; i < objs.Count; i++)
                    if (ReferenceEquals(objs[i], o)) { refs[i] = 0; n++; break; }
            }
            return n;
        }

        private void Own(object o, HashSet<object> present, HashSet<object> reached, Queue<object> work, HashSet<object> seen, int depth)
        {
            if (o == null || depth > 32 || !seen.Add(o)) return;
            foreach (PropertyInfo p in U.Props(o.GetType()))
            {
                Type pt = p.PropertyType;
                if (pt.IsPrimitive || pt.IsEnum || pt == typeof(string) || pt == typeof(CString) || pt == typeof(Guid)
                    || pt == typeof(TypeRef) || pt == typeof(FileRef) || pt == typeof(ResourceRef)
                    || pt == typeof(AssetClassGuid) || pt == typeof(decimal)) continue;
                bool isRef = U.HasAttr(p, "IsReferenceAttribute");
                object v;
                try { v = p.GetValue(o, null); } catch (Exception) { continue; }
                if (v == null) continue;
                if (pt == typeof(PointerRef))
                {
                    PointerRef pr = (PointerRef)v;
                    if (!isRef && pr.Type == PointerRefType.Internal && present.Contains(pr.Internal) && reached.Add(pr.Internal))
                        work.Enqueue(pr.Internal);
                    continue;
                }
                if (pt == typeof(BoxedValueRef))
                {
                    BoxedValueRef b = (BoxedValueRef)v;
                    if (b.Value != null && !b.Value.GetType().IsPrimitive) Own(b.Value, present, reached, work, seen, depth + 1);
                    continue;
                }
                IList list = v as IList;
                if (list != null)
                {
                    Type et = ElementType(pt);
                    if (et == typeof(PointerRef))
                    {
                        if (isRef) continue;
                        for (int i = 0; i < list.Count; i++)
                        {
                            PointerRef pr = (PointerRef)list[i];
                            if (pr.Type == PointerRefType.Internal && present.Contains(pr.Internal) && reached.Add(pr.Internal))
                                work.Enqueue(pr.Internal);
                        }
                    }
                    else if (et != null && !IsLeaf(et))
                        for (int i = 0; i < list.Count; i++) Own(list[i], present, reached, work, seen, depth + 1);
                    continue;
                }
                if (present.Contains(v)) continue;
                Own(v, present, reached, work, seen, depth + 1);
            }
        }

        // the live/created object each XML object became, in XML order
        public List<object> TargetsInXmlOrder()
        {
            List<object> r = new List<object>(xobjs.Count);
            for (int i = 0; i < xobjs.Count; i++) r.Add(xobjs[i].Target);
            return r;
        }

        private int RestoreDropped()
        {
            HashSet<object> present = new HashSet<object>(asset.Objects, new RefEq());
            FieldInfo fr = typeof(EbxAsset).GetField("refCounts", BindingFlags.NonPublic | BindingFlags.Instance);
            int n = 0;
            for (int i = 0; i < xobjs.Count; i++)
            {
                object o = xobjs[i].Target;
                if (o == null || present.Contains(o)) continue;
                asset.AddObject(o, false);
                if (fr != null)
                {
                    List<int> refs = (List<int>)fr.GetValue(asset);
                    refs[refs.Count - 1] = 0;   // 0 = root: Update() keeps it
                }
                n++;
            }
            return n;
        }

        // Any internal pointer whose target is no longer in the asset would
        // make asset.Update() throw. Clear them first.
        private int ScrubDanglingPointers()
        {
            HashSet<object> present = new HashSet<object>(asset.Objects, new RefEq());
            HashSet<object> seen = new HashSet<object>(new RefEq());
            int cleared = 0;
            foreach (object o in present.ToList()) cleared += Scrub(o, present, seen, 0);
            return cleared;
        }

        private int Scrub(object o, HashSet<object> present, HashSet<object> seen, int depth)
        {
            if (o == null || depth > 32 || !seen.Add(o)) return 0;
            int cleared = 0;
            foreach (PropertyInfo p in U.Props(o.GetType()))
            {
                Type pt = p.PropertyType;
                if (pt.IsPrimitive || pt.IsEnum || pt == typeof(string) || pt == typeof(CString) || pt == typeof(Guid)
                    || pt == typeof(TypeRef) || pt == typeof(FileRef) || pt == typeof(ResourceRef)
                    || pt == typeof(AssetClassGuid) || pt == typeof(decimal)) continue;
                object v;
                try { v = p.GetValue(o, null); } catch (Exception) { continue; }
                if (v == null) continue;

                if (pt == typeof(PointerRef))
                {
                    PointerRef pr = (PointerRef)v;
                    if (pr.Type == PointerRefType.Internal && !present.Contains(pr.Internal) && p.CanWrite)
                    { p.SetValue(o, new PointerRef(), null); cleared++; }
                    continue;
                }
                if (pt == typeof(BoxedValueRef))
                {
                    BoxedValueRef b = (BoxedValueRef)v;
                    if (b.Value != null && !b.Value.GetType().IsPrimitive) cleared += Scrub(b.Value, present, seen, depth + 1);
                    continue;
                }
                IList list = v as IList;
                if (list != null)
                {
                    Type et = ElementType(pt);
                    if (et == typeof(PointerRef))
                    {
                        for (int i = 0; i < list.Count; i++)
                        {
                            PointerRef pr = (PointerRef)list[i];
                            if (pr.Type == PointerRefType.Internal && !present.Contains(pr.Internal))
                            { list[i] = new PointerRef(); cleared++; }
                        }
                    }
                    else if (et != null && !IsLeaf(et))
                    {
                        for (int i = 0; i < list.Count; i++) cleared += Scrub(list[i], present, seen, depth + 1);
                    }
                    continue;
                }
                if (present.Contains(v)) continue;   // never walk into another object through a non-pointer
                if (!pt.IsValueType || !pt.IsPrimitive) cleared += Scrub(v, present, seen, depth + 1);
            }
            return cleared;
        }
    }

    // ==================================================================
    // UI
    // ==================================================================
    internal static class Theme
    {
        public static readonly Brush Bg = new SolidColorBrush(Color.FromRgb(0x2D, 0x2D, 0x2D));
        public static readonly Brush Fld = new SolidColorBrush(Color.FromRgb(0x25, 0x25, 0x25));
        public static readonly Brush Fg = new SolidColorBrush(Color.FromRgb(0xDC, 0xDC, 0xDC));
        public static readonly Brush Dim = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A));
    }

    public class OptionsWindow : Window
    {
        public SyncOptions Result;
        private readonly CheckBox cAdd, cRemove, cReplace, cAdopt, cName, cMissing, cCopies;

        public OptionsWindow(EbxAssetEntry e, string xmlPath)
        {
            Title = "Import XML (sync objects)"; Width = 620; SizeToContent = SizeToContent.Height;
            Background = Theme.Bg; ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            try { Owner = Application.Current.MainWindow; } catch (Exception) { }

            StackPanel root = new StackPanel(); root.Margin = new Thickness(14);
            root.Children.Add(Label("Asset:  " + e.Name, true));
            root.Children.Add(Label("XML:    " + xmlPath, true));
            root.Children.Add(Label(" ", false));

            cAdd = Box(root, "Add objects that are in the XML but not in the asset", true);
            cRemove = Box(root, "Remove objects that are in the asset but not in the XML", true);
            cReplace = Box(root, "Replace an object whose type changed (same guid, different type)", true);
            cName = Box(root, "Keep this asset's own Name (don't copy the XML root's Name)", true);
            cAdopt = Box(root, "Give the asset's root object the XML root's guid (for transplanting into a new/duplicated asset)", e.IsAdded);
            cMissing = Box(root, "Write nullptr for references to assets not in this project (re-import later to fill them)", false);
            cCopies = Box(root, "Keep Frosty's hidden text copies (SourceField, TargetField, Price, ...) in step with the numbers,"
                + " so imported numbers survive a save + reopen", true);

            root.Children.Add(Label(" ", false));
            root.Children.Add(Label("A dry run always comes first. Nothing changes until it is clean and you confirm. "
                + "Close this asset's editor tab before importing.", false));

            StackPanel b = new StackPanel(); b.Orientation = Orientation.Horizontal;
            b.HorizontalAlignment = HorizontalAlignment.Right; b.Margin = new Thickness(0, 12, 0, 0);
            Button ok = new Button(); ok.Content = "Dry run"; ok.Width = 90; ok.Height = 24; ok.IsDefault = true;
            ok.Click += delegate
            {
                SyncOptions o = new SyncOptions();
                o.CreateMissing = cAdd.IsChecked == true;
                o.RemoveExtra = cRemove.IsChecked == true;
                o.ReplaceTypeChanged = cReplace.IsChecked == true;
                o.KeepAssetName = cName.IsChecked == true;
                o.AdoptRootGuid = cAdopt.IsChecked == true;
                o.AllowMissingExternal = cMissing.IsChecked == true;
                o.SyncNameCopies = cCopies.IsChecked == true;
                Result = o; DialogResult = true;
            };
            Button cancel = new Button(); cancel.Content = "Cancel"; cancel.Width = 80; cancel.Height = 24;
            cancel.Margin = new Thickness(8, 0, 0, 0); cancel.IsCancel = true;
            b.Children.Add(ok); b.Children.Add(cancel);
            root.Children.Add(b);
            Content = root;
        }

        private static TextBlock Label(string text, bool mono)
        {
            TextBlock t = new TextBlock(); t.Text = text; t.Foreground = mono ? Theme.Fg : Theme.Dim;
            t.TextWrapping = TextWrapping.Wrap; t.Margin = new Thickness(0, 0, 0, 2);
            if (mono) t.FontFamily = new FontFamily("Consolas, Courier New, monospace");
            return t;
        }

        private static CheckBox Box(StackPanel parent, string text, bool on)
        {
            CheckBox c = new CheckBox(); c.IsChecked = on; c.Margin = new Thickness(0, 4, 0, 0);
            TextBlock t = new TextBlock(); t.Text = text; t.Foreground = Theme.Fg; t.TextWrapping = TextWrapping.Wrap;
            c.Content = t;
            parent.Children.Add(c);
            return c;
        }
    }

    public class SyncResultWindow : Window
    {
        public SyncResultWindow(List<SyncMsg> log, string title, string summary)
        {
            Title = title; Width = 1000; Height = 640; Background = Theme.Bg;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            try { Owner = Application.Current.MainWindow; } catch (Exception) { }

            Grid root = new Grid(); root.Margin = new Thickness(10);
            root.RowDefinitions.Add(new RowDefinition());
            RowDefinition r2 = new RowDefinition(); r2.Height = GridLength.Auto;
            root.RowDefinitions.Add(r2);

            // errors and structural changes first, then the rest in order
            List<SyncMsg> ordered = log.Where(delegate(SyncMsg m) { return m.Kind == "ERROR"; })
                .Concat(log.Where(delegate(SyncMsg m) { return m.Kind == "ADD" || m.Kind == "REMOVE" || m.Kind == "REPLACE"; }))
                .Concat(log.Where(delegate(SyncMsg m) { return m.Kind != "ERROR" && m.Kind != "ADD" && m.Kind != "REMOVE" && m.Kind != "REPLACE"; }))
                .ToList();

            ListView lv = new ListView();
            lv.Background = Theme.Fld; lv.Foreground = Theme.Fg;
            lv.FontFamily = new FontFamily("Consolas, Courier New, monospace"); lv.FontSize = 12;
            GridView gv = new GridView();
            GridViewColumn c = new GridViewColumn(); c.Header = "Result"; c.Width = 940;
            c.DisplayMemberBinding = new System.Windows.Data.Binding("Line");
            gv.Columns.Add(c);
            lv.View = gv; lv.ItemsSource = ordered;
            Grid.SetRow(lv, 0); root.Children.Add(lv);

            Grid bot = new Grid(); bot.Margin = new Thickness(0, 10, 0, 0);
            bot.ColumnDefinitions.Add(new ColumnDefinition());
            ColumnDefinition c2 = new ColumnDefinition(); c2.Width = GridLength.Auto;
            bot.ColumnDefinitions.Add(c2);
            TextBlock st = new TextBlock(); st.Foreground = Theme.Dim; st.FontSize = 11;
            st.VerticalAlignment = VerticalAlignment.Center; st.TextWrapping = TextWrapping.Wrap; st.Text = summary;
            Grid.SetColumn(st, 0); bot.Children.Add(st);

            StackPanel b = new StackPanel(); b.Orientation = Orientation.Horizontal;
            b.HorizontalAlignment = HorizontalAlignment.Right;
            Button copy = new Button(); copy.Content = "Copy All"; copy.Width = 90; copy.Height = 24;
            copy.Click += delegate
            {
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < ordered.Count; i++) sb.AppendLine(ordered[i].Line);
                try { Clipboard.SetText(sb.ToString()); } catch (Exception) { }
            };
            Button cl = new Button(); cl.Content = "Close"; cl.Width = 80; cl.Height = 24;
            cl.Margin = new Thickness(8, 0, 0, 0); cl.IsCancel = true;
            cl.Click += delegate { Close(); };
            b.Children.Add(copy); b.Children.Add(cl);
            Grid.SetColumn(b, 1); bot.Children.Add(b);
            Grid.SetRow(bot, 1); root.Children.Add(bot);
            Content = root;
        }
    }

    // ==================================================================
    internal static class SyncImportAction
    {
        public static void Run()
        {
            EbxAssetEntry e = App.SelectedAsset as EbxAssetEntry;
            if (e == null) { MessageBox.Show("Select the target asset first.", "XML Import (sync)"); return; }

            try
            {
                AssetEntry open = App.EditorWindow != null ? App.EditorWindow.GetOpenedAssetEntry() : null;
                if (open != null && string.Equals(open.Name, e.Name, StringComparison.OrdinalIgnoreCase))
                {
                    MessageBox.Show("Close the editor tab for " + e.Filename + " first.\n\n"
                        + "An open tab keeps its own copy of the asset and would overwrite the import.",
                        "XML Import (sync)");
                    return;
                }
            }
            catch (Exception) { }

            Microsoft.Win32.OpenFileDialog d = new Microsoft.Win32.OpenFileDialog();
            d.Filter = "XML files (*.xml)|*.xml|All files (*.*)|*.*";
            d.Title = "Import into " + e.Filename;
            if (d.ShowDialog() != true) return;

            OptionsWindow ow = new OptionsWindow(e, d.FileName);
            if (ow.ShowDialog() != true || ow.Result == null) return;

            SyncImporter dry = new SyncImporter();
            dry.Opt = ow.Result; dry.DryRun = true;
            dry.Run(e, d.FileName);

            string summary = dry.Adds + " add, " + dry.Removes + " remove, " + dry.Replaces + " replace, "
                           + dry.Writes + " field write(s), " + dry.Warns + " warning(s), " + dry.Errors + " error(s).";
            new SyncResultWindow(dry.Log, "XML Import (sync) - dry run - " + e.Filename, summary).ShowDialog();

            if (dry.Errors > 0)
            {
                MessageBox.Show("Import cancelled - " + dry.Errors + " error(s).\n\nThe asset was not touched.",
                    "XML Import (sync)");
                return;
            }

            if (MessageBox.Show("Dry run clean.\n\n" + summary + "\n\nApply for real?",
                    "XML Import (sync)", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;

            SyncImporter real = new SyncImporter();
            real.Opt = ow.Result; real.DryRun = false;
            bool ok = real.Run(e, d.FileName);

            new SyncResultWindow(real.Log, "XML Import (sync) - " + (ok ? "applied" : "FAILED") + " - " + e.Filename,
                ok ? "Import applied. Re-export and diff to verify, then save the project."
                   : "Import failed. If it says COMMIT FAILED PART-WAY, close Frosty without saving.").Show();
            try { App.Logger.Log("[XML Import sync] {0}: {1}", e.Name, ok ? "applied" : "failed"); } catch (Exception) { }
        }
    }

    public class SyncImportMenuExtension : MenuExtension
    {
        public override string TopLevelMenuName { get { return "Tools"; } }
        public override string MenuItemName { get { return "Import XML (sync objects)..."; } }
        public override RelayCommand MenuItemClicked
        { get { return new RelayCommand(delegate(object o) { SyncImportAction.Run(); }); } }
    }

    public class SyncImportContextMenuItem : DataExplorerContextMenuExtension
    {
        public override string ContextItemName { get { return "Import XML (sync objects)..."; } }
        public override RelayCommand ContextItemClicked
        { get { return new RelayCommand(delegate(object o) { SyncImportAction.Run(); }); } }
    }
}
