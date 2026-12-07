// MovieTextureToolsPlugin.cs
// Frosty Editor 1.0.6.3 - simple MovieTexture2Asset import/export helper.
//
// Functionally replaces the important part of the old MovieTexture2Asset editor:
//   * Export the ChunkGuid payload to .webm
//   * Import a .webm over that same chunk
//   * Update ChunkSize to the imported file size
//
// No VLC, no custom asset editor, no DuplicationPluginInjectorPlugin required.
// Designed to compile with the user's existing build_plugins.bat.
//
// C# 5 / .NET Framework compatible.

using System;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Media;

using Frosty.Core;
using Frosty.Core.Attributes;
using Frosty.Core.Controls;
using FrostySdk.Ebx;
using FrostySdk.Managers;

using MovieTextureToolsPlugin;

[assembly: PluginDisplayName("Movie Texture Tools")]
[assembly: PluginAuthor("Custom")]
[assembly: PluginVersion("1.0.0.0")]

[assembly: RegisterMenuExtension(typeof(MovieExportMenuExtension))]
[assembly: RegisterMenuExtension(typeof(MovieImportMenuExtension))]
[assembly: RegisterDataExplorerContextMenu(typeof(MovieExportContextMenu))]
[assembly: RegisterDataExplorerContextMenu(typeof(MovieImportContextMenu))]

namespace MovieTextureToolsPlugin
{
    internal static class MovieTools
    {
        private static ImageSource LoadIcon(string uri)
        {
            try
            {
                return new ImageSourceConverter().ConvertFromString(uri) as ImageSource;
            }
            catch
            {
                return null;
            }
        }

        public static ImageSource ExportIcon
        {
            get { return LoadIcon("pack://application:,,,/FrostyEditor;component/Images/Export.png"); }
        }

        public static ImageSource ImportIcon
        {
            get { return LoadIcon("pack://application:,,,/FrostyEditor;component/Images/Import.png"); }
        }

        private static bool TryGetSelectedMovie(out EbxAssetEntry entry, out EbxAsset asset,
                                                out object root, out Guid chunkGuid,
                                                out PropertyInfo chunkSizeProperty)
        {
            entry = App.SelectedAsset as EbxAssetEntry;
            asset = null;
            root = null;
            chunkGuid = Guid.Empty;
            chunkSizeProperty = null;

            if (entry == null)
            {
                MessageBox.Show("Select a MovieTexture2Asset first.",
                                "Movie Texture Tools",
                                MessageBoxButton.OK,
                                MessageBoxImage.Information);
                return false;
            }

            try
            {
                asset = App.AssetManager.GetEbx(entry);
                if (asset == null)
                    throw new InvalidOperationException("Frosty could not load the selected EBX asset.");

                PropertyInfo rootProp = asset.GetType().GetProperty(
                    "RootObject", BindingFlags.Public | BindingFlags.Instance);

                if (rootProp == null)
                    throw new InvalidOperationException("The selected EBX asset has no RootObject property.");

                root = rootProp.GetValue(asset, null);
                if (root == null)
                    throw new InvalidOperationException("The selected EBX asset has no root object.");

                string rootType = root.GetType().Name;
                if (!string.Equals(rootType, "MovieTexture2Asset", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(rootType, "MovieTextureAsset", StringComparison.OrdinalIgnoreCase))
                {
                    MessageBox.Show(
                        "The selected asset is '" + rootType + "', not a MovieTexture2Asset.\n\n" +
                        "Select UI/Video/Logos/Logos_Start_01 (or another movie asset) and try again.",
                        "Movie Texture Tools",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                    return false;
                }

                PropertyInfo guidProp = root.GetType().GetProperty(
                    "ChunkGuid", BindingFlags.Public | BindingFlags.Instance);

                chunkSizeProperty = root.GetType().GetProperty(
                    "ChunkSize", BindingFlags.Public | BindingFlags.Instance);

                if (guidProp == null)
                    throw new InvalidOperationException(
                        "This movie asset does not expose a ChunkGuid property.");

                object guidValue = guidProp.GetValue(root, null);
                if (guidValue == null || !Guid.TryParse(guidValue.ToString(), out chunkGuid))
                    throw new InvalidOperationException(
                        "Could not read ChunkGuid from the selected movie asset.");

                if (chunkGuid == Guid.Empty)
                    throw new InvalidOperationException(
                        "The selected movie asset has an empty ChunkGuid.");

                return true;
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not read movie asset:\n\n" + ex.Message,
                                "Movie Texture Tools",
                                MessageBoxButton.OK,
                                MessageBoxImage.Error);
                return false;
            }
        }

        public static void ExportSelected()
        {
            EbxAssetEntry entry;
            EbxAsset asset;
            object root;
            Guid chunkGuid;
            PropertyInfo chunkSizeProperty;

            if (!TryGetSelectedMovie(out entry, out asset, out root,
                                     out chunkGuid, out chunkSizeProperty))
                return;

            ChunkAssetEntry chunkEntry = App.AssetManager.GetChunkEntry(chunkGuid);
            if (chunkEntry == null)
            {
                MessageBox.Show("Frosty could not find chunk:\n" + chunkGuid,
                                "Movie Texture Tools",
                                MessageBoxButton.OK,
                                MessageBoxImage.Error);
                return;
            }

            Microsoft.Win32.SaveFileDialog dialog = new Microsoft.Win32.SaveFileDialog();
            dialog.Title = "Export Movie";
            dialog.Filter = "WebM video (*.webm)|*.webm|All files (*.*)|*.*";
            dialog.AddExtension = true;
            dialog.DefaultExt = ".webm";
            dialog.FileName = SafeMovieName(entry) + ".webm";

            if (dialog.ShowDialog() != true)
                return;

            try
            {
                using (Stream source = App.AssetManager.GetChunk(chunkEntry))
                using (FileStream destination = new FileStream(
                    dialog.FileName, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    if (source == null)
                        throw new InvalidOperationException("Frosty returned an empty chunk stream.");

                    source.CopyTo(destination);
                }

                App.Logger.Log("[Movie Texture Tools] Exported {0} -> {1}",
                               entry.Name, dialog.FileName);

                MessageBox.Show("Movie exported successfully.",
                                "Movie Texture Tools",
                                MessageBoxButton.OK,
                                MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Export failed:\n\n" + ex.Message,
                                "Movie Texture Tools",
                                MessageBoxButton.OK,
                                MessageBoxImage.Error);
            }
        }

        public static void ImportSelected()
        {
            EbxAssetEntry entry;
            EbxAsset asset;
            object root;
            Guid chunkGuid;
            PropertyInfo chunkSizeProperty;

            if (!TryGetSelectedMovie(out entry, out asset, out root,
                                     out chunkGuid, out chunkSizeProperty))
                return;

            if (chunkSizeProperty == null || !chunkSizeProperty.CanWrite)
            {
                MessageBox.Show(
                    "The selected movie asset does not expose a writable ChunkSize property.",
                    "Movie Texture Tools",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }

            Microsoft.Win32.OpenFileDialog dialog = new Microsoft.Win32.OpenFileDialog();
            dialog.Title = "Import Replacement Movie";
            dialog.Filter = "WebM video (*.webm)|*.webm|All files (*.*)|*.*";
            dialog.Multiselect = false;

            if (dialog.ShowDialog() != true)
                return;

            try
            {
                byte[] data = File.ReadAllBytes(dialog.FileName);
                if (data.Length == 0)
                    throw new InvalidDataException("The selected file is empty.");

                // WebM/Matroska normally begins with the EBML header 1A 45 DF A3.
                // Do not hard-block unusual files; ask before continuing.
                if (!LooksLikeWebM(data))
                {
                    MessageBoxResult r = MessageBox.Show(
                        "This file does not appear to begin with a normal WebM/EBML header.\n\n" +
                        "Import it anyway?",
                        "Movie Texture Tools",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning);

                    if (r != MessageBoxResult.Yes)
                        return;
                }

                ChunkAssetEntry chunkEntry = App.AssetManager.GetChunkEntry(chunkGuid);
                if (chunkEntry == null)
                    throw new InvalidOperationException(
                        "Frosty could not find chunk " + chunkGuid + ".");

                // This is the same Frosty 1.0.6.3 write path used by stock editor plugins.
                App.AssetManager.ModifyChunk(chunkEntry.Id, data);

                // Update the EBX metadata to exactly match the imported byte count.
                SetNumericProperty(chunkSizeProperty, root, data.LongLength);

                // Commit the EBX modification.
                App.AssetManager.ModifyEbx(entry.Name, asset);

                // Keep the movie EBX linked to the chunk in the exported mod.
                try { entry.LinkAsset(chunkEntry); }
                catch { /* already linked on most movie assets */ }

                try { App.EditorWindow.DataExplorer.RefreshItems(); }
                catch { }

                App.Logger.Log(
                    "[Movie Texture Tools] Imported {0} over {1}; ChunkSize={2}",
                    dialog.FileName, entry.Name, data.LongLength);

                MessageBox.Show(
                    "Movie imported successfully.\n\n" +
                    "Chunk: " + chunkGuid + "\n" +
                    "ChunkSize: " + data.LongLength + " bytes\n\n" +
                    "Close and reopen the asset if the property grid does not immediately refresh.",
                    "Movie Texture Tools",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Import failed:\n\n" + ex.Message,
                                "Movie Texture Tools",
                                MessageBoxButton.OK,
                                MessageBoxImage.Error);
            }
        }

        private static string SafeMovieName(EbxAssetEntry entry)
        {
            string name = entry != null ? entry.Filename : "movie";
            if (string.IsNullOrEmpty(name))
                name = "movie";

            foreach (char c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');

            if (name.EndsWith(".webm", StringComparison.OrdinalIgnoreCase))
                name = name.Substring(0, name.Length - 5);

            return name;
        }

        private static bool LooksLikeWebM(byte[] data)
        {
            return data != null
                && data.Length >= 4
                && data[0] == 0x1A
                && data[1] == 0x45
                && data[2] == 0xDF
                && data[3] == 0xA3;
        }

        private static void SetNumericProperty(PropertyInfo property, object target, long value)
        {
            Type t = property.PropertyType;

            if (t == typeof(uint))
                property.SetValue(target, checked((uint)value), null);
            else if (t == typeof(int))
                property.SetValue(target, checked((int)value), null);
            else if (t == typeof(ulong))
                property.SetValue(target, checked((ulong)value), null);
            else if (t == typeof(long))
                property.SetValue(target, value, null);
            else if (t == typeof(ushort))
                property.SetValue(target, checked((ushort)value), null);
            else
                property.SetValue(target, Convert.ChangeType(value, t), null);
        }
    }

    public class MovieExportMenuExtension : MenuExtension
    {
        public override string TopLevelMenuName { get { return "Tools"; } }
        public override string SubLevelMenuName { get { return "Movie Texture"; } }
        public override string MenuItemName { get { return "Export Selected Movie..."; } }
        public override ImageSource Icon { get { return MovieTools.ExportIcon; } }
        public override RelayCommand MenuItemClicked
        {
            get { return new RelayCommand(delegate(object o) { MovieTools.ExportSelected(); }); }
        }
    }

    public class MovieImportMenuExtension : MenuExtension
    {
        public override string TopLevelMenuName { get { return "Tools"; } }
        public override string SubLevelMenuName { get { return "Movie Texture"; } }
        public override string MenuItemName { get { return "Import Movie Over Selected..."; } }
        public override ImageSource Icon { get { return MovieTools.ImportIcon; } }
        public override RelayCommand MenuItemClicked
        {
            get { return new RelayCommand(delegate(object o) { MovieTools.ImportSelected(); }); }
        }
    }

    public class MovieExportContextMenu : DataExplorerContextMenuExtension
    {
        public override string ContextItemName { get { return "Movie: Export WebM..."; } }
        public override ImageSource Icon { get { return MovieTools.ExportIcon; } }
        public override RelayCommand ContextItemClicked
        {
            get { return new RelayCommand(delegate(object o) { MovieTools.ExportSelected(); }); }
        }
    }

    public class MovieImportContextMenu : DataExplorerContextMenuExtension
    {
        public override string ContextItemName { get { return "Movie: Import WebM..."; } }
        public override ImageSource Icon { get { return MovieTools.ImportIcon; } }
        public override RelayCommand ContextItemClicked
        {
            get { return new RelayCommand(delegate(object o) { MovieTools.ImportSelected(); }); }
        }
    }
}
