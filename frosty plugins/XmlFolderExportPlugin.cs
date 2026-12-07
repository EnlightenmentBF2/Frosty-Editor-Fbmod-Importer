// XmlFolderExportPlugin.cs
// Frosty Editor plugin: export a whole data explorer folder to .xml files in
// one go, instead of right-click -> Export on every asset individually.
//
//   Tools -> "Export Folder to XML..."
//   or right-click an asset -> "Export Folder to XML..."
//
// The dialog pre-fills with whichever folder you have selected in the data
// explorer tree. Every asset in scope is written with Frosty's own
// EbxXmlWriter, so the output is byte-for-byte what the built-in
// "Export EBX to XML" produces - which means XmlImportPlugin can read it
// straight back in.
//
// Options:
//   * include subfolders
//   * modified assets only
//   * type filter (e.g. TextureAsset - subclasses included)
//   * recreate the folder tree on disk, or dump everything flat
//   * skip files that already exist (fast re-runs; untick to refresh edits)
//
// Written in C# 5 so it compiles with the .NET Framework's built-in csc.exe
// (no Visual Studio needed) - see build_plugins.bat.

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

using Frosty.Core;
using Frosty.Core.Attributes;
using Frosty.Core.Windows;
using FrostySdk.IO;
using FrostySdk.Managers;

using XmlFolderExportPlugin;

[assembly: PluginDisplayName("XML Folder Export")]
[assembly: PluginAuthor("Anonymous")]
[assembly: PluginVersion("1.0.0.0")]
[assembly: RegisterMenuExtension(typeof(ExportFolderMenuExtension))]
[assembly: RegisterDataExplorerContextMenu(typeof(ExportFolderContextMenuItem))]

namespace XmlFolderExportPlugin
{
    // ------------------------------------------------------------------
    // Options + result
    // ------------------------------------------------------------------
    public class ExportOptions
    {
        public string Folder = "";              // "gameplay/weapons", "" = everything
        public bool IncludeSubfolders = true;
        public bool ModifiedOnly = false;
        public string TypeFilter = "";          // "" = all types
        public string OutputDirectory = "";
        public bool PreserveFolderStructure = true;
        public bool SkipExisting = true;
    }

    public class ExportSummary
    {
        public int Exported;
        public int Skipped;
        public int Failed;
        public bool Cancelled;
    }

    // ------------------------------------------------------------------
    // Shared helpers
    // ------------------------------------------------------------------
    public static class Util
    {
        // The folder highlighted in the data explorer tree, e.g. "gameplay/weapons".
        public static string GetSelectedExplorerPath()
        {
            try
            {
                if (App.EditorWindow == null || App.EditorWindow.DataExplorer == null)
                    return "";
                string path = App.EditorWindow.DataExplorer.SelectedPath;
                return (path == null) ? "" : path;
            }
            catch (Exception)
            {
                return "";
            }
        }

        public static bool IsInFolder(AssetEntry entry, string folder, bool includeSubfolders)
        {
            if (string.IsNullOrEmpty(folder))
                return true;

            folder = folder.Trim('/');
            string path = (entry.Path == null) ? "" : entry.Path;

            if (path.Equals(folder, StringComparison.OrdinalIgnoreCase))
                return true;

            return includeSubfolders &&
                   path.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase);
        }

        public static List<EbxAssetEntry> CollectEbx(string folder, bool includeSubfolders,
                                                     string typeFilter, bool modifiedOnly)
        {
            List<EbxAssetEntry> result = new List<EbxAssetEntry>();
            string type = (typeFilter == null) ? "" : typeFilter.Trim();

            foreach (EbxAssetEntry entry in App.AssetManager.EnumerateEbx(type, modifiedOnly))
            {
                if (IsInFolder(entry, folder, includeSubfolders))
                    result.Add(entry);
            }
            return result;
        }

        public static string SanitiseFileName(string name)
        {
            return string.Concat(name.Split(Path.GetInvalidFileNameChars()));
        }

        public static string SanitisePath(string path)
        {
            string[] parts = ((path == null) ? "" : path).Split('/');
            for (int i = 0; i < parts.Length; i++)
                parts[i] = SanitiseFileName(parts[i]);
            return string.Join("/", parts);
        }

        public static ImageSource LoadIcon(string packUri)
        {
            try
            {
                return new ImageSourceConverter().ConvertFromString(packUri) as ImageSource;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    // ------------------------------------------------------------------
    // The exporter. No UI in here.
    // ------------------------------------------------------------------
    public static class FolderExporter
    {
        // Runs on the background thread supplied by FrostyTaskWindow.
        public static ExportSummary Run(ExportOptions options, FrostyTaskWindow task, CancellationToken token)
        {
            ExportSummary summary = new ExportSummary();

            List<EbxAssetEntry> entries = Util.CollectEbx(
                options.Folder, options.IncludeSubfolders, options.TypeFilter, options.ModifiedOnly);

            for (int i = 0; i < entries.Count; i++)
            {
                if (token.IsCancellationRequested)
                {
                    summary.Cancelled = true;
                    break;
                }

                EbxAssetEntry entry = entries[i];
                if (task != null)
                    task.Update(entry.Name, (i / (double)entries.Count) * 100.0d);

                try
                {
                    string directory = ResolveDirectory(options, entry);
                    string fullPath = Path.Combine(directory,
                        Util.SanitiseFileName(entry.Filename) + ".xml");

                    if (options.SkipExisting && File.Exists(fullPath))
                    {
                        summary.Skipped++;
                        continue;
                    }

                    EbxAsset asset = App.AssetManager.GetEbx(entry);
                    if (asset == null || !asset.IsValid)
                    {
                        summary.Skipped++;
                        continue;
                    }

                    Directory.CreateDirectory(directory);

                    using (EbxXmlWriter writer = new EbxXmlWriter(
                               new FileStream(fullPath, FileMode.Create), App.AssetManager))
                    {
                        writer.WriteObjects(asset.Objects);
                    }

                    summary.Exported++;
                }
                catch (Exception ex)
                {
                    summary.Failed++;
                    App.Logger.Log("[XML Folder Export] failed {0}: {1}", entry.Name, ex.Message);
                }
            }

            return summary;
        }

        private static string ResolveDirectory(ExportOptions options, EbxAssetEntry entry)
        {
            if (!options.PreserveFolderStructure)
                return options.OutputDirectory;

            string relative = (entry.Path == null) ? "" : entry.Path;

            // exporting a subtree: don't recreate all the parent folders above it
            if (!string.IsNullOrEmpty(options.Folder) &&
                relative.StartsWith(options.Folder, StringComparison.OrdinalIgnoreCase))
            {
                relative = relative.Substring(options.Folder.Length).TrimStart('/');
            }

            if (string.IsNullOrEmpty(relative))
                return options.OutputDirectory;

            return Path.Combine(options.OutputDirectory,
                Util.SanitisePath(relative).Replace('/', Path.DirectorySeparatorChar));
        }
    }

    // ------------------------------------------------------------------
    // Options dialog, built in code (csc.exe cannot compile XAML).
    // Colours roughly match Frosty's dark theme.
    // ------------------------------------------------------------------
    public class ExportOptionsWindow : Window
    {
        private static readonly Brush WindowBg = new SolidColorBrush(Color.FromRgb(0x38, 0x38, 0x38));
        private static readonly Brush FieldBg = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x2A));
        private static readonly Brush FieldBorder = new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x55));
        private static readonly Brush TextFg = new SolidColorBrush(Color.FromRgb(0xDC, 0xDC, 0xDC));
        private static readonly Brush DimFg = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A));

        private TextBox folderBox;
        private TextBox typeBox;
        private TextBox outputBox;
        private CheckBox subfoldersBox;
        private CheckBox modifiedOnlyBox;
        private CheckBox preserveBox;
        private CheckBox skipExistingBox;
        private TextBlock countBlock;

        public ExportOptions Options;

        public ExportOptionsWindow(string initialFolder)
        {
            Title = "Export Folder to XML";
            Width = 540;
            SizeToContent = SizeToContentHeight();
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Background = WindowBg;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;

            try { Owner = Application.Current.MainWindow; }
            catch (Exception) { }

            StackPanel root = new StackPanel();
            root.Margin = new Thickness(14);

            root.Children.Add(Label("Source folder (blank = every asset)"));
            folderBox = Field((initialFolder == null) ? "" : initialFolder.Trim('/'));
            folderBox.LostFocus += delegate { RefreshCount(); };
            root.Children.Add(folderBox);

            countBlock = new TextBlock();
            countBlock.Foreground = DimFg;
            countBlock.FontSize = 11;
            countBlock.Margin = new Thickness(0, 4, 0, 0);
            root.Children.Add(countBlock);

            subfoldersBox = Check("Include subfolders", true);
            modifiedOnlyBox = Check("Modified assets only", false);
            root.Children.Add(subfoldersBox);
            root.Children.Add(modifiedOnlyBox);

            root.Children.Add(Label("Type filter (optional, e.g. TextureAsset)"));
            typeBox = Field("");
            typeBox.LostFocus += delegate { RefreshCount(); };
            root.Children.Add(typeBox);

            preserveBox = Check("Recreate folder structure on disk", true);
            skipExistingBox = Check("Skip files that already exist", true);
            root.Children.Add(preserveBox);
            root.Children.Add(skipExistingBox);

            root.Children.Add(Label("Destination folder"));

            Grid destGrid = new Grid();
            destGrid.ColumnDefinitions.Add(new ColumnDefinition());
            destGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            outputBox = Field("");
            outputBox.Margin = new Thickness(0);
            Grid.SetColumn(outputBox, 0);
            destGrid.Children.Add(outputBox);

            Button browse = new Button();
            browse.Content = "Browse...";
            browse.Width = 84;
            browse.Height = 24;
            browse.Margin = new Thickness(6, 0, 0, 0);
            browse.Click += BrowseClicked;
            Grid.SetColumn(browse, 1);
            destGrid.Children.Add(browse);

            destGrid.Margin = new Thickness(0, 0, 0, 0);
            root.Children.Add(destGrid);

            StackPanel buttons = new StackPanel();
            buttons.Orientation = Orientation.Horizontal;
            buttons.HorizontalAlignment = HorizontalAlignment.Right;
            buttons.Margin = new Thickness(0, 18, 0, 0);

            Button ok = new Button();
            ok.Content = "Export";
            ok.Width = 90;
            ok.Height = 24;
            ok.IsDefault = true;
            ok.Click += ExportClicked;
            buttons.Children.Add(ok);

            Button cancel = new Button();
            cancel.Content = "Cancel";
            cancel.Width = 90;
            cancel.Height = 24;
            cancel.Margin = new Thickness(8, 0, 0, 0);
            cancel.IsCancel = true;
            cancel.Click += delegate { DialogResult = false; Close(); };
            buttons.Children.Add(cancel);

            root.Children.Add(buttons);

            Content = root;
            RefreshCount();
        }

        private static SizeToContent SizeToContentHeight()
        {
            return SizeToContent.Height;
        }

        private TextBlock Label(string text)
        {
            TextBlock tb = new TextBlock();
            tb.Text = text;
            tb.Foreground = TextFg;
            tb.Margin = new Thickness(0, 12, 0, 4);
            return tb;
        }

        private TextBox Field(string text)
        {
            TextBox box = new TextBox();
            box.Text = text;
            box.Height = 24;
            box.Padding = new Thickness(4, 3, 0, 0);
            box.Background = FieldBg;
            box.Foreground = TextFg;
            box.BorderBrush = FieldBorder;
            box.CaretBrush = TextFg;
            return box;
        }

        private CheckBox Check(string text, bool isChecked)
        {
            CheckBox box = new CheckBox();
            box.Content = text;
            box.IsChecked = isChecked;
            box.Foreground = TextFg;
            box.Margin = new Thickness(0, 8, 0, 0);
            box.Checked += delegate { RefreshCount(); };
            box.Unchecked += delegate { RefreshCount(); };
            return box;
        }

        private void RefreshCount()
        {
            // fires while the constructor is still wiring things up
            if (countBlock == null || folderBox == null || typeBox == null ||
                subfoldersBox == null || modifiedOnlyBox == null)
                return;

            try
            {
                List<EbxAssetEntry> entries = Util.CollectEbx(
                    folderBox.Text.Trim('/'),
                    subfoldersBox.IsChecked == true,
                    typeBox.Text.Trim(),
                    modifiedOnlyBox.IsChecked == true);

                countBlock.Text = entries.Count + " asset(s) in scope";
            }
            catch (Exception ex)
            {
                countBlock.Text = "(could not count: " + ex.Message + ")";
            }
        }

        private void BrowseClicked(object sender, RoutedEventArgs e)
        {
            // No WinForms reference needed: SaveFileDialog with a dummy filename
            // is the standard trick for picking a folder from plain WPF.
            Microsoft.Win32.SaveFileDialog dialog = new Microsoft.Win32.SaveFileDialog();
            dialog.Title = "Choose a destination folder";
            dialog.FileName = "Select this folder";
            dialog.Filter = "Folder|*.thisdoesnotexist";
            dialog.CheckPathExists = true;
            dialog.OverwritePrompt = false;

            if (!string.IsNullOrEmpty(outputBox.Text))
            {
                try { dialog.InitialDirectory = outputBox.Text; }
                catch (Exception) { }
            }

            if (dialog.ShowDialog() == true)
                outputBox.Text = Path.GetDirectoryName(dialog.FileName);
        }

        private void ExportClicked(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(outputBox.Text))
            {
                MessageBox.Show("Pick a destination folder first.", "Export Folder to XML");
                return;
            }

            Options = new ExportOptions
            {
                Folder = folderBox.Text.Trim('/'),
                IncludeSubfolders = subfoldersBox.IsChecked == true,
                ModifiedOnly = modifiedOnlyBox.IsChecked == true,
                TypeFilter = typeBox.Text.Trim(),
                OutputDirectory = outputBox.Text.Trim(),
                PreserveFolderStructure = preserveBox.IsChecked == true,
                SkipExisting = skipExistingBox.IsChecked == true
            };

            DialogResult = true;
            Close();
        }
    }

    // ------------------------------------------------------------------
    // Menu entries
    // ------------------------------------------------------------------
    internal static class ExportAction
    {
        public static void Execute()
        {
            ExportOptionsWindow window = new ExportOptionsWindow(Util.GetSelectedExplorerPath());
            if (window.ShowDialog() != true)
                return;

            ExportOptions options = window.Options;
            ExportSummary summary = null;

            CancellationTokenSource cts = new CancellationTokenSource();

            FrostyTaskWindow.Show("Exporting Folder to XML", "",
                delegate(FrostyTaskWindow task)
                {
                    summary = FolderExporter.Run(options, task, cts.Token);
                },
                true,
                delegate(FrostyTaskWindow task)
                {
                    cts.Cancel();
                });

            if (summary == null)
                return;

            App.Logger.Log("[XML Folder Export] {0} exported, {1} skipped, {2} failed -> {3}",
                summary.Exported, summary.Skipped, summary.Failed, options.OutputDirectory);

            string message =
                (summary.Cancelled ? "Export cancelled." : "Export complete.") +
                "\n\nExported: " + summary.Exported +
                "\nSkipped: " + summary.Skipped +
                "\nFailed: " + summary.Failed +
                "\n\nDestination:\n" + options.OutputDirectory;

            MessageBox.Show(message, "Export Folder to XML");
        }
    }

    public class ExportFolderMenuExtension : MenuExtension
    {
        public override string TopLevelMenuName
        {
            get { return "Tools"; }
        }

        public override string SubLevelMenuName
        {
            get { return null; }
        }

        public override string MenuItemName
        {
            get { return "Export Folder to XML..."; }
        }

        public override ImageSource Icon
        {
            get
            {
                return Util.LoadIcon(
                    "pack://application:,,,/FrostyEditor;component/Images/Export.png");
            }
        }

        public override RelayCommand MenuItemClicked
        {
            get
            {
                return new RelayCommand(delegate(object o) { ExportAction.Execute(); });
            }
        }
    }

    public class ExportFolderContextMenuItem : DataExplorerContextMenuExtension
    {
        public override string ContextItemName
        {
            get { return "Export Folder to XML..."; }
        }

        public override ImageSource Icon
        {
            get
            {
                return Util.LoadIcon(
                    "pack://application:,,,/FrostyEditor;component/Images/Export.png");
            }
        }

        public override RelayCommand ContextItemClicked
        {
            get
            {
                return new RelayCommand(delegate(object o) { ExportAction.Execute(); });
            }
        }
    }
}
