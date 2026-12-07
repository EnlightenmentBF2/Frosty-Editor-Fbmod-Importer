FROSTY TOOLS WE MADE (Frosty Editor 1.0.6.3 unless noted) - build each .cs with your .bat (old C# compiler)

IN THIS FOLDER
- RevertFolderPlugin.cs v1.2   Right-click a folder (or Tools menu): revert every modified asset in it to vanilla,
                               including linked video/texture chunks. Preview first. New assets never touched.
- RevertStringsPlugin.cs       Tools menu: revert all edited localized strings (preview first).
- FindEmptySlotsPlugin.cs      Tools menu, read-only: finds empty (null) list slots in modified assets.
                               "NEW" = not in vanilla = check it. Load your project before scanning.

EARLIER PLUGINS (copied from Downloads\FrostyEditor - originals left there)
- XmlImportSyncPlugin.cs       Tools > Import XML (sync objects) / right-click asset. Main importer. Dry run first.
- FbmodImportPlugin.cs v1.9    Tools menu toolbox:
     Import .fbmod into project / Import bundle assignments / Copy one mode's changes
     Fill mesh variation databases  (DON'T USE - caused the Tatooine quit crash)
     Export bundle contents list / Find game-mode lists / Find a value in assets
     Add assets to bundles / Export all changes (vs vanilla)
- AssetDiffPlugin.cs v4        Shows only real edits, one line each, with property path.
- FindInFilesPlugin.cs         Search values / property names / GUIDs / connections.
- RefExportPlugin.cs           Export an asset's reference list to XML.
- XmlFolderExportPlugin.cs     Export a whole Data Explorer folder to XML.
- StringDictionaryPlugin.cs    Lists ID_ string names vs an exported string list, finds orphans.
- XmlImportStrictPlugin.cs     Old importer - replaced by XmlImportSync.
- MovieTextureToolsPlugin.cs   Movie texture (intro video) tools.
- SoundWaveImportPlugin.cs     Sound wave import ("replace all variations"). Set StreamPool = (null) on VO lines after import.
- XmlImportPlugin.cs (original) - DO NOT USE, corrupts assets (not copied).

BUILD
- build_plugins.bat - copy of your build script. It expects to run from the FrostyEditor folder, so build there.

MODEL TOOLS (Frosty 1.0.5.9)
- mesh\StargateMeshTools_v09.cs (latest source) and StargateMeshTools.cs (v0.1). Frosty-Stargate Mesh Tools launcher: Mesh Info, Speck mesh, Revert mesh, Check FBX, Import FBX,
  Import FBX for cloth, Rebuild cloth wrapping, Cloth Info.

PYTHON TOOLS
- fbmod_compare.py (copied). Not found in FrostyEditor: fbmod.py, fbmod2project.py, fbmod_merge.py, fbmod_convert_gui.py, test_convert.py
