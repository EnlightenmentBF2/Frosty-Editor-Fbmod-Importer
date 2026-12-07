// RefExportPlugin.cs
// Frosty Editor plugin: export the reference list for an asset to XML.
//
//   Right-click an asset -> "Export References to XML..."
//   or Tools -> "Export References to XML..."
//
// Produces one XML file describing:
//
//   <ReferencesTo>    every asset that points AT the selected asset.
//                     Each one is deep-scanned so you also get the exact
//                     property path holding the pointer, e.g.
//                       BattlepointCostSettings.BattlepointCostData
//                       PropertyConnections[7].Source
//                     That path is what tells you whether a reference is
//                     real logic or just a settings registration.
//
//   <ReferencesFrom>  everything the selected asset points at.
//
// Deep scanning is optional (it has to load every referring asset). With it
// off you still get the asset list, just without property paths.
//
// Written in C# 5 so it compiles with the .NET Framework's built-in csc.exe
// (no Visual Studio needed) - see build_plugins.bat.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Xml;

using Frosty.Core;
using Frosty.Core.Attributes;
using Frosty.Core.Windows;
using FrostySdk.Ebx;
using FrostySdk.IO;
using FrostySdk.Managers;

using RefExportPlugin;

[assembly: PluginDisplayName("Reference Export")]
[assembly: PluginAuthor("Anonymous")]
[assembly: PluginVersion("1.0.0.0")]
[assembly: RegisterMenuExtension(typeof(RefExportMenuExtension))]
[assembly: RegisterDataExplorerContextMenu(typeof(RefExportContextMenuItem))]

namespace RefExportPlugin
{
    // ------------------------------------------------------------------
    public class RefHit
    {
        public string Asset = "";
        public string Type = "";
        public string ObjectType = "";
        public string ObjectGuid = "";
        public string PropertyPath = "";
    }

    public class RefReport
    {
        public EbxAssetEntry Target;
        public List<EbxAssetEntry> ReferencesFrom = new List<EbxAssetEntry>();
        public List<EbxAssetEntry> ReferencesTo = new List<EbxAssetEntry>();
        public List<RefHit> Hits = new List<RefHit>();   // where the pointers actually sit
        public int Scanned;
        public int Failed;
        public bool Cancelled;
    }

    // ------------------------------------------------------------------
    public static class Util
    {
        public static ImageSource LoadIcon(string packUri)
        {
            try { return new ImageSourceConverter().ConvertFromString(packUri) as ImageSource; }
            catch (Exception) { return null; }
        }

        public static string GetInstanceGuid(object obj)
        {
            try
            {
                MethodInfo mi = obj.GetType().GetMethod("GetInstanceGuid");
                if (mi == null) return "";
                object g = mi.Invoke(obj, null);
                return (g == null) ? "" : g.ToString();
            }
            catch (Exception) { return ""; }
        }

        public static string SanitiseFileName(string name)
        {
            return string.Concat(name.Split(Path.GetInvalidFileNameChars()));
        }
    }

    // ------------------------------------------------------------------
    // Builds the report. No UI in here.
    // ------------------------------------------------------------------
    public class RefScanner
    {
        private Guid targetGuid;
        private RefReport report;
        private CancellationToken token;
        private string currentAsset;
        private string currentType;
        private string currentObjType;
        private string currentObjGuid;

        private static readonly Dictionary<Type, PropertyInfo[]> propertyCache =
            new Dictionary<Type, PropertyInfo[]>();

        public RefReport Run(EbxAssetEntry target, bool deepScan, FrostyTaskWindow task, CancellationToken inToken)
        {
            token = inToken;
            targetGuid = target.Guid;
            report = new RefReport();
            report.Target = target;

            // ---- what the target points at (cheap, uses the dependency list) ----
            foreach (Guid g in target.EnumerateDependencies())
            {
                EbxAssetEntry e = App.AssetManager.GetEbxEntry(g);
                if (e != null)
                    report.ReferencesFrom.Add(e);
            }

            // ---- what points at the target ----
            List<EbxAssetEntry> all = new List<EbxAssetEntry>(App.AssetManager.EnumerateEbx());
            for (int i = 0; i < all.Count; i++)
            {
                if (token.IsCancellationRequested) { report.Cancelled = true; break; }

                EbxAssetEntry entry = all[i];
                if (task != null && (i % 50) == 0)
                    task.Update(entry.Name, (i / (double)all.Count) * 100.0d);

                if (!entry.ContainsDependency(targetGuid))
                    continue;

                report.ReferencesTo.Add(entry);

                if (!deepScan)
                    continue;

                // find WHERE the pointer lives inside this asset
                report.Scanned++;
                try
                {
                    EbxAsset asset = App.AssetManager.GetEbx(entry);
                    if (asset == null || !asset.IsValid)
                        continue;

                    currentAsset = entry.Name;
                    currentType = entry.Type;

                    foreach (object obj in asset.Objects)
                    {
                        if (obj == null || token.IsCancellationRequested)
                            continue;
                        currentObjType = obj.GetType().Name;
                        currentObjGuid = Util.GetInstanceGuid(obj);
                        Walk(obj, "", 0);
                    }
                }
                catch (Exception ex)
                {
                    report.Failed++;
                    App.Logger.Log("[Ref Export] could not read {0}: {1}", entry.Name, ex.Message);
                }
            }

            return report;
        }

        private static PropertyInfo[] GetProperties(Type type)
        {
            lock (propertyCache)
            {
                PropertyInfo[] cached;
                if (propertyCache.TryGetValue(type, out cached)) return cached;
                PropertyInfo[] all = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
                List<PropertyInfo> ok = new List<PropertyInfo>();
                for (int i = 0; i < all.Length; i++)
                    if (all[i].CanRead && all[i].GetIndexParameters().Length == 0)
                        ok.Add(all[i]);
                PropertyInfo[] r = ok.ToArray();
                propertyCache[type] = r;
                return r;
            }
        }

        private void Walk(object obj, string path, int depth)
        {
            if (obj == null || depth > 12 || token.IsCancellationRequested) return;
            PropertyInfo[] props = GetProperties(obj.GetType());
            for (int i = 0; i < props.Length; i++)
            {
                object v;
                try { v = props[i].GetValue(obj, null); }
                catch (Exception) { continue; }
                WalkValue(v, string.IsNullOrEmpty(path) ? props[i].Name : path + "." + props[i].Name, depth + 1);
            }
        }

        private void WalkValue(object value, string path, int depth)
        {
            if (value == null || depth > 12 || token.IsCancellationRequested) return;

            IList list = value as IList;
            if (list != null && !(value is string))
            {
                for (int i = 0; i < list.Count; i++)
                    WalkValue(list[i], path + "[" + i + "]", depth + 1);
                return;
            }

            if (value is PointerRef)
            {
                PointerRef pr = (PointerRef)value;
                try
                {
                    if (pr.Type == PointerRefType.External && pr.External.FileGuid == targetGuid)
                    {
                        RefHit hit = new RefHit();
                        hit.Asset = currentAsset;
                        hit.Type = currentType;
                        hit.ObjectType = currentObjType;
                        hit.ObjectGuid = currentObjGuid;
                        hit.PropertyPath = path;
                        report.Hits.Add(hit);
                    }
                }
                catch (Exception) { }
                return;
            }

            Type t = value.GetType();
            if (value is string || value is CString || value is Guid || t.IsEnum ||
                t.IsPrimitive || value is decimal || value is ResourceRef ||
                value is FileRef || value is TypeRef || value is AssetClassGuid)
                return;   // leaf, can't contain a pointer

            Walk(value, path, depth);
        }
    }

    // ------------------------------------------------------------------
    public static class RefXmlWriter
    {
        public static void Write(RefReport report, string path, bool deepScan)
        {
            XmlWriterSettings settings = new XmlWriterSettings();
            settings.Indent = true;
            settings.IndentChars = "    ";

            using (XmlWriter w = XmlWriter.Create(path, settings))
            {
                w.WriteStartDocument();
                w.WriteStartElement("AssetReferences");
                w.WriteAttributeString("Asset", report.Target.Name);
                w.WriteAttributeString("Type", report.Target.Type);
                w.WriteAttributeString("Guid", report.Target.Guid.ToString());
                w.WriteAttributeString("Generated", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                w.WriteAttributeString("DeepScan", deepScan ? "True" : "False");
                if (report.Cancelled)
                    w.WriteAttributeString("Cancelled", "True");

                // ---- references TO the asset, grouped with their property paths ----
                w.WriteStartElement("ReferencesTo");
                w.WriteAttributeString("Count", report.ReferencesTo.Count.ToString(CultureInfo.InvariantCulture));
                for (int i = 0; i < report.ReferencesTo.Count; i++)
                {
                    EbxAssetEntry e = report.ReferencesTo[i];
                    w.WriteStartElement("Referrer");
                    w.WriteAttributeString("Name", e.Name);
                    w.WriteAttributeString("Type", e.Type);
                    w.WriteAttributeString("Guid", e.Guid.ToString());
                    if (e.IsModified)
                        w.WriteAttributeString("Modified", "True");

                    for (int j = 0; j < report.Hits.Count; j++)
                    {
                        RefHit h = report.Hits[j];
                        if (h.Asset != e.Name) continue;
                        w.WriteStartElement("Pointer");
                        w.WriteAttributeString("Object", h.ObjectType);
                        w.WriteAttributeString("ObjectGuid", h.ObjectGuid);
                        w.WriteAttributeString("Path", h.PropertyPath);
                        w.WriteEndElement();
                    }
                    w.WriteEndElement();
                }
                w.WriteEndElement();

                // ---- references FROM the asset ----
                w.WriteStartElement("ReferencesFrom");
                w.WriteAttributeString("Count", report.ReferencesFrom.Count.ToString(CultureInfo.InvariantCulture));
                for (int i = 0; i < report.ReferencesFrom.Count; i++)
                {
                    EbxAssetEntry e = report.ReferencesFrom[i];
                    w.WriteStartElement("Dependency");
                    w.WriteAttributeString("Name", e.Name);
                    w.WriteAttributeString("Type", e.Type);
                    w.WriteAttributeString("Guid", e.Guid.ToString());
                    if (e.IsModified)
                        w.WriteAttributeString("Modified", "True");
                    w.WriteEndElement();
                }
                w.WriteEndElement();

                w.WriteEndElement();
                w.WriteEndDocument();
            }
        }
    }

    // ------------------------------------------------------------------
    internal static class RefExportAction
    {
        public static void Execute()
        {
            EbxAssetEntry entry = App.SelectedAsset as EbxAssetEntry;
            if (entry == null)
            {
                MessageBox.Show("Select an asset in the data explorer first.", "Export References");
                return;
            }

            MessageBoxResult deep = MessageBox.Show(
                "Deep scan?\n\n" +
                "YES  - also record the exact property path holding each pointer\n" +
                "       (loads every referring asset - slower, far more useful)\n\n" +
                "NO   - just list the assets\n\n" +
                "Asset: " + entry.Name,
                "Export References", MessageBoxButton.YesNoCancel);

            if (deep == MessageBoxResult.Cancel)
                return;

            bool deepScan = (deep == MessageBoxResult.Yes);

            Microsoft.Win32.SaveFileDialog dialog = new Microsoft.Win32.SaveFileDialog();
            dialog.Title = "Save reference list";
            dialog.Filter = "XML files (*.xml)|*.xml|All files (*.*)|*.*";
            dialog.FileName = Util.SanitiseFileName(entry.Filename) + "_references.xml";
            if (dialog.ShowDialog() != true)
                return;

            RefReport report = null;
            CancellationTokenSource cts = new CancellationTokenSource();

            FrostyTaskWindow.Show("Scanning References", "",
                delegate(FrostyTaskWindow task)
                {
                    RefScanner scanner = new RefScanner();
                    report = scanner.Run(entry, deepScan, task, cts.Token);
                },
                true,
                delegate(FrostyTaskWindow task) { cts.Cancel(); });

            if (report == null)
                return;

            try
            {
                RefXmlWriter.Write(report, dialog.FileName, deepScan);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not save:\n" + ex.Message, "Export References");
                return;
            }

            string msg =
                (report.Cancelled ? "Cancelled - partial results.\n\n" : "") +
                "References to this asset: " + report.ReferencesTo.Count + "\n" +
                "References from this asset: " + report.ReferencesFrom.Count + "\n" +
                (deepScan ? "Pointer locations found: " + report.Hits.Count + "\n" : "") +
                (report.Failed > 0 ? "Unreadable assets: " + report.Failed + "\n" : "") +
                "\nSaved to:\n" + dialog.FileName;

            App.Logger.Log("[Ref Export] {0}: {1} refs to, {2} refs from",
                entry.Name, report.ReferencesTo.Count, report.ReferencesFrom.Count);

            MessageBox.Show(msg, "Export References");
        }
    }

    public class RefExportMenuExtension : MenuExtension
    {
        public override string TopLevelMenuName { get { return "Tools"; } }
        public override string SubLevelMenuName { get { return null; } }
        public override string MenuItemName { get { return "Export References to XML..."; } }
        public override ImageSource Icon
        {
            get { return Util.LoadIcon("pack://application:,,,/FrostyEditor;component/Images/Reference.png"); }
        }
        public override RelayCommand MenuItemClicked
        {
            get { return new RelayCommand(delegate(object o) { RefExportAction.Execute(); }); }
        }
    }

    public class RefExportContextMenuItem : DataExplorerContextMenuExtension
    {
        public override string ContextItemName { get { return "Export References to XML..."; } }
        public override ImageSource Icon
        {
            get { return Util.LoadIcon("pack://application:,,,/FrostyEditor;component/Images/Reference.png"); }
        }
        public override RelayCommand ContextItemClicked
        {
            get { return new RelayCommand(delegate(object o) { RefExportAction.Execute(); }); }
        }
    }
}
