# Frosty Tools Guide

These are the tools made for the Stargate / Star Wars Battlefront II mods. Every plugin is a `.cs` source file.

**Folder:** `Desktop\BF2-mymod\frosty plugins`
**Editor:** Frosty Editor **1.0.6.3**, unless a tool says otherwise. The mesh tools use **1.0.5.9**.

## How to install and run the tools in Frosty

Frosty can't load a `.cs` file directly. Each one has to be **built into a `.dll` once**, and Frosty then loads every DLL in its `Plugins` folder when it starts.

### Step 1: Build the plugins (once, and again after any change to a .cs)
1. Close Frosty Editor.
2. Copy the `*Plugin.cs` files you want, **and** `build_plugins.bat`, into your Frosty Editor 1.0.6.3 folder (the one with `FrostyEditor.exe`, `FrostyCore.dll` and `FrostySdk.dll`), i.e. `Downloads\FrostyEditor`.
3. Double-click `build_plugins.bat`. It uses the C# compiler built into Windows, so you don't need Visual Studio.
   - Each file is compiled on its own: `XmlImportSyncPlugin.cs` becomes `Plugins\XmlImportSyncPlugin.dll`, and so on.
   - Every line should say **OK**. A line saying **FAILED** shows the compiler error. Copy that text to Claude.
4. If you see "FrostyCore.dll not found", the .bat isn't in the Frosty folder.

### Step 2: Run them in Frosty
1. Start `FrostyEditor.exe` and open your project. The plugins load automatically.
2. Open the **Tools** menu at the top. Each plugin adds its item(s) there (the menu names are listed under each tool below).
3. Some tools also add a **right-click** item, on an asset in the asset list or on a folder in the folder tree (RevertFolder).
4. Most tools open a small window. Read-only tools (FindEmptySlots, AssetDiff, FindInFiles, Export all changes) never change anything. Tools that change things (XmlImportSync, RevertFolder, RevertStrings) always show a **preview or dry run** first.

### Importing a fix / step XML (the usual workflow)
1. Back up first: File > Save, then copy the `.fbproject`.
2. In the Data Explorer, find the asset at the path Claude gave you and select it.
3. Right-click it (or use Tools) and choose **Import XML (sync objects)...**, then pick the `.xml` file.
4. Check the **dry run** result. It must show 0 errors, and only then does the import go ahead.
5. Open the asset and check it in the property grid. Then File > Save.
6. If the fix needs it, export a fresh XML of the asset afterwards (for registry IDs).

### Removing or updating a plugin
- To remove one, close Frosty and delete its `.dll` from `FrostyEditor\Plugins`.
- To update one, replace the `.cs` and run `build_plugins.bat` again.

### Mesh tools (Frosty 1.0.5.9, different setup)
`StargateMeshTools` isn't a Tools-menu plugin. It's a **launcher** compiled against `FrostyEditor.exe` from **Frosty 1.0.5.9**, so `build_plugins.bat` doesn't build it.
- Start Frosty 1.0.5.9 through the launcher instead of `FrostyEditor.exe`.
- Open a mesh. The **SG: ...** buttons appear on the mesh editor's toolbar.

### Python tool
`fbmod_compare.py` runs outside Frosty, from a command prompt in its folder: `py fbmod_compare.py MOD.fbmod`. It needs `fbmod.py` in the same folder, which isn't in this folder yet.

The build uses the old C# compiler. When editing the code, don't use `=>` properties, `$"..."` strings or `?.`.

---

## Everyday tools

### XmlImportSyncPlugin.cs (main importer)
- **Menu:** Tools → *Import XML (sync objects)...*, or right-click an asset.
- Imports an XML export into an asset. It makes the asset's object list match the XML (adds missing objects, removes extra ones, replaces objects whose type changed), then writes every field.
- A **dry run always runs first**, and nothing changes unless the dry run shows 0 errors.
- This is the importer used for every step / fix file.
- Frosty gives new internal objects fresh IDs on import. Always take registry IDs from a **fresh export after import**.

### RevertFolderPlugin.cs (v1.2)
- **Menu:** right-click a **folder** in the Data Explorer → *Revert this folder to vanilla...*, or Tools → *Revert folder to vanilla...*
- Reverts every modified asset in the folder (subfolders optional) back to vanilla.
- An option also reverts the **data chunks** those assets use (videos, textures). That's what made the intro-video revert work.
- Click **Find modified assets (preview)** first. Nothing changes until you press **Revert**.
- New assets you added are never touched.

### RevertStringsPlugin.cs
- **Menu:** Tools → *Revert all localized strings to vanilla...*
- **Find changed strings (preview)** lists every string you edited. **Revert all** puts them all back.

### FindEmptySlotsPlugin.cs (read-only, safe)
- **Menu:** Tools → *Find empty slots in modified assets...*
- Scans every modified asset for empty (null) list entries, the kind of thing that crashed Tatooine Cargo and the Bespin VO.
- Compares each asset with vanilla. Anything marked **NEW** isn't in vanilla, so check it.
- **Load your project first**, otherwise it only sees vanilla.

### AssetDiffPlugin.cs (v4, read-only)
- **Menu:** right-click a modified asset → *Show Changes...*, Tools → *Show Changes...*, or Tools → *Show Changes in Project...* for every modified asset.
- Shows only the real edits, one line each, with the full property path.
- XML exports can show stale values. **The property grid is the truth.**

### FindInFilesPlugin.cs (read-only)
- **Menu:** Tools → *Find in Files...*, or right-click an asset → *Find in Folder...*
- Searches every EBX asset for text, numbers, property names, GUIDs and connections.
- **Reverse Refs** shows what points at an asset.

### XmlFolderExportPlugin.cs
- **Menu:** Tools → *Export Folder to XML...*, or right-click an asset.
- Exports a whole Data Explorer folder to `.xml` files in one go.

### RefExportPlugin.cs
- **Menu:** right-click an asset or Tools → *Export References to XML...*
- Exports an asset's reference list to XML, with property paths.

---

## Mod / bundle tools: FbmodImportPlugin.cs (v1.9)

Everything is in the **Tools** menu.

| Tool | What it does | Use it? |
|---|---|---|
| **Export all changes (vs vanilla)...** | Read-only. Writes a folder with `changes_index.txt` (every changed asset marked NEW / EDITED / BUNDLE ONLY, plus changed fields) and `modded/` and `vanilla/` XML. | **Yes.** It's the best way to show a new chat what a project contains. Zip the folder and send it. |
| **Find a value in assets...** | Finds a number, hex, text or GUID in chosen assets, with a field-name filter. | Yes |
| **Find game-mode lists...** | Finds GameMode lists that contain a mode and can add a missing mode. | Yes, carefully. Only add to shared lists. |
| **Export bundle contents list...** | Lists every asset in matching bundles (for example `/modec`) with its state. | Yes |
| **Add assets to bundles...** | Adds named assets to a bundle. There's no "remove" yet, and reverting wipes edits, so re-import afterwards. | When needed |
| **Import .fbmod into project...** | Imports a whole .fbmod. | Rarely |
| **Import bundle assignments from .fbmod...** | Copies only bundle assignments. | Rarely |
| **Copy one mode's changes from .fbmod...** | Imports a subset by bundle filter. | Rarely. It overwrote edits before. |
| **Fill mesh variation databases...** | Fills MeshVariationDb entries. | **NO.** It caused the Tatooine quit crash. |

---

## Media tools

### MovieTextureToolsPlugin.cs
- **Menu:** Tools → *Movie: Export WebM...* / *Movie: Import WebM...*, plus right-click *Export Selected Movie...* / *Import Movie Over Selected...*
- Exports a MovieTexture2Asset video to `.webm`, or imports a `.webm` over it. Used for the intro videos.

### SoundWaveImportPlugin.cs
- **Menu:** Tools → *SoundWave: Export Raw Chunk...*, and an import option on sound assets ("replace all variations" / "Import into this variation").
- Replaces SoundWave audio with a **16-bit PCM WAV** or raw EALayer3.
- **Important for voice lines:** after importing, set **StreamPool = (null)** on each voiced line, or the line plays silent.
- Import directly. Don't open the original sound first, because Frosty crashes decoding EALayer3.

### StringDictionaryPlugin.cs
- **Menu:** Tools → *String Dictionary...*
- Joins the readable `ID_` string names found in assets with an exported string list (hash → text), giving name, hash, text and usage.
- Also lists **orphans** (text that no asset names). "EWOK HUNT" shows there, which is expected.

---

## Model tools: `mesh\` (Frosty 1.0.5.9)

### StargateMeshTools_v09.cs (latest; StargateMeshTools.cs is the first v0.1)
A launcher for Frosty **1.0.5.9** that adds buttons to the mesh editor:
- **SG: Mesh Info**: LODs, sections and vertex layout of the open mesh.
- **SG: Check FBX (what Frosty sees)...**: checks an FBX before importing.
- **SG: Import FBX (built-in importer)...**: runs Frosty's own FBX importer, with a cloth option.
- **SG: Speck mesh (hide it, any mesh type)**: hides a mesh, for example the BF2 heads under your models.
- **SG: Revert mesh (res + chunks + blocks)**: fully reverts a mesh.

Use Frosty 1.0.5.9 for models only, and 1.0.6.3 for gameplay and UI.

---

## Other files

### build_plugins.bat
Compiles every `*Plugin.cs` next to it into `Plugins\*.dll`. Run it from the FrostyEditor folder (see "How to install and run").

### fbmod_compare.py
Run it with Python **before playing a new export**:
- `py fbmod_compare.py ORIGINAL.fbmod EXPORTED.fbmod`: lists what the export lost (missing assets, lost bundle assignments, lost new bundles that would crash at startup, merge data).
- `py fbmod_compare.py MOD.fbmod`: checks one mod on its own.

### Old / don't use
- **XmlImportStrictPlugin.cs**: the old importer. It can't add objects and has been replaced by XmlImportSync. After any failed import, restart Frosty.
- **XmlImportPlugin.cs** (the original, not in this folder): **DO NOT USE.** It corrupts assets.
- **Not in this folder** (not found in FrostyEditor): `fbmod.py`, `fbmod2project.py`, `fbmod_merge.py`, `fbmod_convert_gui.py`, `test_convert.py`.

---

## Golden rules
- **Back up:** File > Save, then copy the `.fbproject`. Save As crashes.
- Never delete objects inside VO logic. To silence a line, point its Wave at `Sound/VO/200ms_Silence`.
- Never edit `SpawnManager_Shared_MP` or `PF_TeamsEmptyTriggers`. Never break Supremacy, Mission Attack or Mission Defend.
- After a fix, run **FindEmptySlots** and look for anything marked NEW.
