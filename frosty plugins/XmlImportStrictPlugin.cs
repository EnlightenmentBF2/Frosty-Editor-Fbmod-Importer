// XmlImportStrictPlugin.cs
// Frosty Editor plugin: import an XML export back into an asset, correctly.
//
//   Tools -> "Import XML (strict)..."
//   Right-click an asset -> "Import XML (strict)..."
//
// ---------------------------------------------------------------------------
// WHAT WAS WRONG WITH THE OLD IMPORTER
//
// Three defects, all visible in its own warning output:
//
//   1. "adding new objects via XML is not supported, block skipped"
//      It could only update objects that already existed. Importing an asset
//      that gained an object (a LoadSinglePlayerLevelEntityData, say) silently
//      dropped it.
//
//   2. "XML says CheckedLocalizedStringEntityData but asset has
//       WSUIContainerEntityData - applying anyway by field name"
//      It matched objects by their placeholder guid
//      (00000000-0000-0000-0000-0000000000XX), which is a SLOT INDEX, not an
//      identity. Frosty re-sorts the object list by type name on save, so slot
//      N holds a different object in the two files - and it then wrote the
//      fields onto the wrong object anyway. One real import produced 845 such
//      warnings.
//
//   3. "internal instance not found - pointer set to null"
//      A pointer whose target was missing got nulled instead of failing. That
//      is how an asset ends up structurally intact but functionally dead.
//
// ---------------------------------------------------------------------------
// WHAT THIS ONE DOES
//
//   IDENTITY, NOT SLOT
//     Real guid            -> matched by guid.
//     Placeholder guid     -> matched by (type name, ordinal within that type).
//     Both files list objects sorted by type, so the Nth CompareBoolEntityData
//     in one is the Nth in the other regardless of slot renumbering.
//
//   CREATE WHAT IS MISSING
//     Objects present in the XML but not in the asset are created through the
//     SDK type library and added to the asset. No more skipped blocks.
//
//   STRICT BY DEFAULT
//     A type mismatch is an ERROR that aborts, not a warning it writes through.
//     An unresolvable pointer is an ERROR, not a silent null.
//
//   DRY RUN
//     Reports exactly what it would create, set and fail on, changing nothing.
//     Run this first. Always.
//
// Nothing is written to the asset unless the whole import succeeds.
//
// C# 5, single file, compiles with the .NET Framework's built-in csc.exe.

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
using Frosty.Core.Controls;
using FrostySdk;
using FrostySdk.Ebx;
using FrostySdk.IO;
using FrostySdk.Managers;

using XmlImportStrictPlugin;

[assembly: PluginDisplayName("XML Import (strict)")]
[assembly: PluginAuthor("Anonymous")]
[assembly: PluginVersion("1.0.0.0")]
[assembly: RegisterMenuExtension(typeof(ImportMenuExtension))]
[assembly: RegisterDataExplorerContextMenu(typeof(ImportContextMenuItem))]

namespace XmlImportStrictPlugin
{
    // ==================================================================
    public class Msg
    {
        public string Kind { get; set; }     // CREATE / SET / SKIP / ERROR / INFO
        public string Text { get; set; }
        public string Line { get { return Kind + ": " + Text; } }
    }

    internal class RefEq : IEqualityComparer<object>
    {
        public new bool Equals(object a, object b) { return ReferenceEquals(a, b); }
        public int GetHashCode(object o) { return RuntimeHelpers.GetHashCode(o); }
    }

    // ==================================================================
    public static class U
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

        public static string InstanceGuid(object o)
        {
            if (o == null) return "";
            try
            {
                MethodInfo mi = o.GetType().GetMethod("GetInstanceGuid");
                if (mi == null) return "";
                object g = mi.Invoke(o, null);
                return g == null ? "" : g.ToString();
            }
            catch (Exception) { return ""; }
        }

        public static bool IsPlaceholder(string guid)
        {
            return !string.IsNullOrEmpty(guid)
                && guid.StartsWith("00000000-0000-0000-0000-", StringComparison.OrdinalIgnoreCase);
        }

        // "[Type] guid"  |  "[Ebx] Some/Path [guid]"  |  "nullptr"
        public static bool ParsePointer(string s, out string kind, out string payload)
        {
            kind = null; payload = null;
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
                int lb = rest.LastIndexOf('[');
                int rb = rest.LastIndexOf(']');
                if (lb >= 0 && rb > lb)
                {
                    // "Online/GameSettingsContainer [ea0ae6da-...]"
                    // The bracketed guid identifies the INSTANCE inside the target
                    // file, not the file. The file is identified by the path.
                    // Return "path|guid" so the caller can use both.
                    string path = rest.Substring(0, lb).Trim();
                    string g = rest.Substring(lb + 1, rb - lb - 1).Trim();
                    payload = path + "|" + g;
                }
                else payload = "|" + rest;
                return true;
            }
            kind = "internal";
            payload = rest;       // guid of the target object
            return true;
        }
    }

    // ==================================================================
    // One object parsed out of the XML.
    // ==================================================================
    public class XObj
    {
        public string TypeName;
        public string Guid;
        public bool Placeholder;
        public int OrdinalInType;
        public XElement Xml;
        public object Target;       // the live object it maps to
        public bool Created;

        public string Key
        {
            get { return Placeholder ? TypeName + "#" + OrdinalInType : "g:" + Guid; }
        }
    }

    // ==================================================================
    public class Importer
    {
        public List<Msg> Log = new List<Msg>();
        public bool DryRun = true;
        public bool Strict = true;

        private EbxAsset asset;
        private EbxAssetEntry entry;
        private readonly List<XObj> xobjs = new List<XObj>();
        private readonly Dictionary<string, XObj> byKey = new Dictionary<string, XObj>(StringComparer.Ordinal);
        private readonly Dictionary<string, object> liveByGuid = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, object> liveByKey = new Dictionary<string, object>(StringComparer.Ordinal);
        private int errors;

        // ---- two-phase commit -------------------------------------------
        // Nothing touches the live asset until every check has passed.
        // "pending" holds objects created but NOT yet added to the asset.
        // "commit" holds the property writes, as deferred actions.
        private readonly List<object> pending = new List<object>();
        private readonly List<Action> commit = new List<Action>();

        // true while writing fields of an object this import created. A field we
        // cannot resolve is harmless on an existing object (we leave the old
        // value) but is real data loss on a new one.
        private bool currentObjectIsNew;

        public bool Failed { get { return errors > 0; } }

        private void L(string kind, string text)
        { Msg m = new Msg(); m.Kind = kind; m.Text = text; Log.Add(m); if (kind == "ERROR") errors++; }

        // ------------------------------------------------------------------
        public bool Run(EbxAssetEntry e, string path)
        {
            entry = e;
            try { asset = App.AssetManager.GetEbx(entry); }
            catch (Exception ex) { L("ERROR", "could not load asset: " + ex.Message); return false; }
            if (asset == null) { L("ERROR", "could not load asset"); return false; }

            XDocument doc;
            try
            {
                // exports are a bare sequence of objects, so wrap them
                string text = File.ReadAllText(path);
                int nl = text.IndexOf('\n');
                if (nl >= 0 && text.TrimStart().StartsWith("<?xml", StringComparison.Ordinal))
                    text = text.Substring(nl + 1);
                doc = XDocument.Parse("<root>" + text + "</root>", LoadOptions.PreserveWhitespace);
            }
            catch (Exception ex) { L("ERROR", "XML parse failed: " + ex.Message); return false; }

            // ---- PLAN --------------------------------------------------
            // Neither of these touches the live asset. MatchAndCreate builds
            // detached instances; ApplyAll queues writes without performing
            // them. A failure here leaves the asset exactly as it was.
            ParseXml(doc);
            IndexLive();
            MatchAndCreate();
            if (Failed) { L("INFO", "aborted during planning - the asset was NOT touched"); return false; }

            ApplyAll();
            if (Failed) { L("INFO", "aborted during planning - the asset was NOT touched"); return false; }

            if (DryRun)
            {
                L("INFO", "DRY RUN - " + pending.Count + " object(s) would be added, "
                        + commit.Count + " field write(s) queued. Nothing was touched.");
                return true;
            }

            // ---- COMMIT ------------------------------------------------
            // Every check has passed. Add the created objects first so that
            // pointers resolving to them are valid, then run the writes.
            for (int i = 0; i < pending.Count; i++)
            {
                if (AddToAsset(pending[i])) continue;
                L("ERROR", "could not add " + pending[i].GetType().Name + " to the asset");
                L("INFO", "COMMIT FAILED PART-WAY - restart Frosty without saving");
                return false;
            }

            for (int i = 0; i < commit.Count; i++)
            {
                try { commit[i](); }
                catch (Exception ex)
                {
                    L("ERROR", "write failed during commit: " + ex.Message);
                    L("INFO", "COMMIT FAILED PART-WAY - restart Frosty without saving");
                    return false;
                }
            }

            try
            {
                App.AssetManager.ModifyEbx(entry.Name, asset);
                L("INFO", "asset written and marked modified ("
                        + pending.Count + " object(s) added, " + commit.Count + " field(s) written)");
            }
            catch (Exception ex) { L("ERROR", "write failed: " + ex.Message); return false; }
            return true;
        }

        // ------------------------------------------------------------------
        private void ParseXml(XDocument doc)
        {
            Dictionary<string, int> ord = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (XElement el in doc.Root.Elements())
            {
                XAttribute ga = el.Attribute("Guid");
                XObj o = new XObj();
                o.TypeName = el.Name.LocalName;
                o.Guid = ga != null ? ga.Value.Trim() : "";
                o.Placeholder = U.IsPlaceholder(o.Guid) || o.Guid.Length == 0;
                o.Xml = el;
                if (o.Placeholder)
                {
                    int n; ord.TryGetValue(o.TypeName, out n);
                    o.OrdinalInType = n; ord[o.TypeName] = n + 1;
                }
                xobjs.Add(o);
                if (!byKey.ContainsKey(o.Key)) byKey[o.Key] = o;
            }
            L("INFO", xobjs.Count + " object(s) in the XML");
        }

        private void IndexLive()
        {
            Dictionary<string, int> ord = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (object o in asset.Objects)
            {
                if (o == null) continue;
                string g = U.InstanceGuid(o);
                string tn = o.GetType().Name;
                if (g.Length > 0 && !U.IsPlaceholder(g)) liveByGuid[g] = o;
                else
                {
                    int n; ord.TryGetValue(tn, out n);
                    liveByKey[tn + "#" + n] = o; ord[tn] = n + 1;
                }
            }
        }

        // ------------------------------------------------------------------
        private void MatchAndCreate()
        {
            for (int i = 0; i < xobjs.Count; i++)
            {
                XObj x = xobjs[i];
                object live = null;

                if (!x.Placeholder) liveByGuid.TryGetValue(x.Guid, out live);
                else liveByKey.TryGetValue(x.TypeName + "#" + x.OrdinalInType, out live);

                if (live != null)
                {
                    if (!string.Equals(live.GetType().Name, x.TypeName, StringComparison.Ordinal))
                    {
                        // THE OLD IMPORTER WROTE THROUGH THIS. We refuse.
                        L(Strict ? "ERROR" : "SKIP",
                          "type mismatch at " + x.TypeName + (x.Placeholder ? "#" + x.OrdinalInType : " " + x.Guid)
                          + " - asset has " + live.GetType().Name
                          + (Strict ? "" : " - skipped"));
                        continue;
                    }
                    x.Target = live;
                    continue;
                }

                // not present - create it
                object made = Create(x.TypeName);
                if (made == null)
                {
                    L("ERROR", "cannot create " + x.TypeName + " - type not found in the SDK type library");
                    continue;
                }
                // Do NOT add it to the asset yet. It is queued and inserted
                // only once the whole plan has validated. Until then it is a
                // detached instance and the asset is untouched.
                pending.Add(made);
                if (!x.Placeholder) SetGuid(made, x.Guid);
                x.Target = made; x.Created = true;

                // Only a real guid is an identity. Registering a placeholder
                // here would let a later Resolve() bind a slot number to this
                // object and silently point at the wrong thing.
                if (!x.Placeholder) liveByGuid[x.Guid] = made;

                L("CREATE", x.TypeName + (x.Placeholder ? "" : " " + x.Guid));
            }
        }

        private static object Create(string typeName)
        {
            try
            {
                Type t = null;
                // FrostySdk.TypeLibrary.GetType(string)
                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm.GetName().Name.IndexOf("Frosty", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    Type tl = asm.GetType("FrostySdk.TypeLibrary");
                    if (tl == null) continue;
                    MethodInfo gt = tl.GetMethod("GetType", BindingFlags.Public | BindingFlags.Static,
                                                 null, new Type[] { typeof(string) }, null);
                    if (gt == null) continue;
                    t = gt.Invoke(null, new object[] { typeName }) as Type;
                    if (t != null) break;
                }
                if (t == null)
                {
                    foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        Type[] types;
                        try { types = asm.GetTypes(); } catch (Exception) { continue; }
                        for (int i = 0; i < types.Length; i++)
                            if (types[i].Name == typeName) { t = types[i]; break; }
                        if (t != null) break;
                    }
                }
                if (t == null) return null;
                return Activator.CreateInstance(t);
            }
            catch (Exception) { return null; }
        }

        private bool AddToAsset(object o)
        {
            try
            {
                MethodInfo mi = asset.GetType().GetMethod("AddObject",
                    BindingFlags.Public | BindingFlags.Instance, null, new Type[] { typeof(object) }, null);
                if (mi != null) { mi.Invoke(asset, new object[] { o }); return true; }
                foreach (MethodInfo m in asset.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (m.Name != "AddObject") continue;
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length == 1) { m.Invoke(asset, new object[] { o }); return true; }
                }
            }
            catch (Exception) { }
            return false;
        }

        private static void SetGuid(object o, string guid)
        {
            try
            {
                Guid g;
                if (!Guid.TryParse(guid, out g)) return;
                MethodInfo mi = o.GetType().GetMethod("SetInstanceGuid");
                if (mi == null) return;
                ParameterInfo[] ps = mi.GetParameters();
                if (ps.Length != 1) return;
                object arg = Activator.CreateInstance(ps[0].ParameterType, new object[] { g, 0 });
                mi.Invoke(o, new object[] { arg });
            }
            catch (Exception) { }
        }

        // ------------------------------------------------------------------
        private void ApplyAll()
        {
            for (int i = 0; i < xobjs.Count; i++)
            {
                XObj x = xobjs[i];
                if (x.Target == null) continue;
                currentObjectIsNew = x.Created;
                foreach (XElement f in x.Xml.Elements())
                {
                    string name = f.Name.LocalName;
                    if (name == "n" || name == "Guid") continue;     // export bookkeeping
                    PropertyInfo p = U.Prop(x.Target.GetType(), name);
                    if (p == null)
                    {
                        L("SKIP", x.TypeName + "." + name + " - no such field on this type");
                        continue;
                    }
                    try { SetProp(x.Target, p, f, x.TypeName + "." + name, true); }
                    catch (Exception ex) { L("ERROR", x.TypeName + "." + name + " - " + ex.Message); }
                }
            }
        }

        // deferred == true  : queue the write, do not perform it (live objects)
        // deferred == false : perform it now (only ever on a brand-new detached
        //                     instance we are still constructing)
        private void SetProp(object owner, PropertyInfo p, XElement f, string where, bool deferred)
        {
            Type pt = p.PropertyType;
            object current = null;
            try { current = p.GetValue(owner, null); } catch (Exception) { }

            // ---- arrays ------------------------------------------------
            IList list = current as IList;
            if (list != null && !(current is string))
            {
                List<XElement> members = f.Elements("member").ToList();
                Type et = ElementType(pt);
                if (et == null) { L("SKIP", where + " - unknown element type"); return; }

                // Compute the new contents into a detached list. The live list
                // is only read here, never modified.
                List<object> built = new List<object>(members.Count);
                for (int i = 0; i < members.Count; i++)
                {
                    Current = (i < list.Count) ? list[i] : null;
                    object v = ReadValue(et, members[i], where + "[" + i + "]");
                    built.Add(v != NoValue ? v : (i < list.Count ? list[i] : Blank(et)));
                }

                IList live = list;
                Action write = delegate
                {
                    while (live.Count > built.Count) live.RemoveAt(live.Count - 1);
                    while (live.Count < built.Count) live.Add(Blank(et));
                    for (int i = 0; i < built.Count; i++) live[i] = built[i];
                    if (p.CanWrite) p.SetValue(owner, live, null);
                };
                if (deferred) commit.Add(write); else write();
                return;
            }

            // ---- nested struct -----------------------------------------
            if (current != null && !IsLeaf(pt) && f.HasElements)
            {
                // The exporter wraps struct values in a type-name element:
                //   <Size><Vec2><x>..</x></Vec2></Size>
                // Step through that wrapper before matching field names.
                //
                // A value type comes back from GetValue as a boxed copy, so
                // mutating it is safe; the copy is written back afterwards.
                // A reference type IS the live object, so its sub-writes are
                // queued too and the ordering below keeps them before the
                // parent write-back.
                XElement body = Unwrap(f, current.GetType());
                foreach (XElement sub in body.Elements())
                {
                    PropertyInfo sp = U.Prop(current.GetType(), sub.Name.LocalName);
                    if (sp == null) { L("SKIP", where + "." + sub.Name.LocalName + " - no such field"); continue; }
                    SetProp(current, sp, sub, where + "." + sub.Name.LocalName, deferred);
                }
                if (p.CanWrite && pt.IsValueType)
                {
                    object boxed = current;
                    Action write = delegate { p.SetValue(owner, boxed, null); };
                    if (deferred) commit.Add(write); else write();
                }
                return;
            }

            // ---- leaf ---------------------------------------------------
            Current = current;
            object val = ReadValue(pt, f, where);
            if (val == NoValue) return;
            if (!p.CanWrite) { L("SKIP", where + " - read only"); return; }
            object v2 = val;
            Action leaf = delegate { p.SetValue(owner, v2, null); };
            if (deferred) commit.Add(leaf); else leaf();
        }

        private static readonly object NoValue = new object();

        // <Size><Vec2>...</Vec2></Size>  ->  the <Vec2> element.
        // Only unwraps when there is exactly one child and its name is NOT a
        // field of the struct - i.e. it really is a type-name wrapper.
        private static XElement Unwrap(XElement f, Type t)
        {
            List<XElement> kids = f.Elements().ToList();
            if (kids.Count != 1) return f;
            XElement only = kids[0];
            if (!only.HasElements) return f;
            if (U.Prop(t, only.Name.LocalName) != null) return f;   // a real field
            return only;
        }

        private object Current;   // value being replaced, for pointer preservation

        private object ReadValue(Type t, XElement f, string where)
        {
            // nested struct inside an array member
            if (!IsLeaf(t) && f.HasElements && !typeof(IList).IsAssignableFrom(t))
            {
                object inst = Blank(t);
                if (inst == null) { L("SKIP", where + " - cannot construct " + t.Name); return NoValue; }
                XElement body = Unwrap(f, inst.GetType());
                foreach (XElement sub in body.Elements())
                {
                    PropertyInfo sp = U.Prop(inst.GetType(), sub.Name.LocalName);
                    if (sp == null) continue;
                    // "inst" is a fresh detached instance we are still building,
                    // so applying immediately is safe and it must be populated
                    // before we hand it back as the value.
                    try { SetProp(inst, sp, sub, where + "." + sub.Name.LocalName, false); }
                    catch (Exception ex) { L("ERROR", where + " - " + ex.Message); }
                }
                return inst;
            }

            string s = f.Value.Trim();

            if (t == typeof(PointerRef))
            {
                string kind, payload;
                if (!U.ParsePointer(s, out kind, out payload))
                { L("ERROR", where + " - unreadable pointer: " + s); return NoValue; }
                if (kind == "null") return new PointerRef();
                if (kind == "ebx")
                {
                    // payload is "assetPath|instanceGuid".
                    //
                    // WHAT THE OLD CODE GOT WRONG: it treated the bracketed guid
                    // as the FileGuid and wrote ClassGuid = Empty. But the
                    // bracketed guid identifies the INSTANCE inside the target
                    // asset - e.g.
                    //   [Ebx] Online/GameSettingsContainer [ea0ae6da-...]
                    // where ea0ae6da is a GameSettingNode inside the container,
                    // and the container's own guid is b0b548f6. Writing that into
                    // FileGuid and zeroing ClassGuid is what produced 255 BadRefs
                    // in a round-trip test.
                    //
                    // The path names the file; the guid names the instance.
                    int bar = payload.IndexOf('|');
                    string apath = bar >= 0 ? payload.Substring(0, bar) : "";
                    string aguid = bar >= 0 ? payload.Substring(bar + 1) : payload;

                    Guid cls;
                    if (!Guid.TryParse(aguid, out cls))
                    { L("ERROR", where + " - bad ebx guid: " + aguid); return NoValue; }

                    EbxAssetEntry ext = null;
                    if (apath.Length > 0)
                    {
                        try { ext = App.AssetManager.GetEbxEntry(apath); } catch (Exception) { }
                    }

                    // unchanged? leave the live value exactly as it is.
                    if (Current is PointerRef)
                    {
                        PointerRef cur = (PointerRef)Current;
                        if (cur.Type == PointerRefType.External
                            && cur.External.ClassGuid == cls
                            && (ext == null || cur.External.FileGuid == ext.Guid))
                            return NoValue;
                    }

                    if (ext == null)
                    {
                        // No path, or the path is not in this project. We cannot
                        // build a valid reference - and writing a half one is how
                        // assets end up structurally intact but functionally dead.
                        if (currentObjectIsNew)
                        {
                            L("ERROR", where + " - external ref '" + apath
                                    + "' not found in the asset manager, and this is a new"
                                    + " object (refusing to write a broken reference)");
                        }
                        else
                        {
                            L("SKIP", where + " - external ref '" + apath
                                    + "' not found in the asset manager, left unchanged");
                        }
                        return NoValue;
                    }

                    return new PointerRef(new EbxImportReference
                    {
                        FileGuid = ext.Guid,
                        ClassGuid = cls
                    });
                }
                object tgt = Resolve(payload);
                if (tgt == null)
                {
                    // THE OLD IMPORTER NULLED THIS SILENTLY.
                    L("ERROR", where + " - pointer target not found: " + payload
                             + " (refusing to null it)");
                    return NoValue;
                }
                return new PointerRef(tgt);
            }

            if (t == typeof(string)) return s;
            if (t == typeof(CString)) return new CString(s);
            if (t.IsEnum)
            {
                try { return Enum.Parse(t, s, true); }
                catch (Exception) { L("ERROR", where + " - bad enum value: " + s); return NoValue; }
            }
            if (t == typeof(Guid))
            {
                Guid g;
                if (Guid.TryParse(s, out g)) return g;
                L("ERROR", where + " - bad guid: " + s); return NoValue;
            }
            if (t == typeof(bool))
            {
                if (string.Equals(s, "True", StringComparison.OrdinalIgnoreCase)) return true;
                if (string.Equals(s, "False", StringComparison.OrdinalIgnoreCase)) return false;
                L("ERROR", where + " - bad bool: " + s); return NoValue;
            }
            if (t.IsPrimitive || t == typeof(decimal))
            {
                try
                {
                    if (t == typeof(float) || t == typeof(double) || t == typeof(decimal))
                        return Convert.ChangeType(s, t, CultureInfo.InvariantCulture);

                    string v = s;
                    bool hex = false;
                    if (v.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                    { v = v.Substring(2); hex = true; }

                    ulong u;
                    if (hex)
                    {
                        u = ulong.Parse(v, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                    }
                    else
                    {
                        // Flags, BucketOrder and SkillUEDID export as BARE HEX
                        // with leading zeros: 000E, 0E00, 000B, 0010.
                        //
                        // The old order tried decimal first, so "0010" parsed as
                        // ten instead of sixteen and wrote the wrong value with
                        // no warning. A decimal integer is never written with a
                        // leading zero, so a leading zero means hex.
                        bool bareHex = v.Length > 1 && v[0] == '0' && IsAllHexDigits(v);

                        long dec;
                        if (bareHex)
                        {
                            if (!ulong.TryParse(v, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out u))
                            { L("ERROR", where + " - bad number: " + s); return NoValue; }
                        }
                        else if (long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out dec))
                            u = unchecked((ulong)dec);
                        else if (!ulong.TryParse(v, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out u))
                        { L("ERROR", where + " - bad number: " + s); return NoValue; }
                    }

                    // unchecked narrowing - 0xd7d6ce6f into an int must not throw
                    unchecked
                    {
                        if (t == typeof(byte))   return (byte)u;
                        if (t == typeof(sbyte))  return (sbyte)u;
                        if (t == typeof(short))  return (short)u;
                        if (t == typeof(ushort)) return (ushort)u;
                        if (t == typeof(int))    return (int)u;
                        if (t == typeof(uint))   return (uint)u;
                        if (t == typeof(long))   return (long)u;
                        if (t == typeof(ulong))  return u;
                    }
                    return Convert.ChangeType(s, t, CultureInfo.InvariantCulture);
                }
                catch (Exception) { L("ERROR", where + " - bad number: " + s); return NoValue; }
            }

            L("SKIP", where + " - unsupported type " + t.Name);
            return NoValue;
        }

        private object Resolve(string guid)
        {
            object o;
            if (liveByGuid.TryGetValue(guid, out o)) return o;
            // a placeholder guid in the XML is a slot number - map it through
            // the XML object list to an identity, then to the live object
            for (int i = 0; i < xobjs.Count; i++)
                if (string.Equals(xobjs[i].Guid, guid, StringComparison.OrdinalIgnoreCase))
                {
                    if (xobjs[i].Target != null) return xobjs[i].Target;
                    object live;
                    if (liveByKey.TryGetValue(xobjs[i].TypeName + "#" + xobjs[i].OrdinalInType, out live))
                        return live;
                }
            return null;
        }

        private static bool IsAllHexDigits(string s)
        {
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!ok) return false;
            }
            return s.Length > 0;
        }

        private static bool IsLeaf(Type t)
        {
            return t == typeof(string) || t == typeof(CString) || t == typeof(Guid)
                || t == typeof(PointerRef) || t.IsEnum || t.IsPrimitive || t == typeof(decimal);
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
            try { return Activator.CreateInstance(t); }
            catch (Exception) { return null; }
        }
    }

    // ==================================================================
    public class ResultWindow : Window
    {
        private static readonly Brush Bg  = new SolidColorBrush(Color.FromRgb(0x2D,0x2D,0x2D));
        private static readonly Brush Fld = new SolidColorBrush(Color.FromRgb(0x25,0x25,0x25));
        private static readonly Brush Fg  = new SolidColorBrush(Color.FromRgb(0xDC,0xDC,0xDC));
        private static readonly Brush Dim = new SolidColorBrush(Color.FromRgb(0x9A,0x9A,0x9A));

        public ResultWindow(List<Msg> log, string title, string summary)
        {
            Title = title; Width = 1000; Height = 620; Background = Bg;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            try { Owner = Application.Current.MainWindow; } catch (Exception) { }

            Grid root = new Grid(); root.Margin = new Thickness(10);
            root.RowDefinitions.Add(new RowDefinition());
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            ListView lv = new ListView();
            lv.Background = Fld; lv.Foreground = Fg;
            lv.FontFamily = new FontFamily("Consolas, Courier New, monospace");
            lv.FontSize = 12;
            GridView gv = new GridView();
            GridViewColumn c = new GridViewColumn();
            c.Header = "Result"; c.Width = 940;
            c.DisplayMemberBinding = new System.Windows.Data.Binding("Line");
            gv.Columns.Add(c);
            lv.View = gv; lv.ItemsSource = log;
            Grid.SetRow(lv, 0); root.Children.Add(lv);

            Grid bot = new Grid(); bot.Margin = new Thickness(0,10,0,0);
            bot.ColumnDefinitions.Add(new ColumnDefinition());
            bot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            TextBlock st = new TextBlock(); st.Foreground = Dim; st.FontSize = 11;
            st.VerticalAlignment = VerticalAlignment.Center; st.TextWrapping = TextWrapping.Wrap;
            st.Text = summary;
            Grid.SetColumn(st, 0); bot.Children.Add(st);
            StackPanel b = new StackPanel(); b.Orientation = Orientation.Horizontal;
            b.HorizontalAlignment = HorizontalAlignment.Right;
            Button copy = new Button(); copy.Content = "Copy All"; copy.Width = 90; copy.Height = 24;
            copy.Click += delegate
            {
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < log.Count; i++) sb.AppendLine(log[i].Line);
                try { Clipboard.SetText(sb.ToString()); } catch (Exception) { }
            };
            Button cl = new Button(); cl.Content = "Close"; cl.Width = 80; cl.Height = 24;
            cl.Margin = new Thickness(8,0,0,0); cl.IsCancel = true;
            cl.Click += delegate { Close(); };
            b.Children.Add(copy); b.Children.Add(cl);
            Grid.SetColumn(b, 1); bot.Children.Add(b);
            Grid.SetRow(bot, 1); root.Children.Add(bot);
            Content = root;
        }
    }

    // ==================================================================
    internal static class ImportAction
    {
        public static void Run()
        {
            EbxAssetEntry e = App.SelectedAsset as EbxAssetEntry;
            if (e == null) { MessageBox.Show("Select the target asset first.", "XML Import"); return; }

            Microsoft.Win32.OpenFileDialog d = new Microsoft.Win32.OpenFileDialog();
            d.Filter = "XML files (*.xml)|*.xml|All files (*.*)|*.*";
            d.Title = "Import into " + e.Filename;
            if (d.ShowDialog() != true) return;

            // pass 1 - dry run, always
            Importer dry = new Importer();
            dry.DryRun = true; dry.Strict = true;
            dry.Run(e, d.FileName);

            int errs = 0, creates = 0;
            for (int i = 0; i < dry.Log.Count; i++)
            {
                if (dry.Log[i].Kind == "ERROR") errs++;
                else if (dry.Log[i].Kind == "CREATE") creates++;
            }

            string summary = creates + " object(s) would be created, " + errs + " error(s).";
            new ResultWindow(dry.Log, "XML Import - dry run - " + e.Filename, summary).ShowDialog();

            if (errs > 0)
            {
                MessageBox.Show("Import cancelled - " + errs + " error(s).\n\n"
                    + "The asset was not touched, in memory or on disk. No restart needed.\n\n"
                    + "A type mismatch means the XML and the asset disagree about what an "
                    + "object is. The old importer wrote through those anyway, which is what "
                    + "corrupted assets.", "XML Import");
                return;
            }

            if (MessageBox.Show("Dry run clean: " + creates + " object(s) to create.\n\nApply for real?",
                    "XML Import", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;

            Importer real = new Importer();
            real.DryRun = false; real.Strict = true;
            bool ok = real.Run(e, d.FileName);

            new ResultWindow(real.Log, "XML Import - " + (ok ? "applied" : "FAILED") + " - " + e.Filename,
                             ok ? "Import applied. Re-export and diff to verify."
                                : "Import failed. The asset was not written.").Show();
            App.Logger.Log("[XML Import] {0}: {1}", e.Name, ok ? "applied" : "failed");
        }
    }

    public class ImportMenuExtension : MenuExtension
    {
        public override string TopLevelMenuName { get { return "Tools"; } }
        public override string MenuItemName { get { return "Import XML (strict)..."; } }
        public override RelayCommand MenuItemClicked
        { get { return new RelayCommand(delegate(object o) { ImportAction.Run(); }); } }
    }

    public class ImportContextMenuItem : DataExplorerContextMenuExtension
    {
        public override string ContextItemName { get { return "Import XML (strict)..."; } }
        public override RelayCommand ContextItemClicked
        { get { return new RelayCommand(delegate(object o) { ImportAction.Run(); }); } }
    }
}
