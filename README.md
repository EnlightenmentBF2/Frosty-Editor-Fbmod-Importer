# Fbmod Import Plugin for Frosty Editor 1.0.6.3

Loads an `.fbmod` file straight into an open Frosty Editor project, so you can view, edit and re-export a mod. Please do not steal others work, use this tool as a learning aid. The plugin also includes several read-only analysis tools and bundle helpers.

---

## Requirements
- **Frosty Editor 1.0.6.3**
- Windows with **.NET Framework 4.x**, which is already installed on Windows 10 and 11
- No Visual Studio needed

---

## Installation

The plugin comes as source code (`FbmodImportPlugin.cs`) and has to be built into a `.dll` once.

1. **Close Frosty Editor.**
2. Copy `FbmodImportPlugin.cs` **and** `build_plugins.bat` into your Frosty Editor folder, the one containing `FrostyEditor.exe`, `FrostyCore.dll` and `FrostySdk.dll`.
3. Double-click **`build_plugins.bat`**.
   - It uses the C# compiler built into Windows.
   - It builds every `*Plugin.cs` file in the folder into `Plugins\<name>.dll`.
   - Each file should show **OK**, and the window ends with **SUCCESS**.
4. Start Frosty Editor. The plugin loads automatically, and its tools appear in the **Tools** menu.

**To update:** replace the `.cs` file and run the `.bat` again.
**To uninstall:** close Frosty and delete `Plugins\FbmodImportPlugin.dll`.

### Build problems
- **"FrostyCore.dll not found":** the `.bat` isn't in the Frosty Editor folder.
- **"could not find the .NET Framework C# compiler":** install or repair .NET Framework 4.x.
- **"FAILED: FbmodImportPlugin.cs":** the error text above that line names the file and line. Make sure the file wasn't changed or cut short while copying.

---

## Importing an .fbmod

**Tools → Import .fbmod into project...**

1. **Back up first.** Use a **new, empty project** (File → New) or a **copy** of your project.
2. Choose the `.fbmod` file.
3. A **check** runs first and lists:
   - every asset in the mod and what will happen to it (MOD = changes a game asset, ADD = new asset, BUNDLE = bundle assignment only)
   - every bundle each asset goes into
   - anything that can't be matched (warnings and errors)
   Nothing has changed at this point.
4. Press **Import** to load it into the project.
5. Save the project. You now have an `.fbproject` you can edit and export as a normal mod.

### Why it does this inside Frosty
An `.fbmod` stores some information in a form only the loaded game can decode. Because the plugin runs inside Frosty with the game loaded, it can rebuild all of it:
- **Bundle assignments.** These are stored as hash numbers and are matched back to real bundle names. Without this, new assets end up in no bundle and the game crashes at startup.
- **New bundles** the mod creates are recreated.
- **New assets** get their real type instead of "UnknownAsset".
- **Merge data** (for example localized strings) goes through the same handlers the Mod Manager uses, so it exports again normally. If a needed handler plugin isn't installed, that data is skipped and reported.
- **Legacy files** are rebuilt.
- **Mod details** can optionally be copied into the project's mod settings: title, author, description, icon and screenshots.

> **Important:** if the mod changes an asset you have already edited in the open project, the import **replaces your edit**. The check marks these lines with "replaces your edit". That's why importing into an empty project or a copy is recommended.

---

## Other tools in the Tools menu

### Import bundle assignments from .fbmod...
Copies **only** the bundle assignments from a mod, for bundles whose name contains the text you enter (for example `/modename`). No asset data is copied.

### Copy one mode's changes from .fbmod...
Imports only what the mod changed or added in bundles whose name contains your filter text, plus the new assets those need.
- Assets you've edited yourself are **never replaced**. They're listed as **KEEP**.
- Use this on a **copy** of your project.

### Export all changes (vs vanilla)... (read-only)
Writes a folder containing:
- `changes_index.txt`: every changed asset marked **NEW**, **EDITED** or **BUNDLE ONLY**, the added bundles, and a vanilla → modded list of changed fields
- `modded\<path>.xml` and `vanilla\<path>.xml` for side-by-side comparison

This is the best way to document or share exactly what a project contains.
Note: object lists that were only reordered can show many "changed" lines, so compare the two XML files for the real difference.

### Export bundle contents list... (read-only)
Lists every asset in the bundles whose name contains your filter text, with each one's state (game, added to bundle, new, modified). This is useful for comparing two projects.

### Find game-mode lists...
Finds every game-mode inclusion list (InclusionSetting, Setting = GameMode) in your changed or added assets that contains any of the modes you enter, and reports whether each one already has your **target mode**.
- You can optionally scan unchanged game assets by path too, which is slower.
- An optional tick box **adds** the target mode to every list that lacks it. Use this only in a test copy.

### Find a value in assets... (read-only)
Finds every field whose value equals a number, `0x` hex value, text, or object GUID (to see what references an object).
- You choose which game assets to scan by path, for example `Gameplay`.
- An optional field-name filter narrows the search, for example `Cost`.
- It can also scan every asset your project changed or added.

### Add assets to bundles...
Adds the named assets (one per line) to a bundle. You can match the bundle name exactly, or match every bundle that contains the text.
- Asset content isn't changed, and the result list is copied to the clipboard.
- There's **no "remove from bundle"**. Reverting an asset removes its bundle additions but also discards its edits, so re-import any edits afterwards.

### Fill mesh variation databases... (advanced, use with care)
Adds missing entries to the MeshVariationDb of matching sub-levels, copied from other MeshVariationDbs, with an optional pass for character outfits.
> **Warning:** a wrongly filled entry can crash the game, for example when quitting a level. Only use this if you know the level needs it, test straight away, and **revert the MeshVariationDb** if anything goes wrong.

---

## Tips
- **Always back up** your `.fbproject` before importing or using any tool that changes assets.
- Run the **check** and read the warnings before pressing Import.
- After exporting a mod from an imported project, test it in game before sharing.
- If a tool shows an error, it gives the details in a message box. Close Frosty and reopen the project before trying again.
