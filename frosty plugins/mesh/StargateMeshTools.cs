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

[assembly: AssemblyTitle("Stargate Mesh Tools")]
[assembly: AssemblyFileVersion("0.1.0.0")]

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
            // Run Frosty in its own AppDomain (same trick Frosty Mesh Importer uses). The launcher is loaded
            // into it by file path, so renaming this .exe does not break anything.
            string exe = Assembly.GetExecutingAssembly().Location;
            AppDomainSetup setup = new AppDomainSetup();
            setup.ApplicationBase = Path.GetDirectoryName(exe);
            setup.ConfigurationFile = AppDomain.CurrentDomain.SetupInformation.ConfigurationFile;
            AppDomain dom = AppDomain.CreateDomain("StargateMeshTools", null, setup);
            Starter st = (Starter)dom.CreateInstanceFromAndUnwrap(exe, typeof(Starter).FullName);
            st.Run();
        }

        public class Starter : MarshalByRefObject
        {
            public void Run()
            {
                AppDomain.CurrentDomain.AssemblyResolve += delegate(object s, ResolveEventArgs e)
                {
                    string n = new AssemblyName(e.Name).Name;
                    if (n == typeof(Program).Assembly.GetName().Name) return typeof(Program).Assembly;
                    return null;
                };
                Start();
            }
        }

        internal static void Start()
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
            App.Logger.Log("[SG] Stargate Mesh Tools 0.1 loaded");
            UpdateToolbar();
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
                items.Add(new ToolbarItem("SG Built-in Import", "Run Frosty's own (hidden) FBX importer on this mesh", "Images/Import.png", new RelayCommand(delegate(object o) { BuiltInImport(); })));
                items.Add(new ToolbarItem("SG Mesh Info", "Show LODs, sections and vertex layout", "Images/Classref.png", new RelayCommand(delegate(object o) { MeshInfo(); })));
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

        static void MeshInfo()
        {
            FrostyAssetEditor ed = CurrentEditor();
            object ms = ed == null ? null : R.Field(ed, "meshSet");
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
