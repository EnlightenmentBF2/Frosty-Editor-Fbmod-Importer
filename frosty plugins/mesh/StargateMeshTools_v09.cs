// StargateMeshTools.cs  -  launcher for Frosty Editor 1.0.5.9 that adds mesh tools.
// v0.1 (test build): adds toolbar buttons to the mesh editor tab:
//   "SG Built-in Import"  -> runs Frosty's own hidden FBX importer
//   "SG Mesh Info"        -> shows LODs / sections / vertex layout of the open mesh
// C# 5, compiled with the .NET Framework csc.exe against FrostyEditor.exe.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FrostyEditor;
using FrostyEditor.Controls;
using FrostySdk.IO;
using FrostySdk.Managers;
using FrostySdk.Resources;

[assembly: AssemblyTitle("Stargate Mesh Tools")]
[assembly: AssemblyFileVersion("0.5.0.0")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.7.2", FrameworkDisplayName = ".NET Framework 4.7.2")]

namespace StargateMeshTools
{
    static class R
    {
        const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        public static object Field(object o, string n)
        {
            for (Type t = o.GetType(); t != null; t = t.BaseType)
            {
                FieldInfo fi = t.GetField(n, F | BindingFlags.DeclaredOnly);
                if (fi != null) return fi.GetValue(o);
            }
            return null;
        }
        public static void SetField(object o, string n, object v)
        {
            for (Type t = o.GetType(); t != null; t = t.BaseType)
            {
                FieldInfo fi = t.GetField(n, F | BindingFlags.DeclaredOnly);
                if (fi != null) { fi.SetValue(o, v); return; }
            }
            throw new MissingFieldException(o.GetType().Name, n);
        }
        public static object Call(object o, string n, params object[] a)
        {
            for (Type t = o.GetType(); t != null; t = t.BaseType)
            {
                MethodInfo mi = t.GetMethods(F | BindingFlags.DeclaredOnly).FirstOrDefault(m => m.Name == n && m.GetParameters().Length == a.Length);
                if (mi != null) return mi.Invoke(o, a);
            }
            throw new MissingMethodException(o.GetType().Name, n);
        }
        public static object Prop(object o, string n)
        {
            PropertyInfo pi = o.GetType().GetProperty(n, F);
            if (pi != null) return pi.GetValue(o, null);
            return Field(o, n);
        }
    }

    public class Program
    {
        static App app;
        static MainWindow mainWindow;
        static Frosty.Controls.FrostyTabControl tabControl;

        [STAThread]
        static void Main(string[] args)
        {
            // Same start-up as Frosty Mesh Importer: Frosty runs in a second AppDomain.
            AppDomain dom = AppDomain.CreateDomain("StargateMeshTools");
            dom.Load(typeof(App).Assembly.GetName());
            dom.DoCallBack(new CrossAppDomainDelegate(Start));
        }

        public static void Start()
        {
            Application.ResourceAssembly = typeof(App).Assembly;
            app = new App();
            app.Activated += OnActivated;
            app.InitializeComponent();
            app.Run();
        }

        static void OnActivated(object s, EventArgs e)
        {
            Window w = app.MainWindow;
            if (w is FrostyEditor.Windows.PrelaunchWindow)
            {
                app.Activated -= OnActivated;
                w.Closed += delegate
                {
                    Window sw = app.MainWindow;
                    if (sw is FrostyEditor.Windows.SplashWindow)
                        sw.Closed += delegate { if (app.MainWindow is MainWindow) Hook((MainWindow)app.MainWindow); };
                    else if (sw is MainWindow) Hook((MainWindow)sw);
                };
            }
        }

        static void Hook(MainWindow mw)
        {
            mainWindow = mw;
            // Frosty calls Assembly.GetEntryAssembly(), which is null in a secondary AppDomain
            try
            {
                AppDomainManager dm = new AppDomainManager();
                R.SetField(dm, "m_entryAssembly", Application.ResourceAssembly);
                R.SetField(AppDomain.CurrentDomain, "_domainManager", dm);
            }
            catch (Exception ex) { App.Logger.LogWarning("[SG] entry assembly hack failed: " + ex.Message); }

            tabControl = (Frosty.Controls.FrostyTabControl)R.Field(mw, "tabControl");
            tabControl.SelectionChanged += delegate { UpdateToolbar(); };
            try { HookContextMenu(); } catch (Exception ex) { App.Logger.LogWarning("[SG] context menu: " + ex.Message); }
            App.Logger.Log("[SG] Stargate Mesh Tools 0.5 loaded - right-click a mesh asset for SG tools");
            UpdateToolbar();
        }

        static List<MenuItem> sgItems = new List<MenuItem>();

        static void HookContextMenu()
        {
            FrostyDataExplorer ex = (FrostyDataExplorer)R.Field(mainWindow, "currentExplorer");
            ContextMenu cm = ex.AssetContextMenu;
            Separator sep = new Separator();
            cm.Items.Add(sep);
            AddItem(cm, "SG: Mesh Info", delegate { MeshInfo(LoadMeshSet()); });
            AddItem(cm, "SG: Speck mesh (hide it, any mesh type)", delegate { SpeckMesh(); });
            AddItem(cm, "SG: Revert mesh (res + chunks + blocks)", delegate { RevertMesh(); });
            AddItem(cm, "SG: Check FBX (what Frosty sees)...", delegate { CheckFbx(); });
            AddItem(cm, "SG: Import FBX (built-in importer)...", delegate { DirectImport(); });
            cm.Opened += delegate
            {
                EbxAssetEntry e = App.SelectedAsset;
                bool isMesh = e != null && e.Type != null && e.Type.Contains("MeshAsset");
                sep.Visibility = isMesh ? Visibility.Visible : Visibility.Collapsed;
                foreach (MenuItem mi in sgItems) mi.Visibility = isMesh ? Visibility.Visible : Visibility.Collapsed;
            };
        }

        static void AddItem(ContextMenu cm, string text, RoutedEventHandler h)
        {
            MenuItem mi = new MenuItem();
            mi.Header = text;
            mi.Click += delegate(object o, RoutedEventArgs a)
            {
                try { h(o, a); }
                catch (Exception ex)
                {
                    Exception e = ex; while (e is TargetInvocationException && e.InnerException != null) e = e.InnerException;
                    MessageBox.Show(e.GetType().Name + ": " + e.Message + "\n\n" + e.StackTrace, "SG error");
                }
            };
            cm.Items.Add(mi);
            sgItems.Add(mi);
        }

        static ulong MeshResId(EbxAsset asset)
        {
            object root = asset.RootObject;
            PropertyInfo pi = root.GetType().GetProperty("MeshSetResource");
            if (pi == null) throw new Exception("Selected asset has no MeshSetResource (" + root.GetType().Name + ")");
            object v = pi.GetValue(root, null);
            if (v is ulong) return (ulong)v;
            // ResourceRef: use its conversion operator, or its stored id field
            foreach (MethodInfo m in v.GetType().GetMethods(BindingFlags.Public | BindingFlags.Static))
                if ((m.Name == "op_Implicit" || m.Name == "op_Explicit") && m.ReturnType == typeof(ulong))
                    return (ulong)m.Invoke(null, new object[] { v });
            foreach (FieldInfo f in v.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                if (f.FieldType == typeof(ulong)) return (ulong)f.GetValue(v);
            throw new Exception("Cannot read MeshSetResource id from " + v.GetType().FullName);
        }

        static MeshSet LoadMeshSet()
        {
            EbxAssetEntry entry = App.SelectedAsset;
            EbxAsset asset = App.AssetManager.GetEbx(entry);
            ResAssetEntry res = App.AssetManager.GetResEntry(MeshResId(asset));
            return new MeshSet(App.AssetManager.GetRes(res), App.AssetManager, res.ResMeta);
        }

        const uint ShaderBlockDepotType = unchecked((uint)-654976337);

        static List<ResAssetEntry> DepotEntries(EbxAssetEntry entry)
        {
            string key = "/" + entry.Filename.ToLower();
            List<ResAssetEntry> list = new List<ResAssetEntry>();
            foreach (ResAssetEntry r in App.AssetManager.EnumerateRes(ShaderBlockDepotType, false, ""))
                if (r.Name.Contains(key)) list.Add(r);
            return list;
        }

        static void SpeckMesh()
        {
            EbxAssetEntry entry = App.SelectedAsset;
            if (entry == null) return;
            if (MessageBox.Show("Hide every section of every LOD of\n" + entry.Name + "?\n\n(Shadows too. Use 'SG: Revert mesh' to undo.)", "SG Speck mesh", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            EbxAsset asset = App.AssetManager.GetEbx(entry);
            ulong rid = MeshResId(asset);
            ResAssetEntry res = App.AssetManager.GetResEntry(rid);
            MeshSet ms = new MeshSet(App.AssetManager.GetRes(res), App.AssetManager, res.ResMeta);
            List<ShaderBlockDepot> depots = new List<ShaderBlockDepot>();
            foreach (ResAssetEntry r in DepotEntries(entry)) depots.Add(App.AssetManager.GetResAs<ShaderBlockDepot>(r));
            // Frosty 1.0.5.9 cannot re-save every mesh type (composite meshes come out corrupt),
            // so the res is patched in place: only each section's primitiveCount is set to 0.
            byte[] data;
            using (Stream st = App.AssetManager.GetRes(res)) { MemoryStream m = new MemoryStream(); st.CopyTo(m); data = m.ToArray(); }
            int nsec = 0, missed = 0;
            for (int li = 0; li < ms.Lods.Count; li++)
            {
                MeshSetLod lod = ms.Lods[li];
                foreach (MeshSetSection sec in lod.Sections)
                {
                    if (sec.PrimitiveCount == 0) continue;
                    byte[] pat = new byte[16];
                    BitConverter.GetBytes(sec.PrimitiveCount).CopyTo(pat, 0);
                    BitConverter.GetBytes(sec.StartIndex).CopyTo(pat, 4);
                    BitConverter.GetBytes(sec.VertexOffset).CopyTo(pat, 8);
                    BitConverter.GetBytes(sec.VertexCount).CopyTo(pat, 12);
                    int hit = -1;
                    for (int i = 0; i + 16 <= data.Length; i += 4)
                    {
                        bool ok = true;
                        for (int k = 0; k < 16; k++) if (data[i + k] != pat[k]) { ok = false; break; }
                        if (ok) { hit = i; break; }
                    }
                    if (hit < 0) { missed++; continue; }
                    data[hit] = 0; data[hit + 1] = 0; data[hit + 2] = 0; data[hit + 3] = 0;
                    nsec++;
                }
                foreach (ShaderBlockDepot depot in depots)
                {
                    ShaderBlockEntry sbe = depot.GetSectionEntry(li);
                    if (sbe == null) continue;
                    for (int i = 0; i < lod.Sections.Count; i++)
                    {
                        MeshParamDbBlock mp = sbe.GetMeshParams(i);
                        if (mp == null) continue;
                        mp.SetParameterValue("!primitiveCount", (uint)0);
                        mp.IsModified = true;
                    }
                }
            }
            // safety check: the patched res must still load and every section must be empty
            MeshSet check = new MeshSet(new MemoryStream(data), App.AssetManager, res.ResMeta);
            int still = 0;
            foreach (MeshSetLod lod in check.Lods) foreach (MeshSetSection sec in lod.Sections) if (sec.PrimitiveCount != 0) still++;
            if (missed > 0 || still > 0)
            {
                MessageBox.Show("Speck aborted, nothing changed: " + missed + " section(s) not found, " + still + " still visible.", "SG Speck mesh");
                return;
            }
            foreach (ShaderBlockDepot depot in depots)
            {
                App.AssetManager.ModifyRes(depot.ResourceId, depot);
                res.LinkAsset(App.AssetManager.GetResEntry(depot.ResourceId));
            }
            App.AssetManager.ModifyRes(rid, data, res.ResMeta);
            entry.LinkAsset(res);
            string msg = string.Format("Specked {0}: {1} LODs, {2} sections hidden, {3} shader block file(s) updated.", entry.Filename, ms.Lods.Count, nsec, depots.Count);
            App.Logger.Log("[SG] " + msg);
            MessageBox.Show(msg + "\n\nSave the project, then check in game.", "SG Speck mesh");
        }

        static void RevertMesh()
        {
            EbxAssetEntry entry = App.SelectedAsset;
            if (entry == null) return;
            if (MessageBox.Show("Revert " + entry.Name + " and its res, chunks and shader blocks to vanilla?", "SG Revert mesh", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            int n = 0;
            EbxAsset asset = App.AssetManager.GetEbx(entry);
            ResAssetEntry res = App.AssetManager.GetResEntry(MeshResId(asset));
            List<AssetEntry> all = new List<AssetEntry>();
            try
            {
                MeshSet ms = new MeshSet(App.AssetManager.GetRes(res), App.AssetManager, res.ResMeta);
                foreach (MeshSetLod lod in ms.Lods)
                    if (lod.ChunkId != Guid.Empty) { ChunkAssetEntry c = App.AssetManager.GetChunkEntry(lod.ChunkId); if (c != null) all.Add(c); }
            }
            catch (Exception) { }
            foreach (AssetEntry la in res.LinkedAssets) if (!all.Contains(la)) all.Add(la);
            all.AddRange(DepotEntries(entry).Cast<AssetEntry>());
            all.Add(res);
            all.Add(entry);
            foreach (AssetEntry a in all)
                if (a.IsModified) { App.AssetManager.RevertAsset(a, false, false); n++; }
            App.Logger.Log("[SG] reverted " + n + " item(s) of " + entry.Name);
            MessageBox.Show("Reverted " + n + " item(s). Close and reopen the mesh tab to refresh.", "SG Revert mesh");
        }

        static string LogTail(int lines)
        {
            try
            {
                string t = App.Logger.LogText ?? "";
                string[] l = t.Split('\n');
                return string.Join("\n", l.Skip(Math.Max(0, l.Length - lines)).ToArray());
            }
            catch { return ""; }
        }

        static void CheckFbx()
        {
            Microsoft.Win32.OpenFileDialog ofd = new Microsoft.Win32.OpenFileDialog();
            ofd.Title = "Check FBX";
            ofd.Filter = "FBX files (*.fbx)|*.fbx";
            if (ofd.ShowDialog() != true) return;
            StringBuilder sb = new StringBuilder();
            Assembly fe = typeof(App).Assembly;
            const BindingFlags BF = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Func<string, object[], object> mk = delegate(string tn, object[] args)
            {
                return Activator.CreateInstance(fe.GetType("FrostyEditor.Fbx." + tn), BF, null, args, null);
            };
            object man = mk("FbxManager", new object[0]);
            object ios = mk("FbxIOSettings", new object[] { man, "IOSRoot" });
            R.Call(man, "SetIOSettings", ios);
            object scene = mk("FbxScene", new object[] { man, "" });
            object imp = mk("FbxImporter", new object[] { man, "" });
            bool ok = (bool)R.Call(imp, "Initialize", ofd.FileName, -1, R.Call(man, "GetIOSettings"));
            if (!ok) sb.AppendLine("Initialize FAILED: " + R.Prop(R.Prop(imp, "Status"), "ErrorString"));
            else
            {
                object[] ver = new object[] { 0, 0, 0 };
                MethodInfo gv = imp.GetType().GetMethod("GetFileVersion", BF);
                if (gv != null) { gv.Invoke(imp, ver); sb.AppendLine("FBX file version " + ver[0] + "." + ver[1] + "." + ver[2]); }
                bool ok2 = (bool)R.Call(imp, "Import", scene, false);
                if (!ok2) sb.AppendLine("Import FAILED: " + R.Prop(R.Prop(imp, "Status"), "ErrorString"));
            }
            try { ((IDisposable)imp).Dispose(); } catch { }
            int n = 0;
            object root = R.Prop(scene, "RootNode");
            foreach (object node in (IEnumerable)R.Prop(root, "Children"))
            {
                n++;
                sb.AppendLine("  root child: '" + R.Prop(node, "Name") + "'");
            }
            sb.AppendLine(n + " root nodes");
            string text = sb.ToString();
            App.Logger.Log("[SG] " + text);
            MessageBox.Show(text, "SG Check FBX");
        }

        static void DirectImport()
        {
            EbxAssetEntry entry = App.SelectedAsset;
            if (entry == null) return;
            Microsoft.Win32.OpenFileDialog ofd = new Microsoft.Win32.OpenFileDialog();
            ofd.Title = "Import FBX into " + entry.Filename;
            ofd.Filter = "FBX files (*.fbx)|*.fbx";
            if (ofd.ShowDialog() != true) return;
            string file = ofd.FileName;
            string result = null;
            FrostyEditor.Windows.FrostyTaskWindow.Show("SG FBX import", entry.Filename, delegate(FrostyEditor.Windows.FrostyTaskWindow task)
            {
                try
                {
                    EbxAsset asset = App.AssetManager.GetEbx(entry);
                    ResAssetEntry res = App.AssetManager.GetResEntry(MeshResId(asset));
                    MeshSet ms = new MeshSet(App.AssetManager.GetRes(res), App.AssetManager, res.ResMeta);
                    FBXImporter imp = new FBXImporter(App.Logger);
                    imp.ImportFBX(file, ms, asset, entry, new FrostyMeshImportSettings());
                    result = "OK";
                }
                catch (Exception ex)
                {
                    Exception e = ex; while (e is TargetInvocationException && e.InnerException != null) e = e.InnerException;
                    result = e.GetType().Name + ": " + e.Message + "\n\n" + e.StackTrace;
                }
            });
            App.Logger.Log("[SG] import " + entry.Name + ": " + (result == "OK" ? "OK" : result));
            MessageBox.Show(result == "OK" ? "Import finished OK." : "Import failed:\n\n" + result + "\n\nLast log lines:\n" + LogTail(12), "SG FBX import");
        }

        static FrostyAssetEditor CurrentEditor()
        {
            Frosty.Controls.FrostyTabItem tab = tabControl.SelectedItem as Frosty.Controls.FrostyTabItem;
            return tab == null ? null : tab.Content as FrostyAssetEditor;
        }

        static void UpdateToolbar()
        {
            ItemsControl bar = R.Field(mainWindow, "editorToolbarItems") as ItemsControl;
            if (bar == null) return;
            FrostyAssetEditor ed = CurrentEditor();
            List<ToolbarItem> items = ed != null ? ed.RegisterToolbarItems() : new List<ToolbarItem>();
            if (items == null) items = new List<ToolbarItem>();
            if (ed is FrostyMeshSetEditor)
            try
            {
                items.Add(new ToolbarItem("SG Built-in Import", "Run Frosty's own (hidden) FBX importer on this mesh", null, new RelayCommand(delegate(object o) { BuiltInImport(); })));
                items.Add(new ToolbarItem("SG Mesh Info", "Show LODs, sections and vertex layout", null, new RelayCommand(delegate(object o) { MeshInfo(); })));
            }
            catch (Exception ex) { App.Logger.LogWarning("[SG] toolbar: " + ex.Message); }
            bar.ItemsSource = items;
        }

        static void BuiltInImport()
        {
            FrostyAssetEditor ed = CurrentEditor();
            if (ed == null) return;
            try { R.Call(ed, "ImportButton_Click", ed, new RoutedEventArgs()); }
            catch (Exception ex)
            {
                Exception e = ex; while (e is TargetInvocationException && e.InnerException != null) e = e.InnerException;
                MessageBox.Show(e.GetType().Name + ": " + e.Message + "\n\n" + e.StackTrace, "SG Built-in Import failed");
            }
        }

        static void MeshInfo() { FrostyAssetEditor ed = CurrentEditor(); MeshInfo(ed == null ? null : R.Field(ed, "meshSet")); }

        static void MeshInfo(object ms)
        {
            if (ms == null) { MessageBox.Show("No mesh loaded"); return; }
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("Mesh: " + R.Prop(ms, "FullName") + "   Type: " + R.Prop(ms, "Type"));
            IList lods = (IList)R.Prop(ms, "Lods");
            for (int l = 0; l < lods.Count; l++)
            {
                object lod = lods[l];
                sb.AppendLine(string.Format("LOD{0}: chunk={1} flags={2} indexSize={3} vb={4} ib={5}", l, R.Prop(lod, "ChunkId"), R.Prop(lod, "Flags"), R.Prop(lod, "IndexUnitSize"), R.Prop(lod, "VertexBufferSize"), R.Prop(lod, "IndexBufferSize")));
                IList secs = (IList)R.Prop(lod, "Sections");
                for (int s = 0; s < secs.Count; s++)
                {
                    object sec = secs[s];
                    sb.AppendLine(string.Format("   [{0}] '{1}' tris={2} verts={3} stride={4} bones/v={5}", s, R.Prop(sec, "Name"), R.Prop(sec, "PrimitiveCount"), R.Prop(sec, "VertexCount"), R.Prop(sec, "VertexStride"), R.Prop(sec, "BonesPerVertex")));
                    Array decls = R.Prop(sec, "GeometryDeclDesc") as Array;
                    if (decls != null && decls.Length > 0)
                    {
                        object d = decls.GetValue(0);
                        Array els = R.Prop(d, "Elements") as Array;
                        object cnt = R.Prop(d, "ElementCount");
                        int n = cnt == null ? (els == null ? 0 : els.Length) : Convert.ToInt32(cnt);
                        StringBuilder e = new StringBuilder();
                        for (int i = 0; els != null && i < n && i < els.Length; i++)
                        {
                            object el = els.GetValue(i);
                            e.Append(string.Format("{0}:{1}@{2}  ", R.Prop(el, "Usage"), R.Prop(el, "Format"), R.Prop(el, "Offset")));
                        }
                        sb.AppendLine("        layout: " + e);
                    }
                }
            }
            string text = sb.ToString();
            App.Logger.Log("[SG] " + text);
            try { Clipboard.SetText(text); } catch { }
            MessageBox.Show(text + "\n(copied to clipboard)", "SG Mesh Info");
        }
    }
}
