// FbmodImportPlugin.cs
// Frosty Editor 1.0.6.3 plugin - load an .fbmod straight into the open project.
//
//   Tools -> "Import .fbmod into project..."
//   Tools -> "Copy one mode's changes from .fbmod..."   (imports only what
//            the mod changed or added in bundles whose name contains a filter,
//            plus the new assets those need; never overwrites your own edits)
//   Tools -> "Find game-mode lists..."   (every GameMode inclusion list in
//            your edited assets that has e.g. Mode8/ModeE/ModeF, and whether
//            it has ModeC; can add ModeC to them)
//   Tools -> "Export bundle contents list..."   (lists every asset in the
//            bundles whose name contains a filter, to compare two projects)
//
// This replaces the  fbmod2project.py -> .handlers.fbmod -> fbmod_merge.py
// round trip. Import the mod, then File -> Save As to get the .fbproject.
// Exporting that project gives back a complete mod: no sidecar, no merging.
//
// ---------------------------------------------------------------------------
// WHY A SCRIPT OUTSIDE FROSTY LOSES THINGS (and this does not)
//
//   An .fbmod stores several things in a form only the loaded game can decode:
//
//   * Which BUNDLES each asset goes into: stored as hash numbers (Fnv1 of the
//     bundle name), but a project stores names. Inside Frosty every bundle of
//     the game is loaded, so each hash is matched back to its real name.
//     Without this, the NEW assets a mod adds (duplicates) end up in no bundle
//     on re-export, and the game crashes at startup.
//   * NEW BUNDLES the mod creates: the superbundle is stored as a hash (Fnv1a
//     of its name). It is matched the same way and the bundle is recreated.
//   * Game-format ebx (no type tables in the file): read with the game's own
//     type info, then saved in the project's own format. New assets get their
//     real type, not "UnknownAsset".
//   * Merge data (localization strings etc.): loaded through the same plugin
//     handler the Mod Manager uses, so it is exported again normally.
//   * Legacy files: their collector entries are rebuilt.
//   * Title, author, description, icon and screenshots: optionally copied
//     into the project's mod settings.
//
//   A CHECK always runs first. It lists every asset, every bundle each one
//   goes into, and anything that cannot be matched. Nothing changes until you
//   press Import.
//
// C# 5, single file. Builds with build_plugins.bat, which references only
// FrostyCore.dll, FrostySdk.dll and WPF.

using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

using Frosty.Core;
using Frosty.Core.Attributes;
using Frosty.Core.Legacy;
using Frosty.Core.Mod;
using FrostySdk;
using FrostySdk.Ebx;
using FrostySdk.IO;
using FrostySdk.Managers;
using FrostySdk.Resources;

using FbmodImportPlugin;

[assembly: PluginDisplayName("Import .fbmod into project")]
[assembly: PluginAuthor("Anonymous")]
[assembly: PluginVersion("1.9.0.0")]
[assembly: RegisterMenuExtension(typeof(FbmodImportMenuExtension))]
[assembly: RegisterMenuExtension(typeof(FbmodBundlesMenuExtension))]
[assembly: RegisterMenuExtension(typeof(MvdbFillMenuExtension))]
[assembly: RegisterMenuExtension(typeof(BundleListMenuExtension))]
[assembly: RegisterMenuExtension(typeof(FbmodSubsetMenuExtension))]
[assembly: RegisterMenuExtension(typeof(ModeListMenuExtension))]
[assembly: RegisterMenuExtension(typeof(ValueFinderMenuExtension))]
[assembly: RegisterMenuExtension(typeof(BundleAddMenuExtension))]
[assembly: RegisterMenuExtension(typeof(ChangeExportMenuExtension))]

namespace FbmodImportPlugin
{
    // ==================================================================
    // Hashes, exactly as FrostyHash computes them (UTF-8 bytes, seed 5381,
    // prime 33). Done here so the plugin needs no extra DLL references.
    // ==================================================================
    internal static class FbHash
    {
        public static int Fnv1(string s)
        {
            byte[] b = Encoding.UTF8.GetBytes(s);
            uint h = 5381;
            for (int i = 0; i < b.Length; i++)
                h = unchecked((h * 33) ^ b[i]);
            return unchecked((int)h);
        }

        public static int Fnv1a(string s)
        {
            byte[] b = Encoding.UTF8.GetBytes(s);
            uint h = 5381;
            for (int i = 0; i < b.Length; i++)
                h = unchecked((h ^ b[i]) * 33);
            return unchecked((int)h);
        }

        // what FrostyModWriter stores for "asset goes into bundle <name>"
        public static int Bundle(string name)
        {
            int tmp;
            if (name.Length == 8 && int.TryParse(name, NumberStyles.HexNumber, null, out tmp))
                return tmp;
            return Fnv1(name.ToLower());
        }
    }

    // ==================================================================
    // .fbmod reader (binary format v1-v6, same layout as FrostyModReader)
    // ==================================================================
    internal sealed class ModRes
    {
        public int Type;                 // 0 Embedded, 1 Ebx, 2 Res, 3 Chunk, 4 Bundle, 5 FsFile
        public int Index = -1;           // data index, -1 = no data
        public string Name = "";
        public byte[] Sha1;
        public long Size;
        public byte Flags;
        public int Handler;
        public string UserData = "";
        public readonly List<int> Bundles = new List<int>();

        public uint ResType;             // res
        public ulong ResRid;
        public byte[] ResMeta;

        public uint RangeStart, RangeEnd, LogicalOffset, LogicalSize;   // chunk
        public int H32;
        public int FirstMip = -1;

        public string BundleName = "";   // bundle
        public int SuperBundleHash;

        public bool HasData { get { return Index != -1; } }
        public bool HasHandler { get { return Handler != 0; } }
        public bool IsAdded { get { return (Flags & 0x08) != 0; } }
        public bool AddToChunkBundle { get { return (Flags & 0x02) != 0; } }
    }

    internal sealed class ModFile : IDisposable
    {
        public const ulong Magic = 0x01005954534F5246UL;

        public readonly string FilePath;
        public uint Version;
        public long DataOffset;
        public int DataCount;
        public string Profile = "";
        public int GameVersion;
        public string Title = "", Author = "", Category = "", ModVersion = "", Description = "", Link = "";
        public readonly List<ModRes> Resources = new List<ModRes>();

        private FileStream fs;
        private BinaryReader br;
        private long length;
        private readonly object sync = new object();

        public ModFile(string path)
        {
            FilePath = path;
            fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            br = new BinaryReader(fs);
            length = fs.Length;
            try { Parse(); }
            catch { Dispose(); throw; }
        }

        public void Dispose()
        {
            if (br != null) { br.Close(); br = null; }
            if (fs != null) { fs.Dispose(); fs = null; }
        }

        private void Need(long n)
        {
            if (n < 0 || fs.Position + n > length)
                throw new InvalidDataException("the file is truncated or is not an .fbmod (offset " + fs.Position + ")");
        }
        private byte U8() { Need(1); return br.ReadByte(); }
        private int I32() { Need(4); return br.ReadInt32(); }
        private uint U32() { Need(4); return br.ReadUInt32(); }
        private long I64() { Need(8); return br.ReadInt64(); }
        private ulong U64() { Need(8); return br.ReadUInt64(); }
        private byte[] Bytes(int n) { Need(n); return br.ReadBytes(n); }

        // Frosty's NativeReader: one byte = one char, until a 0 byte
        private string CStr()
        {
            StringBuilder sb = new StringBuilder();
            while (true)
            {
                byte b = U8();
                if (b == 0) return sb.ToString();
                sb.Append((char)b);
            }
        }

        private string Sized(int n)
        {
            byte[] b = Bytes(n);
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < b.Length; i++)
                if (b[i] != 0) sb.Append((char)b[i]);
            return sb.ToString();
        }

        private int Count(string what)
        {
            int n = I32();
            if (n < 0 || n > (1 << 22))
                throw new InvalidDataException("implausible " + what + " count " + n + " at offset " + (fs.Position - 4));
            return n;
        }

        private void Parse()
        {
            if (length < 32)
                throw new InvalidDataException("the file is too small to be an .fbmod");
            if (U64() != Magic)
                throw new InvalidDataException("this is not a binary .fbmod (very old mods made before Frosty 1.0.6 are not supported)");
            Version = U32();
            if (Version < 1 || Version > 6)
                throw new InvalidDataException("unsupported .fbmod format version " + Version);
            DataOffset = I64();
            DataCount = I32();
            if (DataCount < 0 || DataOffset < 0 || DataOffset + (long)DataCount * 16 > length)
                throw new InvalidDataException("the data table is out of bounds - the file is damaged");
            Profile = Sized(U8());
            GameVersion = I32();
            Title = CStr(); Author = CStr(); Category = CStr(); ModVersion = CStr(); Description = CStr();
            Link = Version >= 5 ? CStr() : "";

            int count = Count("resource");
            for (int i = 0; i < count; i++)
                Resources.Add(ReadRes());
        }

        private ModRes ReadRes()
        {
            ModRes r = new ModRes();
            r.Type = U8();
            r.Index = I32();
            if (Version > 3 || r.Index != -1)
                r.Name = CStr();
            if (r.Index != -1)
            {
                r.Sha1 = Bytes(20);
                r.Size = I64();
                r.Flags = U8();
                r.Handler = I32();
                r.UserData = Version >= 3 ? CStr() : "";
            }

            // bundle list (versions <= 3 also stored an ignored "existing bundles" list)
            if (Version <= 3 && r.Index != -1)
            {
                int n = Count("bundle");
                for (int i = 0; i < n; i++) I32();
                n = Count("bundle");
                for (int i = 0; i < n; i++) r.Bundles.Add(I32());
            }
            else if (Version > 3)
            {
                int n = Count("bundle");
                for (int i = 0; i < n; i++) r.Bundles.Add(I32());
            }

            switch (r.Type)
            {
                case 0:     // embedded (icon, screenshots)
                case 1:     // ebx
                case 5:     // fs file (Frosty 1.0.7) - skipped later
                    break;
                case 2:
                    r.ResType = U32();
                    r.ResRid = U64();
                    r.ResMeta = Bytes(Count("resMeta"));
                    break;
                case 3:
                    r.RangeStart = U32(); r.RangeEnd = U32();
                    r.LogicalOffset = U32(); r.LogicalSize = U32();
                    r.H32 = I32(); r.FirstMip = I32();
                    if (Version > 5)
                    {
                        int n = Count("superbundle id");
                        for (int i = 0; i < n; i++) I32();
                    }
                    break;
                case 4:
                    r.BundleName = CStr();
                    r.SuperBundleHash = I32();
                    break;
                default:
                    throw new InvalidDataException("unknown resource type " + r.Type + " - was this mod made with a newer Frosty?");
            }
            return r;
        }

        public byte[] GetData(ModRes r)
        {
            if (r.Index < 0) return null;
            if (r.Index >= DataCount)
                throw new InvalidDataException("data index " + r.Index + " is outside the data table");
            lock (sync)
            {
                fs.Position = DataOffset + (long)r.Index * 16;
                long off = br.ReadInt64();
                long size = br.ReadInt64();
                long start = DataOffset + (long)DataCount * 16 + off;
                if (off < 0 || size < 0 || size > int.MaxValue || start + size > length)
                    throw new InvalidDataException("the data is out of bounds - the file is damaged");
                fs.Position = start;
                return br.ReadBytes((int)size);
            }
        }

        public byte[] Embedded(string name)
        {
            foreach (ModRes r in Resources)
                if (r.Type == 0 && r.HasData && r.Name == name)
                    return GetData(r);
            return null;
        }
    }

    // ==================================================================
    // The importer. Analyze() is the check (touches nothing); Apply() does it.
    // ==================================================================
    public delegate void ProgressFn(string status, double fraction);

    public sealed class ReportLine
    {
        public string Kind;
        public string Text;
        public ReportLine(string kind, string text) { Kind = kind; Text = text; }
        public override string ToString() { return Kind.PadRight(8) + Text; }
    }

    internal sealed class FbmodImporter
    {
        public const uint LegacyHandlerHash = 0xBD9BFB65;
        private static readonly int ChunksBundleHash = FbHash.Bundle("chunks");

        public readonly ModFile Mod;
        public readonly List<ReportLine> Log = new List<ReportLine>();
        public int Errors, Warnings;
        public bool Fatal;

        public int EbxChanged, EbxAdded, EbxBundleOnly;
        public int ResChanged, ResAdded, ResBundleOnly;
        public int ChunkChanged, ChunkAdded, ChunkBundleOnly;
        public int MergeData, LegacyFiles, NewBundles, BundleRefs, BundleRefsMissing, ReplacesEdits, Linked, Skipped;

        private AssetManager am;
        private bool dry;
        private readonly Dictionary<ModRes, EbxAsset> parsedEbx = new Dictionary<ModRes, EbxAsset>();
        private readonly Dictionary<int, int> bundleByHash = new Dictionary<int, int>();
        private readonly Dictionary<int, string> plannedBundleNames = new Dictionary<int, string>();
        private readonly Dictionary<int, int> missingBundles = new Dictionary<int, int>();
        private readonly Dictionary<int, string> modBundleNames = new Dictionary<int, string>();
        private readonly List<BundleEntry> createdBundles = new List<BundleEntry>();
        private readonly HashSet<Guid> plannedEbxGuids = new HashSet<Guid>();
        private readonly HashSet<Guid> modChunkIds = new HashSet<Guid>();
        private readonly List<ResAssetEntry> touchedRes = new List<ResAssetEntry>();
        private readonly List<EbxAssetEntry> touchedEbx = new List<EbxAssetEntry>();
        private readonly List<KeyValuePair<ChunkAssetEntry, ModRes>> touchedChunks = new List<KeyValuePair<ChunkAssetEntry, ModRes>>();
        private readonly List<ModRes> legacyRecords = new List<ModRes>();
        private Dictionary<int, LegacyFileEntry> legacyByHash;

        // "bundles only" mode: copy just the bundle assignments for bundles whose
        // name contains BundleFilter (e.g. "/modec") onto assets this game has
        public bool BundlesOnly;
        public string BundleFilter = "";
        public int OnlyInMod;

        // "subset" mode: full data import, but only for records that go into a
        // bundle whose name contains BundleFilter, plus the mod's NEW assets they
        // reference. Assets this project already edited are never replaced.
        public bool Subset;
        public int KeptYours, NotInFilter, PulledIn, NoPlugin;
        private HashSet<ModRes> selected;
        private readonly HashSet<ModRes> pulled = new HashSet<ModRes>();
        public int OtherBundlesLeft, StartupLeft;
        private List<int> filterBundles;
        private static readonly string[] StartupBundleWords = { "frontend", "default_settings", "wrgameconfiguration", "loadingscreen" };
        private bool IsStartupBundle(string name)
        {
            foreach (string w in StartupBundleWords)
                if (name.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }
        private readonly List<ReportLine> selectionLog = new List<ReportLine>();
        private int selKept, selPulled, selNoPlug, selStartup;

        public FbmodImporter(ModFile mod) { Mod = mod; }

        public void Analyze(ProgressFn progress) { Run(true, progress); }
        public void Apply(ProgressFn progress) { Run(false, progress); }

        // ------------------------------------------------------------------ log
        private void Add(string kind, string type, string name, string detail)
        {
            string t = type.PadRight(7) + name;
            if (!string.IsNullOrEmpty(detail)) t += "   " + detail;
            Log.Add(new ReportLine(kind, t));
        }
        public void Error(string type, string name, string detail) { Errors++; Skipped++; Add("ERROR", type, name, detail); }
        public void Warn(string type, string name, string detail) { Warnings++; Add("WARN", type, name, detail); }

        public string Summary()
        {
            StringBuilder sb = new StringBuilder();
            if (BundlesOnly)
            {
                sb.Append("Bundle assignments only, for bundles containing \"").Append(BundleFilter).Append("\".\n");
                sb.Append("ebx: ").Append(EbxBundleOnly).Append("   res: ").Append(ResBundleOnly).Append("   chunks: ").Append(ChunkBundleOnly)
                  .Append("   bundle assignments: ").Append(BundleRefs).Append(".\n");
                sb.Append(OnlyInMod).Append(" asset(s) skipped because they only exist in that mod (its own new assets).   ");
                sb.Append(Errors).Append(" error(s), ").Append(Warnings).Append(" warning(s).");
                return sb.ToString();
            }
            if (Subset)
            {
                sb.Append("Copy one mode: records going into bundles containing \"").Append(BundleFilter).Append("\", plus ")
                  .Append(PulledIn).Append(" new asset(s) they need.   ").Append(NotInFilter).Append(" other record(s) left out.\n");
                sb.Append(KeptYours).Append(" asset(s) KEPT as your own edit (listed as KEEP).   ");
                sb.Append(OtherBundlesLeft).Append(" assignment(s) to OTHER modes' bundles left out.   ");
                if (StartupLeft > 0) sb.Append(StartupLeft).Append(" asset(s) the game loads at startup left out (listed as STARTUP).   ");
                if (NoPlugin > 0) sb.Append(NoPlugin).Append(" merge-data record(s) skipped - needed plugin not loaded (listed as NOPLUG).   ");
                sb.Append("\n");
            }
            sb.Append("ebx: ").Append(EbxChanged).Append(" changed, ").Append(EbxAdded).Append(" new, ").Append(EbxBundleOnly).Append(" bundle-only.   ");
            sb.Append("res: ").Append(ResChanged).Append(" changed, ").Append(ResAdded).Append(" new, ").Append(ResBundleOnly).Append(" bundle-only.   ");
            sb.Append("chunks: ").Append(ChunkChanged).Append(" changed, ").Append(ChunkAdded).Append(" new, ").Append(ChunkBundleOnly).Append(" bundle-only.\n");
            sb.Append("merge data (localization etc.): ").Append(MergeData).Append(".   legacy files: ").Append(LegacyFiles);
            sb.Append(".   new bundles: ").Append(NewBundles).Append(".   bundle assignments: ").Append(BundleRefs).Append(" matched");
            if (BundleRefsMissing > 0) sb.Append(", ").Append(BundleRefsMissing).Append(" NOT FOUND");
            sb.Append(".\n");
            if (ReplacesEdits > 0) sb.Append(ReplacesEdits).Append(" asset(s) already edited in this project will be replaced.   ");
            if (Linked > 0) sb.Append(Linked).Append(" asset link(s) rebuilt.   ");
            sb.Append(Errors).Append(" error(s) (skipped), ").Append(Warnings).Append(" warning(s).");
            return sb.ToString();
        }

        // ------------------------------------------------------------------ run
        private void Run(bool dryRun, ProgressFn progress)
        {
            dry = dryRun;
            am = App.AssetManager;
            Log.Clear();
            Errors = Warnings = 0; Fatal = false;
            EbxChanged = EbxAdded = EbxBundleOnly = ResChanged = ResAdded = ResBundleOnly = 0;
            ChunkChanged = ChunkAdded = ChunkBundleOnly = 0;
            MergeData = LegacyFiles = NewBundles = BundleRefs = BundleRefsMissing = ReplacesEdits = Linked = Skipped = OnlyInMod = 0;
            KeptYours = NotInFilter = PulledIn = NoPlugin = OtherBundlesLeft = StartupLeft = 0;
            bundleByHash.Clear(); plannedBundleNames.Clear(); missingBundles.Clear(); createdBundles.Clear(); modBundleNames.Clear();
            plannedEbxGuids.Clear(); modChunkIds.Clear(); touchedRes.Clear(); touchedEbx.Clear(); touchedChunks.Clear();
            legacyRecords.Clear(); legacyByHash = null;

            if (am == null) { Fatal = true; Error("mod", "", "no game is loaded in Frosty"); return; }

            // ---- header checks
            string profile = ProfilesLibrary.ProfileName ?? "";
            if (!string.Equals(Mod.Profile, profile, StringComparison.OrdinalIgnoreCase))
            {
                Fatal = true;
                Error("mod", Mod.Profile, "this mod is for a different game (Frosty has " + profile + " loaded)");
                return;
            }
            if (Mod.Version > 5)
                Warn("mod", "format v" + Mod.Version, "made with a newer Frosty (1.0.7). Per-chunk superbundle ids are not used by 1.0.6.3 and are dropped.");
            try
            {
                if (App.FileSystem != null && unchecked((uint)Mod.GameVersion) != App.FileSystem.Head)
                    Warn("mod", "game version", "the mod was exported from game version " + unchecked((uint)Mod.GameVersion)
                        + ", Frosty has " + App.FileSystem.Head + " loaded. Usually harmless; if assets fail below, this is why.");
            }
            catch (Exception) { }

            foreach (ModRes r in Mod.Resources)
                if (r.Type == 4 && !modBundleNames.ContainsKey(FbHash.Bundle(r.BundleName)))
                    modBundleNames.Add(FbHash.Bundle(r.BundleName), r.BundleName);
            foreach (ModRes r in Mod.Resources)
                if (r.Type == 3 && r.HasData && !r.HasHandler)
                {
                    Guid g;
                    if (Guid.TryParse(r.Name, out g)) modChunkIds.Add(g);
                }

            // ---- bundles: map every bundle of the game by the hash a mod uses
            int bid = 0;
            foreach (BundleEntry be in am.EnumerateBundles())
            {
                int h = FbHash.Bundle(be.Name);
                if (!bundleByHash.ContainsKey(h)) bundleByHash.Add(h, bid);
                bid++;
            }

            // ---- new bundles the mod creates
            Dictionary<int, int> sbByHash = new Dictionary<int, int>();
            Dictionary<int, string> sbNames = new Dictionary<int, string>();
            int sbi = 0;
            foreach (SuperBundleEntry sb in am.EnumerateSuperBundles())
            {
                int h = FbHash.Fnv1a(sb.Name.ToLower());
                if (!sbByHash.ContainsKey(h)) { sbByHash.Add(h, sbi); sbNames.Add(h, sb.Name); }
                sbi++;
            }
            foreach (ModRes r in Mod.Resources)
            {
                if (r.Type != 4 || BundlesOnly || Subset) continue;
                try { DoBundle(r, sbByHash, sbNames); }
                catch (Exception ex) { Error("bundle", r.BundleName, Short(ex)); }
            }

            // ---- subset selection
            if (Subset)
            {
                if (progress != null) progress("Choosing what belongs to \"" + BundleFilter + "\"...", -1);
                SelectSubset(progress);
            }

            // ---- assets
            int total = Mod.Resources.Count, done = 0, lastTick = Environment.TickCount;
            foreach (ModRes r in Mod.Resources)
            {
                done++;
                if (progress != null && Environment.TickCount - lastTick > 60)
                {
                    lastTick = Environment.TickCount;
                    progress((dry ? "Checking " : "Importing ") + done + " / " + total + "   " + r.Name, (double)done / total);
                }
                try
                {
                    if (BundlesOnly)
                    {
                        if (r.Type >= 1 && r.Type <= 3) DoBundlesOnly(r);
                        continue;
                    }
                    if (Subset && !selected.Contains(r)) continue;
                    switch (r.Type)
                    {
                        case 1: DoEbx(r); break;
                        case 2: DoRes(r); break;
                        case 3: DoChunk(r); break;
                        case 5: Warn("fsfile", r.Name, "Frosty 1.0.7 file data - 1.0.6.3 has no place for it, skipped"); break;
                    }
                }
                catch (Exception ex)
                {
                    Error(TypeName(r.Type), r.Name, Short(ex));
                }
            }

            // ---- legacy files (need their data chunks, so after chunks)
            foreach (ModRes r in legacyRecords)
            {
                try { DoLegacy(r); }
                catch (Exception ex) { Error("legacy", r.Name, Short(ex)); }
            }

            if (!dry)
            {
                if (progress != null) progress("Rebuilding asset links...", 1.0);
                try { LinkUp(); } catch (Exception ex) { Warn("links", "", "could not rebuild asset links: " + Short(ex)); }
                FixNewBundles();
            }

            if (BundlesOnly)
            {
                if (dry && BundleRefs == 0)
                    Warn("filter", BundleFilter, "no asset in this mod goes into a bundle whose name contains this text");
                return;
            }
            foreach (KeyValuePair<int, int> kv in missingBundles)
            {
                string known;
                if (modBundleNames.TryGetValue(kv.Key, out known))
                    Warn("bundle", known, kv.Value + " asset(s) go into this NEW bundle, but it could not be created (see the error above). "
                        + "Those assets will NOT be in it.");
                else
                    Warn("bundle", "0x" + kv.Key.ToString("x8"), kv.Value + " asset(s) go into this bundle, but this game has no bundle with that hash. "
                        + "Those assets will NOT be in it. (Was the mod made for a different game version?)");
            }

            if (dry && total == 0)
                Warn("mod", "", "the mod contains no resources");
        }

        // ------------------------------------------------------------------ bundles
        private void DoBundle(ModRes r, Dictionary<int, int> sbByHash, Dictionary<int, string> sbNames)
        {
            string name = r.BundleName;
            int h = FbHash.Bundle(name);
            if (bundleByHash.ContainsKey(h))
            {
                int id = bundleByHash[h];
                BundleEntry existing = id >= 0 ? am.GetBundleEntry(id) : null;
                if (existing != null && !existing.Added)
                    Warn("bundle", name, "the mod creates this bundle, but the game already has it - using the game's");
                else
                    Add("BUNDLE", "bundle", name, "already in this project - reused");
                return;
            }

            int sbId;
            if (!sbByHash.TryGetValue(r.SuperBundleHash, out sbId))
            {
                Error("bundle", name, "new bundle, but its superbundle (hash 0x" + r.SuperBundleHash.ToString("x8")
                    + ") is not in this game - not created. Assets meant for it are listed below.");
                return;
            }

            if (dry)
            {
                int pseudo = -2 - plannedBundleNames.Count;
                plannedBundleNames.Add(pseudo, name);
                bundleByHash.Add(h, pseudo);
            }
            else
            {
                BundleEntry be = am.AddBundle(name, BundleType.SharedBundle, sbId);
                createdBundles.Add(be);
                bundleByHash.Add(h, am.GetBundleId(be));
            }
            NewBundles++;
            Add("NEWBUN", "bundle", name, "in superbundle " + sbNames[r.SuperBundleHash]);
        }

        // after import: same rule the asset manager uses for the game's own bundles
        private void FixNewBundles()
        {
            foreach (BundleEntry b in createdBundles)
            {
                b.Type = BundleType.SharedBundle;
                EbxAssetEntry bp = b.Name.Length > 6 ? am.GetEbxEntry(b.Name.Remove(0, 6)) : null;
                if (bp == null) bp = am.GetEbxEntry(b.Name);
                b.Blueprint = bp;
                if (bp != null)
                {
                    b.Type = BundleType.SubLevel;
                    try
                    {
                        if (bp.Type != null && TypeLibrary.IsSubClassOf(bp.Type, "BlueprintBundle"))
                            b.Type = BundleType.BlueprintBundle;
                    }
                    catch (Exception) { }
                }
            }
        }

        private List<int> ResolveBundles(ModRes r, bool isChunk)
        {
            List<int> ids = new List<int>();
            if (Subset && pulled.Contains(r))
            {
                // a new asset needed by this mode: put it in this mode's bundles only,
                // never into the bundles the game loads at startup
                if (filterBundles == null)
                {
                    filterBundles = new List<int>();
                    foreach (BundleEntry fbe in am.EnumerateBundles())
                        if (fbe.Name.IndexOf(BundleFilter, StringComparison.OrdinalIgnoreCase) >= 0
                            && (fbe.Type == BundleType.SubLevel || fbe.Name.EndsWith(BundleFilter.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)))
                            filterBundles.Add(am.GetBundleId(fbe));
                }
                foreach (int h in r.Bundles) OtherBundlesLeft++;
                BundleRefs += filterBundles.Count;
                return new List<int>(filterBundles);
            }
            bool onlyFilter = Subset;
            foreach (int h in r.Bundles)
            {
                if (isChunk && h == ChunksBundleHash)
                    continue;   // the special chunks bundle - Frosty adds it again on export
                int id;
                if (onlyFilter)
                {
                    // copy-one-mode: never touch other modes' bundles
                    BundleEntry fb = bundleByHash.TryGetValue(h, out id) && id >= 0 ? am.GetBundleEntry(id) : null;
                    if (fb == null || fb.Name.IndexOf(BundleFilter, StringComparison.OrdinalIgnoreCase) < 0) { OtherBundlesLeft++; continue; }
                }
                if (bundleByHash.TryGetValue(h, out id))
                {
                    if (!ids.Contains(id)) ids.Add(id);
                }
                else
                {
                    int c;
                    missingBundles.TryGetValue(h, out c);
                    missingBundles[h] = c + 1;
                    BundleRefsMissing++;
                }
            }
            BundleRefs += ids.Count;
            return ids;
        }

        private string BundleName(int id)
        {
            string n;
            if (id < -1) return plannedBundleNames.TryGetValue(id, out n) ? n + " (new)" : "?";
            BundleEntry be = am.GetBundleEntry(id);
            return be != null ? be.Name : "?";
        }

        // bundles from 'ids' the entry is not in yet
        private List<int> NewFor(AssetEntry entry, List<int> ids)
        {
            List<int> o = new List<int>();
            foreach (int id in ids)
                if (entry == null || (!entry.Bundles.Contains(id) && !entry.AddedBundles.Contains(id)))
                    o.Add(id);
            return o;
        }

        private string Describe(List<int> ids, ModRes r, bool isChunk, string prefix)
        {
            StringBuilder sb = new StringBuilder();
            if (ids.Count > 0)
            {
                sb.Append(prefix);
                for (int i = 0; i < ids.Count; i++) { if (i > 0) sb.Append(", "); sb.Append(BundleName(ids[i])); }
            }
            List<string> missing = new List<string>();
            foreach (int h in r.Bundles)
            {
                if ((isChunk && h == ChunksBundleHash) || bundleByHash.ContainsKey(h)) continue;
                string known;
                missing.Add(modBundleNames.TryGetValue(h, out known) ? known : "0x" + h.ToString("x8"));
            }
            if (missing.Count > 0 && !Subset) sb.Append("   [NOT FOUND: ").Append(string.Join(", ", missing.ToArray())).Append("]");
            return sb.ToString();
        }

        private static int AddTo(AssetEntry entry, List<int> ids)
        {
            int n = 0;
            foreach (int id in ids)
            {
                if (id < 0) continue;
                if (entry.Bundles.Contains(id) || entry.AddedBundles.Contains(id)) continue;
                entry.AddedBundles.Add(id);
                n++;
            }
            return n;
        }

        // ------------------------------------------------------------------ subset
        private bool InFilter(ModRes r)
        {
            foreach (int h in r.Bundles)
            {
                int id;
                if (!bundleByHash.TryGetValue(h, out id) || id < 0) continue;
                BundleEntry be = am.GetBundleEntry(id);
                if (be != null && be.Name.IndexOf(BundleFilter, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            // a mod only stores the bundles it ADDS; the asset may already be in one
            AssetEntry e = ExistingFor(r);
            if (e != null)
                foreach (int id in e.EnumerateBundles())
                {
                    BundleEntry be = am.GetBundleEntry(id);
                    if (be != null && be.Name.IndexOf(BundleFilter, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                }
            return false;
        }

        private AssetEntry ExistingFor(ModRes r)
        {
            if (r.Type == 1) return am.GetEbxEntry(r.Name);
            if (r.Type == 2) return am.GetResEntry(r.Name);
            Guid g;
            return Guid.TryParse(r.Name, out g) ? am.GetChunkEntry(g) : null;
        }

        private EbxAsset TryParse(ModRes r)
        {
            EbxAsset a;
            if (parsedEbx.TryGetValue(r, out a)) return a;
            try { a = ParseEbx(r); } catch (Exception) { a = null; }
            if (a != null) parsedEbx[r] = a;
            return a;
        }

        private void SelectSubset(ProgressFn progress)
        {
            if (selected != null)
            {
                Log.AddRange(selectionLog);
                KeptYours = selKept; PulledIn = selPulled; NoPlugin = selNoPlug; StartupLeft = selStartup;
                RecountSubset();
                return;
            }
            selected = new HashSet<ModRes>();
            int logStart = Log.Count;
            List<ModRes> queue = new List<ModRes>();
            foreach (ModRes r in Mod.Resources)
            {
                if (r.Type < 1 || r.Type > 3) continue;
                if (!InFilter(r)) continue;
                if (Accept(r, null)) queue.Add(r);
            }

            // new assets of the mod, by file guid (only these can be missing from the game)
            Dictionary<Guid, ModRes> newByGuid = new Dictionary<Guid, ModRes>();
            int n = 0;
            foreach (ModRes r in Mod.Resources)
            {
                if (r.Type != 1 || !r.HasData || r.HasHandler) continue;
                if (am.GetEbxEntry(r.Name) != null) continue;
                if (progress != null && ++n % 50 == 0) progress("Reading new assets of the mod: " + n, -1);
                EbxAsset a = TryParse(r);
                if (a != null && !newByGuid.ContainsKey(a.FileGuid)) newByGuid.Add(a.FileGuid, r);
            }

            // pull in the mod's new assets that selected assets point at (and what those point at)
            for (int i = 0; i < queue.Count; i++)
            {
                ModRes r = queue[i];
                if (r.Type != 1 || !r.HasData || r.HasHandler) continue;
                EbxAsset a = TryParse(r);
                if (a == null) continue;
                foreach (Guid g in a.Dependencies)
                {
                    ModRes dep;
                    if (!newByGuid.TryGetValue(g, out dep) || selected.Contains(dep) || queue.Contains(dep)) continue;
                    if (am.GetEbxEntry(g) != null) continue;
                    if (Accept(dep, r.Name)) { queue.Add(dep); PulledIn++; pulled.Add(dep); }
                }
            }
            selectionLog.AddRange(Log.GetRange(logStart, Log.Count - logStart));
            selKept = KeptYours; selPulled = PulledIn; selNoPlug = NoPlugin; selStartup = StartupLeft;
            RecountSubset();
        }

        // decides one record; logs why it is left out
        private bool Accept(ModRes r, string neededBy)
        {
            string type = TypeName(r.Type);
            AssetEntry e = ExistingFor(r);
            if (r.HasData && e != null && !e.IsAdded)
            {
                foreach (int bid in e.EnumerateBundles())
                {
                    BundleEntry sbe = am.GetBundleEntry(bid);
                    if (sbe != null && IsStartupBundle(sbe.Name))
                    {
                        StartupLeft++;
                        Add("STARTUP", type, e.Name, "loaded when the game starts (" + sbe.Name + ") - left out, the mod's version could crash the game at launch");
                        return false;
                    }
                }
            }
            if (r.HasData && e != null && e.HasModifiedData && !e.IsAdded)
            {
                KeptYours++;
                Add("KEEP", type, e.Name, "you edited this asset in your project - your version is kept, the mod's is NOT copied");
                return false;
            }
            if (r.HasHandler)
            {
                bool ok = false;
                try
                {
                    if (r.Type == 1 && e != null) ok = FindEbxHandler(r, (EbxAssetEntry)e) != null;
                    else if (r.Type == 2 && e != null) ok = FindResHandler(r, (ResAssetEntry)e) != null;
                }
                catch (Exception) { }
                if (!ok)
                {
                    NoPlugin++;
                    string who = "?";
                    try { who = HandlerTypeName(Mod.GetData(r)); } catch (Exception) { }
                    Add("NOPLUG", type, r.Name, "merge data for " + ShortType(who) + " - that plugin is not loaded in your Frosty, skipped");
                    return false;
                }
            }
            selected.Add(r);
            if (neededBy != null) Add("NEEDED", type, r.Name, "new asset, pulled in because " + neededBy + " uses it");
            return true;
        }

        private void RecountSubset()
        {
            NotInFilter = 0;
            foreach (ModRes r in Mod.Resources)
                if (r.Type >= 1 && r.Type <= 3 && !selected.Contains(r)) NotInFilter++;
            NotInFilter -= KeptYours + NoPlugin + StartupLeft;
            if (NotInFilter < 0) NotInFilter = 0;
        }

        // ------------------------------------------------------------------ bundles only
        private void DoBundlesOnly(ModRes r)
        {
            List<int> ids = new List<int>();
            foreach (int h in r.Bundles)
            {
                int id;
                if (!bundleByHash.TryGetValue(h, out id) || id < 0) continue;
                BundleEntry be = am.GetBundleEntry(id);
                if (be != null && be.Name.IndexOf(BundleFilter, StringComparison.OrdinalIgnoreCase) >= 0 && !ids.Contains(id))
                    ids.Add(id);
            }
            if (ids.Count == 0) return;

            AssetEntry entry = null;
            string type = TypeName(r.Type);
            if (r.Type == 1) entry = am.GetEbxEntry(r.Name);
            else if (r.Type == 2) entry = am.GetResEntry(r.Name);
            else
            {
                Guid g;
                if (Guid.TryParse(r.Name, out g)) entry = am.GetChunkEntry(g);
            }
            if (entry == null)
            {
                OnlyInMod++;
                Add("SKIP", type, r.Name, "only exists in that mod - not in this game or project");
                return;
            }

            List<int> add = NewFor(entry, ids);
            BundleRefs += add.Count;
            if (add.Count == 0) return;
            if (!dry)
            {
                AddTo(entry, add);
                ChunkAssetEntry ce = entry as ChunkAssetEntry;
                if (ce != null && !ce.HasModifiedData)
                {
                    // the bundle's chunk list stores these; keep the mod's values
                    ce.H32 = r.H32;
                    ce.FirstMip = r.FirstMip;
                }
                entry.IsDirty = true;
            }
            if (r.Type == 1) EbxBundleOnly++; else if (r.Type == 2) ResBundleOnly++; else ChunkBundleOnly++;
            Add("BUNDLE", type, entry.Name, Describe(add, r, r.Type == 3, "+ ").Split(new string[] { "   [" }, StringSplitOptions.None)[0]);
        }

        // ------------------------------------------------------------------ ebx
        private void DoEbx(ModRes r)
        {
            EbxAssetEntry entry = am.GetEbxEntry(r.Name);
            List<int> ids = ResolveBundles(r, false);

            if (r.HasHandler)
            {
                if (entry == null) { Error("ebx", r.Name, "merge data for an asset this game does not have - skipped"); return; }
                byte[] data = Mod.GetData(r);
                string typeName = HandlerTypeName(data);
                ICustomActionHandler h = FindEbxHandler(r, entry);
                if (dry)
                    ReadModified(data, typeName);           // proves Frosty can rebuild it
                else
                {
                    ModifiedResource existing = entry.ModifiedEntry != null ? entry.ModifiedEntry.DataObject as ModifiedResource : null;
                    ModifiedAssetEntry me = new ModifiedAssetEntry();
                    me.DataObject = LoadMerge(h, existing, data, typeName);
                    me.UserData = r.UserData ?? "";
                    me.Sha1 = FrostySdk.Sha1.Zero;
                    me.IsDirty = true;
                    entry.ModifiedEntry = me;
                    AddTo(entry, ids);
                    entry.IsDirty = true;
                    entry.OnModified();                     // lets the string editor reload
                    touchedEbx.Add(entry);
                }
                MergeData++;
                Add("DATA", "ebx", entry.Name, "merge data: " + ShortType(typeName) + (h == null ? "  (no handler loaded - kept as-is)" : "")
                    + Describe(NewFor(entry, ids), r, false, "   + "));
                return;
            }

            if (r.HasData)
            {
                EbxAsset asset;
                if (!parsedEbx.TryGetValue(r, out asset))
                {
                    if (!dry) return;                       // failed in the check, already listed
                    asset = ParseEbx(r);
                    parsedEbx[r] = asset;
                }
                string type = asset.RootObject != null ? asset.RootObject.GetType().Name : "?";

                if (entry != null)
                {
                    if (!entry.IsAdded && entry.Type != null && App.PluginManager != null && App.PluginManager.GetCustomHandler(entry.Type) != null)
                    {
                        Error("ebx", entry.Name, "this " + entry.Type + " asset is normally saved as merge data by a plugin, but the mod has it as a "
                            + "plain asset. Frosty cannot export it that way - skipped.");
                        return;
                    }
                    if (asset.FileGuid != entry.Guid)
                        Warn("ebx", entry.Name, "the mod's copy has file guid " + asset.FileGuid + " but the game's asset is " + entry.Guid + " - imported as-is");
                    bool replaces = entry.HasModifiedData;
                    if (replaces) ReplacesEdits++;
                    List<int> fresh = NewFor(entry, ids);
                    if (entry.IsAdded && entry.Type != type)
                        Add("FIX", "ebx", entry.Name, "type was \"" + entry.Type + "\" in this project - set to " + type);
                    if (!dry)
                    {
                        am.ModifyEbx(entry.Name, asset);
                        entry.ModifiedEntry.UserData = r.UserData ?? "";
                        if (entry.IsAdded) entry.Type = type;   // e.g. "UnknownAsset" from an old converted project
                        AddTo(entry, ids);
                        touchedEbx.Add(entry);
                    }
                    EbxChanged++;
                    Add("MOD", "ebx", entry.Name, "(" + type + ")" + (entry.IsAdded ? "  new asset already in this project - updated" : "")
                        + (replaces && !entry.IsAdded ? "  replaces your edit" : "") + Describe(fresh, r, false, "   + "));
                    if (r.IsAdded && !entry.IsAdded)
                        Warn("ebx", entry.Name, "the mod adds this as a NEW asset, but the game already has one with this name - the game's asset is replaced instead");
                }
                else
                {
                    EbxAssetEntry byGuid = am.GetEbxEntry(asset.FileGuid);
                    if (byGuid != null)
                    {
                        Error("ebx", r.Name, "new asset, but its file guid " + asset.FileGuid + " is already used by " + byGuid.Name + " - skipped");
                        return;
                    }
                    if (plannedEbxGuids.Contains(asset.FileGuid))
                    {
                        Error("ebx", r.Name, "a second new asset with file guid " + asset.FileGuid + " - skipped");
                        return;
                    }
                    plannedEbxGuids.Add(asset.FileGuid);
                    string name = NiceName(asset, r.Name);
                    if (!dry)
                    {
                        EbxAssetEntry ne = am.AddEbx(name, asset, ids.ToArray());
                        if (ne.ModifiedEntry != null)
                        {
                            ne.ModifiedEntry.UserData = r.UserData ?? "";
                            ne.ModifiedEntry.DependentAssets.AddRange(asset.Dependencies);
                        }
                        touchedEbx.Add(ne);
                    }
                    EbxAdded++;
                    Add("ADD", "ebx", name, "(" + type + ")" + Describe(ids, r, false, "   -> "));
                    if (ids.Count == 0)
                        Warn("ebx", name, "NEW asset with no bundle - the game will not load it. Fix its bundles in Frosty before exporting.");
                    if (!r.IsAdded)
                        Warn("ebx", name, "not marked as new in the mod, but this game has no asset with this name - added as a new asset");
                }
                return;
            }

            // bundle changes only
            if (entry == null) { Warn("ebx", r.Name, "bundle change for an asset this game does not have - skipped"); Skipped++; return; }
            List<int> add = NewFor(entry, ids);
            if (!dry && AddTo(entry, ids) > 0) { entry.IsDirty = true; touchedEbx.Add(entry); }
            EbxBundleOnly++;
            Add("BUNDLE", "ebx", entry.Name, add.Count == 0 && r.Bundles.Count == ids.Count ? "already in these bundles" : Describe(add, r, false, "+ "));
        }

        private EbxAsset ParseEbx(ModRes r)
        {
            byte[] comp = Mod.GetData(r);
            byte[] raw;
            using (CasReader cr = new CasReader(new MemoryStream(comp)))
                raw = cr.Read();
            if (raw == null || raw.Length < 16)
                throw new InvalidDataException("could not decompress the asset data");
            using (EbxReader er = EbxReader.CreateReader(new MemoryStream(raw), App.FileSystem, false))
            {
                if (!er.IsValid)
                    throw new InvalidDataException("the data is not ebx in this game's format");
                EbxAsset a = er.ReadAsset<EbxAsset>();
                if (a == null || !a.IsValid)
                    throw new InvalidDataException("the asset contains no objects");
                return a;
            }
        }

        // the mod stores names in lower case; a new asset's root object usually
        // still carries its proper-case path in its Name field
        private static string NiceName(EbxAsset asset, string modName)
        {
            try
            {
                object root = asset.RootObject;
                PropertyInfo p = root.GetType().GetProperty("Name");
                if (p != null)
                {
                    object v = p.GetValue(root, null);
                    string s = v != null ? v.ToString() : null;
                    if (!string.IsNullOrEmpty(s))
                    {
                        s = s.Replace('\\', '/');
                        if (string.Equals(s, modName, StringComparison.OrdinalIgnoreCase))
                            return s;
                    }
                }
            }
            catch (Exception) { }
            return modName;
        }

        // ------------------------------------------------------------------ res
        private void DoRes(ModRes r)
        {
            ResAssetEntry entry = am.GetResEntry(r.Name);
            List<int> ids = ResolveBundles(r, false);

            if (r.HasHandler)
            {
                if (entry == null) { Error("res", r.Name, "merge data for a resource this game does not have - skipped"); return; }
                byte[] data = Mod.GetData(r);
                string typeName = HandlerTypeName(data);
                ICustomActionHandler h = FindResHandler(r, entry);
                if (dry)
                    ReadModified(data, typeName);
                else
                {
                    ModifiedResource existing = entry.ModifiedEntry != null ? entry.ModifiedEntry.DataObject as ModifiedResource : null;
                    ModifiedAssetEntry me = new ModifiedAssetEntry();
                    me.DataObject = LoadMerge(h, existing, data, typeName);
                    me.ResMeta = MetaOrNull(r.ResMeta);
                    me.UserData = r.UserData ?? "";
                    me.IsDirty = true;                      // Sha1 stays zero = "merge data" in the project file
                    entry.ModifiedEntry = me;
                    AddTo(entry, ids);
                    entry.IsDirty = true;
                    entry.OnModified();
                    touchedRes.Add(entry);
                }
                MergeData++;
                Add("DATA", "res", entry.Name, "merge data: " + ShortType(typeName) + (h == null ? "  (no handler loaded - kept as-is)" : "")
                    + Describe(NewFor(entry, ids), r, false, "   + "));
                return;
            }

            if (r.HasData)
            {
                string rtype = ResTypeName(r.ResType);
                if (entry == null)
                {
                    ResAssetEntry byRid = am.GetResEntry(r.ResRid);
                    if (byRid != null)
                    {
                        Error("res", r.Name, "new resource, but its id 0x" + r.ResRid.ToString("x16") + " is already used by " + byRid.Name + " - skipped");
                        return;
                    }
                    if (!dry)
                    {
                        byte[] data = Mod.GetData(r);
                        ResAssetEntry ne = new ResAssetEntry();
                        ne.Name = r.Name;
                        ne.ResRid = r.ResRid;
                        ne.ResType = r.ResType;
                        ne.ResMeta = Meta16(r.ResMeta);     // the project file stores exactly 16 bytes
                        am.AddRes(ne);
                        ne.ModifiedEntry = PlainData(r, data);
                        ne.ModifiedEntry.ResMeta = MetaOrNull(r.ResMeta);
                        AddTo(ne, ids);
                        ne.IsDirty = true;
                        touchedRes.Add(ne);
                    }
                    ResAdded++;
                    Add("ADD", "res", r.Name, "(" + rtype + ")" + Describe(ids, r, false, "   -> "));
                    if (ids.Count == 0)
                        Warn("res", r.Name, "NEW resource with no bundle - the game will not load it");
                }
                else
                {
                    if (!entry.IsAdded && App.PluginManager != null && App.PluginManager.GetCustomHandler((ResourceType)entry.ResType) != null)
                    {
                        Error("res", entry.Name, "this " + rtype + " resource is normally saved as merge data by a plugin, but the mod has it as plain data. "
                            + "Frosty cannot export it that way - skipped.");
                        return;
                    }
                    if (entry.ResRid != r.ResRid)
                        Warn("res", entry.Name, "the mod's resource id differs from the game's - the game's id is kept");
                    bool replaces = entry.HasModifiedData;
                    if (replaces) ReplacesEdits++;
                    List<int> fresh = NewFor(entry, ids);
                    if (!dry)
                    {
                        byte[] data = Mod.GetData(r);
                        entry.ModifiedEntry = PlainData(r, data);
                        entry.ModifiedEntry.ResMeta = MetaOrNull(r.ResMeta);
                        AddTo(entry, ids);
                        entry.IsDirty = true;
                        touchedRes.Add(entry);
                    }
                    ResChanged++;
                    Add("MOD", "res", entry.Name, "(" + rtype + ")" + (replaces ? "  replaces your edit" : "") + Describe(fresh, r, false, "   + "));
                }
                return;
            }

            if (entry == null) { Warn("res", r.Name, "bundle change for a resource this game does not have - skipped"); Skipped++; return; }
            List<int> add = NewFor(entry, ids);
            if (!dry && AddTo(entry, ids) > 0) { entry.IsDirty = true; touchedRes.Add(entry); }
            ResBundleOnly++;
            Add("BUNDLE", "res", entry.Name, add.Count == 0 && r.Bundles.Count == ids.Count ? "already in these bundles" : Describe(add, r, false, "+ "));
        }

        private static ModifiedAssetEntry PlainData(ModRes r, byte[] data)
        {
            ModifiedAssetEntry me = new ModifiedAssetEntry();
            me.Data = data;                                 // still compressed, exactly as in the mod
            me.Sha1 = Utils.GenerateSha1(data);
            me.OriginalSize = r.Size;
            me.UserData = r.UserData ?? "";
            me.IsDirty = true;
            return me;
        }

        private static byte[] Meta16(byte[] m)
        {
            byte[] o = new byte[16];
            if (m != null) Array.Copy(m, o, Math.Min(16, m.Length));
            return o;
        }

        private static byte[] MetaOrNull(byte[] m)
        {
            return (m == null || m.Length == 0) ? null : m;
        }

        // ------------------------------------------------------------------ chunks
        private void DoChunk(ModRes r)
        {
            Guid id;
            if (!Guid.TryParse(r.Name, out id)) { Error("chunk", r.Name, "the name is not a chunk id - skipped"); return; }

            if (r.HasHandler)
            {
                if (unchecked((uint)r.Handler) == LegacyHandlerHash) { legacyRecords.Add(r); return; }
                Error("chunk", r.Name, "uses an unknown handler 0x" + r.Handler.ToString("x8") + " - skipped");
                return;
            }

            ChunkAssetEntry entry = am.GetChunkEntry(id);
            List<int> ids = ResolveBundles(r, true);

            if (r.HasData)
            {
                bool isNew = entry == null;
                if (!dry)
                {
                    byte[] data = Mod.GetData(r);
                    if (isNew)
                    {
                        entry = new ChunkAssetEntry();
                        entry.Id = id;
                        entry.H32 = r.H32;
                        entry.FirstMip = r.FirstMip;
                        am.AddChunk(entry);
                    }
                    ModifiedAssetEntry me = new ModifiedAssetEntry();
                    me.Data = data;
                    me.Sha1 = Utils.GenerateSha1(data);
                    me.OriginalSize = r.Size;
                    me.LogicalOffset = r.LogicalOffset;
                    me.LogicalSize = r.LogicalSize;
                    me.RangeStart = r.RangeStart;
                    me.RangeEnd = r.RangeEnd;
                    me.FirstMip = r.FirstMip;
                    me.H32 = r.H32;
                    me.AddToChunkBundle = r.AddToChunkBundle;
                    me.UserData = r.UserData ?? "";
                    me.IsDirty = true;
                    entry.ModifiedEntry = me;
                    AddTo(entry, ids);
                    entry.IsDirty = true;
                    touchedChunks.Add(new KeyValuePair<ChunkAssetEntry, ModRes>(entry, r));
                }
                if (isNew) ChunkAdded++; else ChunkChanged++;
                Add(isNew ? "ADD" : "MOD", "chunk", r.Name, (r.AddToChunkBundle ? "(chunks bundle)" : "")
                    + Describe(isNew ? ids : NewFor(entry, ids), r, true, isNew ? "   -> " : "   + "));
                if (isNew && ids.Count == 0 && !r.AddToChunkBundle)
                    Warn("chunk", r.Name, "NEW chunk in no bundle - nothing will be able to load it");
                return;
            }

            if (entry == null) { Warn("chunk", r.Name, "bundle change for a chunk this game does not have - skipped"); Skipped++; return; }
            List<int> add = NewFor(entry, ids);
            if (!dry)
            {
                if (AddTo(entry, ids) > 0) entry.IsDirty = true;
                entry.H32 = r.H32;
                entry.FirstMip = r.FirstMip;
                touchedChunks.Add(new KeyValuePair<ChunkAssetEntry, ModRes>(entry, r));
            }
            ChunkBundleOnly++;
            Add("BUNDLE", "chunk", r.Name, add.Count == 0 && r.Bundles.Count == ids.Count ? "already in these bundles" : Describe(add, r, true, "+ "));
        }

        // ------------------------------------------------------------------ legacy
        private void DoLegacy(ModRes r)
        {
            byte[] data = Mod.GetData(r);
            if (legacyByHash == null)
            {
                legacyByHash = new Dictionary<int, LegacyFileEntry>();
                foreach (AssetEntry ae in am.EnumerateCustomAssets("legacy"))
                {
                    LegacyFileEntry lfe = ae as LegacyFileEntry;
                    if (lfe != null && !legacyByHash.ContainsKey(lfe.NameHash))
                        legacyByHash.Add(lfe.NameHash, lfe);
                }
            }

            using (BinaryReader rd = new BinaryReader(new MemoryStream(data)))
            {
                while (rd.BaseStream.Position + 52 <= rd.BaseStream.Length)
                {
                    int hash = rd.ReadInt32();
                    Guid chunkId = new Guid(rd.ReadBytes(16));
                    long offset = rd.ReadInt64();
                    long compOffset = rd.ReadInt64();
                    long compSize = rd.ReadInt64();
                    long size = rd.ReadInt64();

                    LegacyFileEntry lfe;
                    if (!legacyByHash.TryGetValue(hash, out lfe))
                    {
                        Warn("legacy", "0x" + hash.ToString("x8"), "legacy file not found in this game - skipped");
                        Skipped++;
                        continue;
                    }
                    ChunkAssetEntry ce = am.GetChunkEntry(chunkId);
                    if (ce == null && !(dry && modChunkIds.Contains(chunkId)))
                    {
                        Error("legacy", lfe.Name, "its data chunk " + chunkId + " is missing - skipped");
                        continue;
                    }
                    if (!dry)
                    {
                        foreach (LegacyFileEntry.ChunkCollectorInstance inst in lfe.CollectorInstances)
                        {
                            LegacyFileEntry.ChunkCollectorInstance m = new LegacyFileEntry.ChunkCollectorInstance();
                            m.ChunkId = chunkId;
                            m.Offset = offset;
                            m.CompressedOffset = compOffset;
                            m.CompressedSize = compSize;
                            m.Size = size;
                            inst.ModifiedEntry = m;
                        }
                        int keep = ce.ModifiedEntry != null ? ce.ModifiedEntry.H32 : ce.H32;
                        lfe.LinkAsset(ce);
                        if (ce.ModifiedEntry != null) ce.ModifiedEntry.H32 = keep; else ce.H32 = keep;
                        foreach (LegacyFileEntry.ChunkCollectorInstance inst in lfe.CollectorInstances)
                            if (inst.Entry != null) inst.Entry.LinkAsset(lfe);
                        lfe.IsDirty = true;
                    }
                    LegacyFiles++;
                    Add("LEGACY", "file", lfe.Name, "");
                }
            }
        }

        // ------------------------------------------------------------------ links
        // Frosty links an ebx to its res and a res to its chunks. A mod does not
        // store links, so they are rebuilt from names (res and ebx share a name,
        // a chunk carries the Fnv1 hash of its owner's name). Links only affect
        // what Frosty shows as modified and what Revert reverts - never the export.
        private void LinkUp()
        {
            foreach (ResAssetEntry re in touchedRes)
            {
                EbxAssetEntry ee = am.GetEbxEntry(re.Name);
                if (ee != null && !ee.LinkedAssets.Contains(re)) { ee.LinkAsset(re); Linked++; }
            }

            Dictionary<int, AssetEntry> owner = new Dictionary<int, AssetEntry>();
            foreach (ResAssetEntry re in touchedRes)
            {
                int h = FbHash.Fnv1(re.Name.ToLower());
                if (!owner.ContainsKey(h)) owner.Add(h, re);
            }
            foreach (EbxAssetEntry ee in touchedEbx)
            {
                int h = FbHash.Fnv1(ee.Name.ToLower());
                if (!owner.ContainsKey(h)) owner.Add(h, ee);
            }
            foreach (KeyValuePair<ChunkAssetEntry, ModRes> kv in touchedChunks)
            {
                ChunkAssetEntry ce = kv.Key;
                ModRes r = kv.Value;
                if (r.UserData != null && r.UserData.StartsWith("legacy;")) continue;
                AssetEntry o;
                if (!owner.TryGetValue(r.H32, out o) || o.LinkedAssets.Contains(ce)) continue;
                o.LinkAsset(ce);
                if (ce.ModifiedEntry != null) ce.ModifiedEntry.H32 = r.H32; else ce.H32 = r.H32;
                Linked++;
            }
        }

        // ------------------------------------------------------------------ merge data
        private static ICustomActionHandler FindEbxHandler(ModRes r, EbxAssetEntry entry)
        {
            if (App.PluginManager == null) return null;
            ICustomActionHandler h = App.PluginManager.GetCustomHandler(unchecked((uint)r.Handler));
            if (h == null && entry.Type != null) h = App.PluginManager.GetCustomHandler(entry.Type);
            return h;
        }

        private static ICustomActionHandler FindResHandler(ModRes r, ResAssetEntry entry)
        {
            if (App.PluginManager == null) return null;
            ICustomActionHandler h = App.PluginManager.GetCustomHandler((ResourceType)entry.ResType);
            if (h == null) h = App.PluginManager.GetCustomHandler(unchecked((uint)r.Handler));
            return h;
        }

        private static string HandlerTypeName(byte[] data)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < data.Length && data[i] != 0 && i < 512; i++) sb.Append((char)data[i]);
            return sb.ToString();
        }

        private static string ShortType(string aqn)
        {
            if (string.IsNullOrEmpty(aqn)) return "?";
            string[] parts = aqn.Split(',');
            string t = parts[0].Trim();
            int dot = t.LastIndexOf('.');
            if (dot >= 0) t = t.Substring(dot + 1);
            return parts.Length > 1 ? t + " from " + parts[1].Trim() : t;
        }

        private static ModifiedResource ReadModified(byte[] data, string typeName)
        {
            try
            {
                ModifiedResource md = ModifiedResource.Read(data);
                if (md == null) throw new InvalidDataException("empty");
                return md;
            }
            catch (Exception)
            {
                string[] parts = (typeName ?? "").Split(',');
                string plugin = parts.Length > 1 ? parts[1].Trim() : "?";
                throw new InvalidOperationException("Frosty could not load this merge data (" + ShortType(typeName)
                    + "). Is the " + plugin + " plugin in your Plugins folder?");
            }
        }

        // same call the Mod Manager makes: merges into what the project already has
        private static ModifiedResource LoadMerge(ICustomActionHandler h, ModifiedResource existing, byte[] data, string typeName)
        {
            if (h != null)
            {
                try
                {
                    ModifiedResource md = h.Load(existing, data) as ModifiedResource;
                    if (md != null) return md;
                }
                catch (Exception) { }
            }
            return ReadModified(data, typeName);
        }

        // ------------------------------------------------------------------ settings
        public void CopyModSettings(ModSettings s)
        {
            s.Title = Mod.Title ?? "";
            s.Author = Mod.Author ?? "";
            s.Category = Mod.Category ?? "";
            s.Version = Mod.ModVersion ?? "";
            s.Description = Mod.Description ?? "";
            s.Link = Mod.Link ?? "";
            byte[] icon = Mod.Embedded("Icon");
            if (icon != null && icon.Length > 0) s.Icon = icon;
            for (int i = 0; i < 4; i++)
            {
                byte[] shot = Mod.Embedded("Screenshot" + i);
                if (shot != null && shot.Length > 0) s.SetScreenshot(i, shot);
            }
        }

        // ------------------------------------------------------------------ misc
        private static string TypeName(int t)
        {
            switch (t) { case 0: return "embed"; case 1: return "ebx"; case 2: return "res"; case 3: return "chunk"; case 4: return "bundle"; default: return "?"; }
        }

        private static string ResTypeName(uint t)
        {
            string s = ((ResourceType)t).ToString();
            return s == t.ToString() ? "0x" + t.ToString("x8") : s;
        }

        private static string Short(Exception ex)
        {
            Exception e = ex;
            while (e is TargetInvocationException && e.InnerException != null) e = e.InnerException;
            return e.GetType().Name == "InvalidOperationException" || e is InvalidDataException ? e.Message : e.GetType().Name + ": " + e.Message;
        }
    }

    // ==================================================================
    // UI
    // ==================================================================
    internal static class Theme
    {
        public static readonly Brush Bg = new SolidColorBrush(Color.FromRgb(0x2D, 0x2D, 0x2D));
        public static readonly Brush Fld = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x1E));
        public static readonly Brush Fg = new SolidColorBrush(Color.FromRgb(0xDC, 0xDC, 0xDC));
        public static readonly Brush Dim = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A));
        public static readonly FontFamily Mono = new FontFamily("Consolas, Courier New, monospace");
    }

    // runs work on a background thread behind a modal progress box
    public class BusyWindow : Window
    {
        private readonly TextBlock status;
        private readonly ProgressBar bar;
        private readonly Action<ProgressFn> work;
        private bool finished;
        private Exception error;

        private BusyWindow(string title, Action<ProgressFn> work)
        {
            this.work = work;
            Title = title; Width = 560; SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize; Background = Theme.Bg;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            try { Owner = Application.Current.MainWindow; } catch (Exception) { }

            StackPanel p = new StackPanel(); p.Margin = new Thickness(16);
            status = new TextBlock(); status.Foreground = Theme.Fg; status.Text = "Starting...";
            status.TextWrapping = TextWrapping.NoWrap;
            bar = new ProgressBar(); bar.Height = 16; bar.Margin = new Thickness(0, 10, 0, 0);
            bar.Minimum = 0; bar.Maximum = 100; bar.IsIndeterminate = true;
            p.Children.Add(status); p.Children.Add(bar);
            Content = p;

            Loaded += delegate
            {
                Thread t = new Thread(Worker);
                t.IsBackground = true;
                t.Start();
            };
            Closing += delegate(object s, CancelEventArgs e) { if (!finished) e.Cancel = true; };
        }

        private void Worker()
        {
            try { work(Report); }
            catch (Exception ex) { error = ex; }
            Dispatcher.BeginInvoke(new Action(delegate { finished = true; Close(); }));
        }

        private void Report(string text, double fraction)
        {
            Dispatcher.BeginInvoke(new Action(delegate
            {
                status.Text = text;
                if (fraction >= 0) { bar.IsIndeterminate = false; bar.Value = Math.Max(0, Math.Min(100, fraction * 100)); }
            }));
        }

        public static Exception Run(string title, Action<ProgressFn> work)
        {
            BusyWindow w = new BusyWindow(title, work);
            w.ShowDialog();
            return w.error;
        }
    }

    public class ReportWindow : Window
    {
        public bool Import;
        public bool CopySettings;

        public ReportWindow(string title, string header, string summary, List<ReportLine> lines,
                            bool offerImport, bool offerCopy, bool copyDefault, string note)
        {
            Title = title; Width = 1100; Height = 700; Background = Theme.Bg;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            try { Owner = Application.Current.MainWindow; } catch (Exception) { }

            Grid root = new Grid(); root.Margin = new Thickness(10);
            RowDefinition r0 = new RowDefinition(); r0.Height = GridLength.Auto; root.RowDefinitions.Add(r0);
            root.RowDefinitions.Add(new RowDefinition());
            RowDefinition r2 = new RowDefinition(); r2.Height = GridLength.Auto; root.RowDefinitions.Add(r2);

            TextBlock head = new TextBlock(); head.Text = header; head.Foreground = Theme.Fg; head.FontFamily = Theme.Mono;
            head.TextWrapping = TextWrapping.Wrap; head.Margin = new Thickness(0, 0, 0, 8);
            Grid.SetRow(head, 0); root.Children.Add(head);

            // errors, then warnings, then everything in mod order
            List<ReportLine> ordered = lines.Where(delegate(ReportLine l) { return l.Kind == "ERROR"; })
                .Concat(lines.Where(delegate(ReportLine l) { return l.Kind == "WARN"; }))
                .Concat(lines.Where(delegate(ReportLine l) { return l.Kind != "ERROR" && l.Kind != "WARN"; }))
                .ToList();
            StringBuilder sb = new StringBuilder();
            foreach (ReportLine l in ordered) sb.Append(l.ToString()).Append("\r\n");
            string allText = sb.ToString();

            TextBox box = new TextBox(); box.IsReadOnly = true; box.Text = allText;
            box.FontFamily = Theme.Mono; box.FontSize = 12; box.Background = Theme.Fld; box.Foreground = Theme.Fg;
            box.TextWrapping = TextWrapping.NoWrap;
            box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            box.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            Grid.SetRow(box, 1); root.Children.Add(box);

            StackPanel bottom = new StackPanel(); bottom.Margin = new Thickness(0, 8, 0, 0);
            TextBlock sum = new TextBlock(); sum.Text = summary; sum.Foreground = Theme.Fg; sum.TextWrapping = TextWrapping.Wrap;
            bottom.Children.Add(sum);
            if (!string.IsNullOrEmpty(note))
            {
                TextBlock n = new TextBlock(); n.Text = note; n.Foreground = Theme.Dim; n.TextWrapping = TextWrapping.Wrap;
                n.Margin = new Thickness(0, 6, 0, 0);
                bottom.Children.Add(n);
            }

            CheckBox copy = null;
            if (offerImport && offerCopy)
            {
                copy = new CheckBox(); copy.IsChecked = copyDefault; copy.Margin = new Thickness(0, 8, 0, 0);
                TextBlock ct = new TextBlock(); ct.Foreground = Theme.Fg; ct.TextWrapping = TextWrapping.Wrap;
                ct.Text = "Also copy the mod's title, author, category, version, description, icon and screenshots into this project's mod settings";
                copy.Content = ct;
                bottom.Children.Add(copy);
            }

            StackPanel buttons = new StackPanel(); buttons.Orientation = Orientation.Horizontal;
            buttons.HorizontalAlignment = HorizontalAlignment.Right; buttons.Margin = new Thickness(0, 10, 0, 0);
            Button bcopy = new Button(); bcopy.Content = "Copy list"; bcopy.Width = 90; bcopy.Height = 24;
            bcopy.Click += delegate { try { Clipboard.SetText(header + "\r\n\r\n" + summary + "\r\n\r\n" + allText); } catch (Exception) { } };
            buttons.Children.Add(bcopy);
            if (offerImport)
            {
                Button ok = new Button(); ok.Content = "Import"; ok.Width = 90; ok.Height = 24; ok.IsDefault = true;
                ok.Margin = new Thickness(8, 0, 0, 0);
                CheckBox cb = copy;
                ok.Click += delegate
                {
                    Import = true;
                    CopySettings = cb != null && cb.IsChecked == true;
                    DialogResult = true;
                };
                buttons.Children.Add(ok);
            }
            Button close = new Button(); close.Content = offerImport ? "Cancel" : "Close"; close.Width = 90; close.Height = 24;
            close.Margin = new Thickness(8, 0, 0, 0); close.IsCancel = true;
            close.Click += delegate { Close(); };
            buttons.Children.Add(close);
            bottom.Children.Add(buttons);

            Grid.SetRow(bottom, 2); root.Children.Add(bottom);
            Content = root;
        }
    }

    // ==================================================================
    internal static class ImportAction
    {
        private const string Caption = "Import .fbmod";

        public static void Run() { Run(false, false); }
        public static void Run(bool bundlesOnly) { Run(bundlesOnly, false); }

        public static void Run(bool bundlesOnly, bool subset)
        {
            if (App.AssetManager == null) { MessageBox.Show("Load a game in Frosty first.", Caption); return; }
            string filter = "";
            if (bundlesOnly)
            {
                FilterWindow fw = new FilterWindow();
                if (fw.ShowDialog() != true || string.IsNullOrEmpty(fw.Filter)) return;
                filter = fw.Filter;
            }
            else if (subset)
            {
                FilterWindow fw = new FilterWindow("Copy one mode's changes from .fbmod",
                    "Copy everything the mod changed or added in the bundles whose name contains this text - asset data and bundle "
                    + "assignments - plus the mod's new assets those need. Assets you edited yourself are never replaced; they are "
                    + "listed as KEEP. Example: /modec  (Cargo on every map). Use it on a COPY of your project (File > Save As first).");
                if (fw.ShowDialog() != true || string.IsNullOrEmpty(fw.Filter)) return;
                filter = fw.Filter;
            }

            Microsoft.Win32.OpenFileDialog d = new Microsoft.Win32.OpenFileDialog();
            d.Filter = "Frosty mod (*.fbmod)|*.fbmod|All files (*.*)|*.*";
            d.Title = "Import .fbmod into this project";
            if (d.ShowDialog() != true) return;
            string file = Path.GetFileName(d.FileName);

            ModFile mod;
            try { mod = new ModFile(d.FileName); }
            catch (Exception ex) { MessageBox.Show("Could not read " + file + ":\n\n" + ex.Message, Caption); return; }

            try
            {
                ModSettings settings; string projectName;
                GetProject(out settings, out projectName);

                int alreadyModified = 0;
                try
                {
                    alreadyModified = App.AssetManager.EnumerateEbx(modifiedOnly: true).Count()
                        + App.AssetManager.EnumerateRes(modifiedOnly: true).Count()
                        + App.AssetManager.EnumerateChunks(modifiedOnly: true).Count();
                }
                catch (Exception) { }

                string openTab = null;
                try
                {
                    AssetEntry open = App.EditorWindow != null ? App.EditorWindow.GetOpenedAssetEntry() : null;
                    if (open != null) openTab = open.Name;
                }
                catch (Exception) { }

                FbmodImporter imp = new FbmodImporter(mod);
                imp.BundlesOnly = bundlesOnly;
                imp.Subset = subset;
                imp.BundleFilter = filter;
                Exception ex1 = BusyWindow.Run("Checking " + file, imp.Analyze);
                if (ex1 != null) { MessageBox.Show("The check failed - nothing was changed:\n\n" + ex1, Caption); return; }
                if (openTab != null)
                    imp.Warn("tab", openTab, "is open in an editor tab. Close ALL asset tabs before importing - an open tab keeps "
                        + "its own copy of the asset and overwrites the import as soon as you touch it.");

                string header = "Mod:      \"" + mod.Title + "\" by " + mod.Author + "   (version " + mod.ModVersion + ", .fbmod format v"
                    + mod.Version + ", " + mod.Resources.Count + " records)\n"
                    + "File:     " + d.FileName + "\n"
                    + "Project:  " + projectName + (alreadyModified > 0 ? "   - already has " + alreadyModified + " modified asset(s)" : "   - empty");

                string note = imp.Fatal
                    ? "This mod cannot be imported into the game Frosty has loaded."
                    : bundlesOnly
                      ? "Nothing has been changed yet. Import adds ONLY the bundle assignments listed above to assets in this project - no asset data is copied."
                    : subset
                      ? "Nothing has been changed yet. Import copies the MOD/ADD/BUNDLE lines above. KEEP lines are your own edits and stay as they are. "
                        + "Copy the list (button) and send it back before testing."
                      : "Nothing has been changed yet. Import loads all of the above into the open project."
                      + (alreadyModified > 0 ? " Tip: for a clean conversion, do File > New first and import into an empty project." : "");

                ReportWindow check = new ReportWindow("Import .fbmod - check - " + file, header, imp.Summary(), imp.Log,
                    !imp.Fatal, settings != null && !bundlesOnly, settings != null && string.IsNullOrEmpty(settings.Title), note);
                check.ShowDialog();
                if (!check.Import) return;

                if (check.CopySettings && settings != null)
                {
                    try { imp.CopyModSettings(settings); }
                    catch (Exception ex) { imp.Warn("settings", "", "could not copy mod settings: " + ex.Message); }
                }

                Exception ex2 = BusyWindow.Run("Importing " + file, imp.Apply);
                RefreshExplorers();
                if (ex2 != null)
                {
                    MessageBox.Show("The import stopped part-way:\n\n" + ex2 + "\n\nClose Frosty WITHOUT saving (or File > New), "
                        + "and send this message back.", Caption);
                    return;
                }

                try { App.Logger.Log("[fbmod import] {0}: {1}", file, imp.Summary().Replace("\n", " ")); } catch (Exception) { }

                new ReportWindow("Import .fbmod - done - " + file, header, imp.Summary(), imp.Log, false, false, false,
                    "Done. Use File > Save As to write the .fbproject. Export the mod from it as usual - "
                    + "no sidecar and no merging needed.").ShowDialog();
            }
            finally
            {
                mod.Dispose();
            }
        }

        public static void RunMvdb()
        {
            if (App.AssetManager == null) { MessageBox.Show("Load a game in Frosty first.", Caption); return; }
            FilterWindow fw = new FilterWindow("Fill mesh variation databases",
                "Fill the MeshVariationDb of every sub-level whose name contains this text with entries for all models in its bundle "
                + "that it does not list yet, copied from the other MeshVariationDbs. Example: /modec");
            if (fw.ShowDialog() != true || string.IsNullOrEmpty(fw.Filter)) return;
            FilterWindow ow = new FilterWindow("Fill mesh variation databases - outfits",
                "Also add the character OUTFITS (they load from their own bundles, so the first pass never sees them). "
                + "Words, separated by commas: every outfit file (VisualUnlockRootAsset) whose name contains one of them is read, and all models in "
                + "the bundles it uses are added. Leave empty to skip.",
                "mpvur_l_assault_orig, mpvur_l_heavy_orig, mpvur_l_officer_orig, mpvur_l_specialist_orig, mpvur_d_assault_orig, mpvur_d_heavy_orig, "
                + "mpvur_d_officer_orig, mpvur_d_specialist_orig, hansolo, lando, leia, iden, bossk, deathtrooper");
            if (ow.ShowDialog() != true) return;
            MvdbFiller f = new MvdbFiller();
            f.Filter = fw.Filter;
            f.OutfitWords = (ow.Filter ?? "").Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
            Exception ex1 = BusyWindow.Run("Checking mesh variation databases", delegate(ProgressFn p) { f.Run(true, p); });
            if (ex1 != null) { MessageBox.Show("The check failed - nothing was changed:\n\n" + ex1, Caption); return; }
            ReportWindow check = new ReportWindow("Fill mesh variation databases - check", "Filter: " + f.Filter, f.Summary(), f.Log,
                f.Targets > 0 && f.EntriesAdded > 0, false, false, "Nothing has been changed yet. Import adds the entries listed above.");
            check.ShowDialog();
            if (!check.Import) return;
            Exception ex2 = BusyWindow.Run("Filling mesh variation databases", delegate(ProgressFn p) { f.Run(false, p); });
            RefreshExplorers();
            if (ex2 != null) { MessageBox.Show("Stopped part-way:\n\n" + ex2 + "\n\nClose Frosty WITHOUT saving.", Caption); return; }
            new ReportWindow("Fill mesh variation databases - done", "Filter: " + f.Filter, f.Summary(), f.Log, false, false, false,
                "Done. Save the project, export and test.").ShowDialog();
        }

        private static void GetProject(out ModSettings settings, out string name)
        {
            settings = null;
            name = "(unknown)";
            try
            {
                Window w = Application.Current.MainWindow;
                PropertyInfo p = w.GetType().GetProperty("Project", BindingFlags.Public | BindingFlags.Instance);
                FrostyProject proj = p != null ? p.GetValue(w, null) as FrostyProject : null;
                if (proj != null) { settings = proj.ModSettings; name = proj.DisplayName; }
            }
            catch (Exception) { }
        }

        private static void RefreshExplorers()
        {
            try
            {
                if (App.EditorWindow == null) return;
                if (App.EditorWindow.DataExplorer != null) App.EditorWindow.DataExplorer.RefreshAll();
                if (App.EditorWindow.LegacyExplorer != null) App.EditorWindow.LegacyExplorer.RefreshAll();
            }
            catch (Exception) { }
        }
    }


    // ==================================================================
    // Fill mesh variation databases. A sub-level's MeshVariationDb lists every
    // model (and skin) the level can draw. When models are added to a bundle,
    // their entries must be added to that bundle's MeshVariationDb too, or the
    // game crashes the first time it draws one. The entries are copied from
    // the other MeshVariationDbs of the same map (then of any map).
    // ==================================================================
    internal sealed class MvdbFiller
    {
        public string Filter = "/modec";
        public string[] OutfitWords = new string[0];
        public readonly List<ReportLine> Log = new List<ReportLine>();
        public int Errors, Warnings, Targets, EntriesAdded, MeshesFilled, MeshesMissing, OutfitBundles, OutfitMeshes;

        private class Target
        {
            public EbxAssetEntry Entry;
            public string Level;
            public HashSet<int> Bundles = new HashSet<int>();
            public HashSet<string> Have = new HashSet<string>();      // meshGuid/hash
            public HashSet<Guid> HaveMesh = new HashSet<Guid>();
            public Dictionary<Guid, EbxAssetEntry> Need = new Dictionary<Guid, EbxAssetEntry>();
            public List<object> NewEntries = new List<object>();
            public HashSet<Guid> NewRefs = new HashSet<Guid>();
            public HashSet<Guid> Filled = new HashSet<Guid>();
            public HashSet<Guid> FilledLocal = new HashSet<Guid>();
        }

        private void Add(string k, string t) { Log.Add(new ReportLine(k, t)); }
        private void Warn(string t) { Warnings++; Add("WARN", t); }
        private void Err(string t) { Errors++; Add("ERROR", t); }

        public string Summary()
        {
            return Targets + " mesh variation database(s) for bundles containing \"" + Filter + "\".   "
                + (OutfitWords.Length > 0 ? "Outfits: " + OutfitBundles + " outfit bundle(s), " + OutfitMeshes + " outfit model(s) included.   " : "")
                + EntriesAdded + " entr(ies) to add for " + MeshesFilled + " model(s).   "
                + MeshesMissing + " model(s) with no entry anywhere (see WARN).   "
                + Errors + " error(s), " + Warnings + " warning(s).";
        }

        private static string LevelOf(string name)
        {
            // levels/mp/tatooine_01/modec/meshvariationdb_win32 -> levels/mp/tatooine_01/
            string n = name.ToLower();
            int a = n.LastIndexOf('/');
            int b = a > 0 ? n.LastIndexOf('/', a - 1) : -1;
            return b > 0 ? n.Substring(0, b + 1) : "";
        }

        private static object Prop(object o, string name)
        {
            if (o == null) return null;
            PropertyInfo p = o.GetType().GetProperty(name);
            return p != null ? p.GetValue(o, null) : null;
        }

        private static bool MeshGuid(object entry, out Guid g)
        {
            g = Guid.Empty;
            object v = Prop(entry, "Mesh");
            if (!(v is PointerRef)) return false;
            PointerRef pr = (PointerRef)v;
            if (pr.Type != PointerRefType.External) return false;
            g = pr.External.FileGuid;
            return true;
        }

        private static string Key(object entry)
        {
            Guid g; MeshGuid(entry, out g);
            object h = Prop(entry, "VariationAssetNameHash");
            return g.ToString() + "/" + (h != null ? h.ToString() : "0");
        }

        // deep copy of a struct-like entry; collects external file guids; fails on internal pointers
        private static object Clone(object o, HashSet<Guid> refs, ref bool bad)
        {
            if (o == null) return null;
            if (o is PointerRef)
            {
                PointerRef pr = (PointerRef)o;
                if (pr.Type == PointerRefType.External) refs.Add(pr.External.FileGuid);
                else if (pr.Type == PointerRefType.Internal) bad = true;
                return o;
            }
            Type t = o.GetType();
            if (t.IsValueType || o is string) return o;
            IList list = o as IList;
            if (list != null)
            {
                IList n = (IList)Activator.CreateInstance(t);
                foreach (object x in list) n.Add(Clone(x, refs, ref bad));
                return n;
            }
            object c = Activator.CreateInstance(t);
            foreach (PropertyInfo p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                if (p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0)
                    p.SetValue(c, Clone(p.GetValue(o, null), refs, ref bad), null);
            foreach (FieldInfo f in t.GetFields(BindingFlags.Public | BindingFlags.Instance))
                if (!f.IsInitOnly) f.SetValue(c, Clone(f.GetValue(o), refs, ref bad));
            return c;
        }

        private static IList Entries(EbxAsset a) { return Prop(a.RootObject, "Entries") as IList; }

        private bool Matches(string name)
        {
            foreach (string w in OutfitWords)
                if (w.Length > 0 && name.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        // bundles of outfits: every bundle a matching VisualUnlockRootAsset names
        // (its own skin bundles - follows your edits), plus bundles whose name matches
        private HashSet<int> OutfitBundleIds(AssetManager am, ProgressFn progress)
        {
            HashSet<int> ids = new HashSet<int>();
            if (OutfitWords.Length == 0) return ids;
            Dictionary<string, int> byName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (BundleEntry be in am.EnumerateBundles())
            {
                int id = am.GetBundleId(be);
                if (!byName.ContainsKey(be.Name)) byName.Add(be.Name, id);
                if (Matches(be.Name)) ids.Add(id);
            }
            foreach (EbxAssetEntry v in am.EnumerateEbx("VisualUnlockRootAsset"))
            {
                if (!Matches(v.Name)) continue;
                if (progress != null) progress("Reading outfit " + v.Name, -1);
                EbxAsset a;
                try { a = am.GetEbx(v); } catch (Exception) { continue; }
                if (a == null) continue;
                List<string> names = new List<string>();
                CollectBundleNames(a.RootObject, names, 0);
                int found = 0;
                foreach (string n in names)
                {
                    int id;
                    if (byName.TryGetValue(n, out id) || byName.TryGetValue("win32/" + n, out id)) { if (ids.Add(id)) found++; }
                }
                Add("OUTFIT", v.Name + "   " + names.Count + " bundle name(s), " + found + " found");
            }
            return ids;
        }

        private static void CollectBundleNames(object o, List<string> names, int depth)
        {
            if (o == null || depth > 8) return;
            Type t = o.GetType();
            if (t.IsPrimitive || t.IsEnum || o is string || o is PointerRef) return;
            IList list = o as IList;
            if (list != null) { foreach (object x in list) CollectBundleNames(x, names, depth + 1); return; }
            if (t.Name.IndexOf("BundleReference", StringComparison.Ordinal) >= 0)
            {
                string n = Prop(o, "Name") as string;
                if (n == null) { object cs = Prop(o, "Name"); if (cs != null) n = cs.ToString(); }
                if (!string.IsNullOrEmpty(n) && !names.Contains(n)) names.Add(n);
            }
            foreach (PropertyInfo p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (p.GetIndexParameters().Length != 0) continue;
                Type pt = p.PropertyType;
                if (pt.IsPrimitive || pt.IsEnum || pt == typeof(string)) continue;
                object v;
                try { v = p.GetValue(o, null); } catch (Exception) { continue; }
                CollectBundleNames(v, names, depth + 1);
            }
        }

        public void Run(bool dry, ProgressFn progress)
        {
            AssetManager am = App.AssetManager;
            Log.Clear(); Errors = Warnings = Targets = EntriesAdded = MeshesFilled = MeshesMissing = OutfitBundles = OutfitMeshes = 0;

            List<EbxAssetEntry> dbs = am.EnumerateEbx("MeshVariationDatabase").ToList();
            List<EbxAssetEntry> meshes = am.EnumerateEbx("MeshAsset").ToList();
            List<Target> targets = new List<Target>();
            HashSet<int> outfit = OutfitBundleIds(am, progress);
            OutfitBundles = outfit.Count;
            List<EbxAssetEntry> outfitMeshes = outfit.Count == 0 ? new List<EbxAssetEntry>()
                : meshes.Where(m => m.EnumerateBundles().Any(b => outfit.Contains(b))).ToList();
            OutfitMeshes = outfitMeshes.Count;

            foreach (EbxAssetEntry db in dbs)
            {
                if (db.Name.IndexOf(Filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                Target t = new Target();
                t.Entry = db; t.Level = LevelOf(db.Name);
                foreach (int b in db.EnumerateBundles()) t.Bundles.Add(b);
                EbxAsset a = am.GetEbx(db);
                IList list = a != null ? Entries(a) : null;
                if (list == null) { Err(db.Name + ": could not read its entries - skipped"); continue; }
                foreach (object e in list)
                {
                    t.Have.Add(Key(e));
                    Guid g; if (MeshGuid(e, out g)) t.HaveMesh.Add(g);
                }
                foreach (EbxAssetEntry m in meshes)
                {
                    if (t.HaveMesh.Contains(m.Guid)) continue;
                    foreach (int b in m.EnumerateBundles())
                        if (t.Bundles.Contains(b)) { t.Need[m.Guid] = m; break; }
                }
                // outfits are loaded on demand from their own bundles, so they are
                // never "in" the level bundle, but the level's table must still list them
                foreach (EbxAssetEntry m in outfitMeshes)
                    if (!t.HaveMesh.Contains(m.Guid)) t.Need[m.Guid] = m;
                targets.Add(t);
                Add("TABLE", db.Name + "   " + list.Count + " entries now, " + t.Need.Count + " model(s) in its bundle have none");
            }
            Targets = targets.Count;
            if (targets.Count == 0) { Warn("no MeshVariationDatabase whose name contains \"" + Filter + "\""); return; }

            // donors: same map first, then everything else
            int done = 0;
            for (int pass = 0; pass < 2; pass++)
            {
                if (pass == 1) foreach (Target t in targets) t.FilledLocal = new HashSet<Guid>(t.Filled);
                foreach (EbxAssetEntry db in dbs)
                {
                    if (targets.Any(x => x.Entry == db)) continue;
                    string lvl = LevelOf(db.Name);
                    List<Target> want = targets.Where(x => x.Need.Count > x.Filled.Count
                        && (pass == 0 ? x.Level == lvl : x.Level != lvl)).ToList();
                    if (want.Count == 0) continue;
                    done++;
                    if (progress != null && done % 5 == 0) progress("Reading " + db.Name, -1);
                    EbxAsset a;
                    try { a = am.GetEbx(db); } catch (Exception) { continue; }
                    IList list = a != null ? Entries(a) : null;
                    if (list == null) continue;
                    foreach (object e in list)
                    {
                        Guid g;
                        if (!MeshGuid(e, out g)) continue;
                        foreach (Target t in want)
                        {
                            if (!t.Need.ContainsKey(g)) continue;
                            if (pass == 1 && t.FilledLocal.Contains(g)) continue;   // the map's own tables already had it
                            string k = Key(e);
                            if (t.Have.Contains(k)) continue;
                            bool bad = false;
                            HashSet<Guid> refs = new HashSet<Guid>();
                            object c = Clone(e, refs, ref bad);
                            if (bad) continue;
                            t.Have.Add(k);
                            t.NewEntries.Add(c);
                            foreach (Guid r in refs) t.NewRefs.Add(r);
                            t.Filled.Add(g);
                        }
                    }
                }
            }

            foreach (Target t in targets)
            {
                EntriesAdded += t.NewEntries.Count;
                MeshesFilled += t.Filled.Count;
                Add("FILL", t.Entry.Name + "   + " + t.NewEntries.Count + " entries for " + t.Filled.Count + " model(s)");
                foreach (KeyValuePair<Guid, EbxAssetEntry> kv in t.Need)
                    if (!t.Filled.Contains(kv.Key))
                    {
                        MeshesMissing++;
                        Warn(t.Entry.Name + ": no table anywhere lists " + kv.Value.Name + " (" + kv.Value.Type + ")");
                    }
                if (dry || t.NewEntries.Count == 0) continue;
                EbxAsset a = am.GetEbx(t.Entry);
                IList list = Entries(a);
                foreach (object e in t.NewEntries) list.Add(e);
                foreach (Guid r in t.NewRefs) a.AddDependency(r);
                am.ModifyEbx(t.Entry.Name, a);
            }
        }
    }

    public class MvdbFillMenuExtension : MenuExtension
    {
        public override string TopLevelMenuName { get { return "Tools"; } }
        public override string MenuItemName { get { return "Fill mesh variation databases..."; } }
        public override RelayCommand MenuItemClicked
        { get { return new RelayCommand(delegate(object o) { ImportAction.RunMvdb(); }); } }
    }

    // ==================================================================
    // Export bundle contents list. Writes every ebx / res / chunk that is in
    // a bundle whose name contains the filter, one line each, sorted, so the
    // lists from two projects can be compared line by line.
    // ==================================================================
    internal static class BundleLister
    {
        public static int Lines;
        public static int Bundles;

        public static string Build(string filter, string project, ProgressFn progress)
        {
            AssetManager am = App.AssetManager;
            Dictionary<int, string> ids = new Dictionary<int, string>();
            foreach (BundleEntry be in am.EnumerateBundles())
                if (be.Name != null && be.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
                    ids[am.GetBundleId(be)] = be.Name;
            Bundles = ids.Count;

            Dictionary<int, List<string>> rows = new Dictionary<int, List<string>>();
            foreach (int id in ids.Keys) rows[id] = new List<string>();
            int n = 0;

            foreach (EbxAssetEntry e in am.EnumerateEbx())
            {
                if (progress != null && ++n % 20000 == 0) progress("Ebx " + n, -1);
                Collect(rows, e, "ebx\t" + e.Name + "\t" + e.Type);
            }
            n = 0;
            foreach (ResAssetEntry e in am.EnumerateRes())
            {
                if (progress != null && ++n % 20000 == 0) progress("Res " + n, -1);
                Collect(rows, e, "res\t" + e.Name + "\t" + e.Type);
            }
            n = 0;
            foreach (ChunkAssetEntry e in am.EnumerateChunks())
            {
                if (progress != null && ++n % 20000 == 0) progress("Chunks " + n, -1);
                Collect(rows, e, "chunk\t" + e.Id.ToString() + "\t");
            }

            StringBuilder sb = new StringBuilder();
            sb.Append("# bundle contents list   project: ").Append(project).Append("   filter: ").Append(filter).Append("\r\n");
            sb.Append("# columns: bundle <tab> kind <tab> name <tab> type <tab> state\r\n");
            sb.Append("# state: game = unchanged game asset in this bundle, +bundle = added to this bundle by the project,\r\n");
            sb.Append("#        new = asset the project created, mod = game asset whose data the project changed\r\n");
            Lines = 0;
            foreach (KeyValuePair<int, string> kv in ids.OrderBy(x => x.Value, StringComparer.OrdinalIgnoreCase))
            {
                List<string> r = rows[kv.Key];
                r.Sort(StringComparer.OrdinalIgnoreCase);
                sb.Append("# BUNDLE ").Append(kv.Value).Append("   ").Append(r.Count).Append(" assets\r\n");
                foreach (string line in r) { sb.Append(kv.Value).Append('\t').Append(line).Append("\r\n"); Lines++; }
            }
            return sb.ToString();
        }

        private static void Collect(Dictionary<int, List<string>> rows, AssetEntry e, string text)
        {
            foreach (int b in e.Bundles)
                if (rows.ContainsKey(b)) rows[b].Add(text + "\t" + State(e, false));
            foreach (int b in e.AddedBundles)
                if (rows.ContainsKey(b) && !e.Bundles.Contains(b)) rows[b].Add(text + "\t" + State(e, true));
        }

        private static string State(AssetEntry e, bool added)
        {
            if (e.IsAdded) return "new";
            string s = added ? "+bundle" : "game";
            if (e.HasModifiedData) s += ",mod";
            return s;
        }

        public static void Run()
        {
            if (App.AssetManager == null) { MessageBox.Show("Load a game in Frosty first.", "Export bundle contents list"); return; }
            FilterWindow fw = new FilterWindow("Export bundle contents list",
                "List every asset in the bundles whose name contains this text, so two projects can be compared. "
                + "Example: /modec  (every map's ModeC bundle)");
            if (fw.ShowDialog() != true || string.IsNullOrEmpty(fw.Filter)) return;

            string project = "project";
            try
            {
                Window w = Application.Current.MainWindow;
                PropertyInfo p = w.GetType().GetProperty("Project", BindingFlags.Public | BindingFlags.Instance);
                FrostyProject proj = p != null ? p.GetValue(w, null) as FrostyProject : null;
                if (proj != null && !string.IsNullOrEmpty(proj.DisplayName)) project = proj.DisplayName;
            }
            catch (Exception) { }

            Microsoft.Win32.SaveFileDialog dlg = new Microsoft.Win32.SaveFileDialog();
            dlg.Title = "Save bundle contents list";
            dlg.Filter = "Text file (*.txt)|*.txt";
            string safe = new string(project.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
            dlg.FileName = "bundles_" + safe + ".txt";
            if (dlg.ShowDialog() != true) return;

            string text = null;
            string filter = fw.Filter;
            Exception ex = BusyWindow.Run("Listing bundle contents", delegate(ProgressFn pr) { text = Build(filter, project, pr); });
            if (ex != null) { MessageBox.Show("Failed:\n\n" + ex, "Export bundle contents list"); return; }
            try { File.WriteAllText(dlg.FileName, text, new UTF8Encoding(false)); }
            catch (Exception wex) { MessageBox.Show("Could not write the file:\n\n" + wex.Message, "Export bundle contents list"); return; }
            MessageBox.Show("Saved " + Lines + " lines from " + Bundles + " bundle(s) to:\n\n" + dlg.FileName
                + (Bundles == 0 ? "\n\nNo bundle name contains \"" + filter + "\"." : ""), "Export bundle contents list");
        }
    }

    // ==================================================================
    // Find game-mode lists. Looks at every InclusionSetting-style object
    // (Setting = GameMode, Settings = list of mode names) in the assets
    // the project changed or added (optionally also unchanged game assets
    // whose path contains a filter). Reports each list that contains any of
    // the "like" modes, and whether it already has the target mode.
    // Optionally adds the target mode to the lists that lack it.
    // ==================================================================
    public class ModeListHit
    {
        public string Asset;
        public string Object;
        public string Type;
        public List<string> Modes = new List<string>();
        public bool HasTarget;
        public bool Added;
        public bool Modified;
    }

    public static class ModeListFinder
    {
        public static List<string> Split(string s)
        {
            List<string> r = new List<string>();
            foreach (string p in (s ?? "").Split(new char[] { ',', ';', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
                if (!r.Contains(p, StringComparer.OrdinalIgnoreCase)) r.Add(p.Trim());
            return r;
        }

        static object Get(object o, string name)
        {
            PropertyInfo pi = o.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            return pi != null && pi.GetIndexParameters().Length == 0 ? pi.GetValue(o, null) : null;
        }

        static string ObjId(object o)
        {
            try
            {
                MethodInfo mi = o.GetType().GetMethod("GetInstanceGuid", Type.EmptyTypes);
                if (mi != null) { object g = mi.Invoke(o, null); if (g != null) return g.ToString(); }
            }
            catch (Exception) { }
            return "?";
        }

        // the object's mode list, or null if it is not a game-mode list
        public static IList ModeList(object o)
        {
            if (o == null) return null;
            object setting = Get(o, "Setting");
            if (setting == null || !string.Equals(setting.ToString(), "GameMode", StringComparison.OrdinalIgnoreCase)) return null;
            return Get(o, "Settings") as IList;
        }

        public static bool AddMode(IList list, string mode)
        {
            Type et = typeof(object);
            Type lt = list.GetType();
            if (lt.IsGenericType) et = lt.GetGenericArguments()[0];
            object v;
            if (et == typeof(string) || et == typeof(object)) v = mode;
            else
            {
                ConstructorInfo ci = et.GetConstructor(new Type[] { typeof(string) });
                if (ci == null) return false;
                v = ci.Invoke(new object[] { mode });
            }
            list.Add(v);
            return true;
        }

        public static List<ModeListHit> Run(AssetManager am, List<string> like, string target, string alsoPath, bool add, ProgressFn progress)
        {
            List<ModeListHit> hits = new List<ModeListHit>();
            string[] paths = (alsoPath ?? "").Split(new char[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
            int n = 0;
            foreach (EbxAssetEntry e in am.EnumerateEbx())
            {
                bool changed = e.IsAdded || e.HasModifiedData;
                bool byPath = false;
                foreach (string pth in paths) if (e.Name.IndexOf(pth, StringComparison.OrdinalIgnoreCase) >= 0) { byPath = true; break; }
                if (!changed && !byPath) continue;
                if (progress != null && ++n % 50 == 0) progress("Checked " + n + " assets...  " + e.Name, -1);
                EbxAsset a;
                try { a = am.GetEbx(e); } catch (Exception) { continue; }
                if (a == null) continue;
                bool dirty = false;
                foreach (object o in a.Objects)
                {
                    IList list = ModeList(o);
                    if (list == null) continue;
                    List<string> modes = new List<string>();
                    foreach (object m in list) modes.Add(m == null ? "" : m.ToString());
                    bool likeHit = like.Count == 0 || modes.Any(m => like.Contains(m, StringComparer.OrdinalIgnoreCase));
                    if (!likeHit) continue;
                    ModeListHit h = new ModeListHit();
                    h.Asset = e.Name; h.Object = ObjId(o); h.Type = o.GetType().Name; h.Modes = modes; h.Modified = changed;
                    h.HasTarget = modes.Contains(target, StringComparer.OrdinalIgnoreCase);
                    if (add && !h.HasTarget && AddMode(list, target)) { h.Added = true; dirty = true; }
                    hits.Add(h);
                }
                if (dirty) am.ModifyEbx(e.Name, a);
            }
            return hits;
        }

        public static string Report(List<ModeListHit> hits, List<string> like, string target, string alsoPath, bool add)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("# game-mode lists containing any of: ").Append(string.Join(", ", like.ToArray()))
              .Append("   target: ").Append(target).Append(add ? "   (target ADDED where missing)" : "   (report only)").Append("\r\n");
            sb.Append("# scanned: assets this project changed or added").Append(string.IsNullOrEmpty(alsoPath) ? "" : ", plus game assets whose path contains \"" + alsoPath + "\"").Append("\r\n");
            int missing = hits.Count(h => !h.HasTarget);
            sb.Append("# ").Append(hits.Count).Append(" list(s) found, ").Append(missing).Append(" without ").Append(target).Append("\r\n\r\n");
            foreach (var g in hits.OrderBy(h => h.HasTarget).ThenBy(h => h.Asset, StringComparer.OrdinalIgnoreCase).GroupBy(h => h.HasTarget))
            {
                sb.Append(g.Key ? "== ALREADY HAS " : "== MISSING ").Append(target).Append(" ==\r\n");
                foreach (ModeListHit h in g)
                    sb.Append(h.Added ? "ADDED   " : (h.HasTarget ? "has     " : "missing ")).Append(h.Asset)
                      .Append("   [").Append(h.Object).Append("]").Append(h.Modified ? "" : "  (game asset)")
                      .Append("   ").Append(string.Join(", ", h.Modes.ToArray())).Append("\r\n");
                sb.Append("\r\n");
            }
            return sb.ToString();
        }

        public static void RunUi()
        {
            if (App.AssetManager == null) { MessageBox.Show("Load a game in Frosty first.", "Find game-mode lists"); return; }
            ModeListWindow w = new ModeListWindow();
            if (w.ShowDialog() != true) return;
            List<string> like = Split(w.Like);
            string target = (w.Target ?? "").Trim();
            if (target.Length == 0) { MessageBox.Show("Enter the mode to look for (e.g. ModeC).", "Find game-mode lists"); return; }
            if (w.AddIt && MessageBox.Show("This will ADD " + target + " to every list found that lacks it.\n\nDo this only in a test copy of your project (File > Save As first). Continue?",
                "Find game-mode lists", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;

            List<ModeListHit> hits = null;
            string also = w.AlsoPath;
            bool add = w.AddIt;
            Exception ex = BusyWindow.Run("Finding game-mode lists", delegate(ProgressFn pr) { hits = Run(App.AssetManager, like, target, also, add, pr); });
            if (ex != null) { MessageBox.Show("Failed:\n\n" + ex, "Find game-mode lists"); return; }
            string text = Report(hits, like, target, also, add);

            Microsoft.Win32.SaveFileDialog dlg = new Microsoft.Win32.SaveFileDialog();
            dlg.Title = "Save game-mode list report";
            dlg.Filter = "Text file (*.txt)|*.txt";
            dlg.FileName = "modelists_" + target + ".txt";
            string saved = null;
            if (dlg.ShowDialog() == true)
            {
                try { File.WriteAllText(dlg.FileName, text, new UTF8Encoding(false)); saved = dlg.FileName; }
                catch (Exception wex) { MessageBox.Show("Could not write the file:\n\n" + wex.Message, "Find game-mode lists"); }
            }
            int missing = hits.Count(h => !h.HasTarget);
            MessageBox.Show(hits.Count + " list(s) found, " + missing + " without " + target + (add ? " (now added)." : ".")
                + (saved != null ? "\n\nReport: " + saved : ""), "Find game-mode lists");
        }
    }

    public class ModeListWindow : Window
    {
        public string Like, Target, AlsoPath;
        public bool AddIt;
        public ModeListWindow()
        {
            Title = "Find game-mode lists"; Width = 600; SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize; Background = Theme.Bg;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            try { Owner = Application.Current.MainWindow; } catch (Exception) { }
            StackPanel p = new StackPanel(); p.Margin = new Thickness(14);
            TextBlock t = new TextBlock(); t.Foreground = Theme.Fg; t.TextWrapping = TextWrapping.Wrap;
            t.Text = "Lists every game-mode list (InclusionSetting, Setting = GameMode) in the assets your project changed or added "
                + "that contains one of the modes below, and says whether it already has the target mode.";
            p.Children.Add(t);
            TextBox like = Field(p, "Lists that contain any of these modes:", "Mode8, ModeE, ModeF");
            TextBox target = Field(p, "Target mode (report lists that lack it):", "ModeC");
            TextBox also = Field(p, "Also scan unchanged game assets whose path contains (optional, slower; several separated by commas):", "");
            CheckBox cb = new CheckBox(); cb.Content = "Add the target mode to every list that lacks it (test copy only)";
            cb.Foreground = Theme.Fg; cb.Margin = new Thickness(0, 12, 0, 0);
            p.Children.Add(cb);
            StackPanel b = new StackPanel(); b.Orientation = Orientation.Horizontal;
            b.HorizontalAlignment = HorizontalAlignment.Right; b.Margin = new Thickness(0, 12, 0, 0);
            Button ok = new Button(); ok.Content = "Find"; ok.Width = 90; ok.Height = 24; ok.IsDefault = true;
            ok.Click += delegate { Like = like.Text; Target = target.Text; AlsoPath = (also.Text ?? "").Trim(); AddIt = cb.IsChecked == true; DialogResult = true; };
            Button cancel = new Button(); cancel.Content = "Cancel"; cancel.Width = 80; cancel.Height = 24;
            cancel.Margin = new Thickness(8, 0, 0, 0); cancel.IsCancel = true;
            b.Children.Add(ok); b.Children.Add(cancel);
            p.Children.Add(b);
            Content = p;
        }
        static TextBox Field(StackPanel p, string label, string value)
        {
            TextBlock l = new TextBlock(); l.Foreground = Theme.Dim; l.Text = label; l.Margin = new Thickness(0, 10, 0, 2);
            p.Children.Add(l);
            TextBox box = new TextBox(); box.Text = value; box.Background = Theme.Fld; box.Foreground = Theme.Fg; box.FontFamily = Theme.Mono;
            p.Children.Add(box);
            return box;
        }
    }

    // ==================================================================
    // Find a value. Walks every field of every object in the chosen assets
    // and reports where a number equal to the value appears (int, uint,
    // float, or a string that equals it). Optional field-name filter.
    // ==================================================================
    public class ValueHit { public string Asset, Object, Path, Value; }

    public static class ValueFinder
    {
        static bool Match(object v, double want, string wantStr, out string shown)
        {
            shown = null;
            if (v == null) return false;
            Type t = v.GetType();
            if (t == typeof(int) || t == typeof(uint) || t == typeof(long) || t == typeof(ulong) || t == typeof(short) || t == typeof(ushort) || t == typeof(byte) || t == typeof(sbyte))
            { double d = Convert.ToDouble(v); if (d == want) { shown = v.ToString(); return true; } return false; }
            if (t == typeof(float) || t == typeof(double))
            { double d = Convert.ToDouble(v); if (Math.Abs(d - want) < 0.0001) { shown = v.ToString(); return true; } return false; }
            if (t == typeof(string) || t.Name == "CString")
            {
                string s = v.ToString(); if (s == null) return false;
                if (wantStr != null && string.Equals(s.Trim(), wantStr, StringComparison.OrdinalIgnoreCase)) { shown = s; return true; }
                double d;
                if (wantStr == null && !double.IsNaN(want) && double.TryParse(s.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d) && Math.Abs(d - want) < 0.0001) { shown = "\"" + s + "\""; return true; }
                return false;
            }
            if (t.Name == "PointerRef" && wantStr != null)
            {
                // a guid typed in: match external references to that object or file
                Guid g;
                if (Guid.TryParse(wantStr, out g))
                {
                    try
                    {
                        object ext = t.GetProperty("External").GetValue(v, null);
                        if (ext != null)
                        {
                            Type et = ext.GetType();
                            object fg = et.GetField("FileGuid") != null ? et.GetField("FileGuid").GetValue(ext) : (et.GetProperty("FileGuid") != null ? et.GetProperty("FileGuid").GetValue(ext, null) : null);
                            object cg = et.GetField("ClassGuid") != null ? et.GetField("ClassGuid").GetValue(ext) : (et.GetProperty("ClassGuid") != null ? et.GetProperty("ClassGuid").GetValue(ext, null) : null);
                            if (g.Equals(fg) || g.Equals(cg)) { shown = "[ref " + fg + " / " + cg + "]"; return true; }
                        }
                    }
                    catch (Exception) { }
                }
                return false;
            }
            if (t.Name == "BoxedValueRef")
            {
                // e.g. "Int32 4000" / "Float32 4000" on interface fields
                string s = (v.ToString() ?? "").Trim();
                string last = s.Contains(" ") ? s.Substring(s.LastIndexOf(' ') + 1) : s;
                double d;
                if (!double.IsNaN(want) && double.TryParse(last, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d) && Math.Abs(d - want) < 0.0001) { shown = s; return true; }
                if (wantStr != null && string.Equals(last, wantStr, StringComparison.OrdinalIgnoreCase)) { shown = s; return true; }
            }
            return false;
        }

        static bool Leaf(Type t)
        {
            return t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(decimal) || t == typeof(Guid)
                || t.Name == "CString" || t.Name == "PointerRef" || t.Name == "FileRef" || t.Name == "ResourceRef" || t.Name == "TypeRef" || t.Name == "BoxedValueRef";
        }

        static void Walk(object o, string path, int depth, double want, string wantStr, string nameFilter, List<string[]> outHits)
        {
            if (o == null || depth > 8) return;
            Type t = o.GetType();
            string shown;
            if (Leaf(t))
            {
                if (Match(o, want, wantStr, out shown) && (string.IsNullOrEmpty(nameFilter) || path.IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) >= 0))
                    outHits.Add(new string[] { path, shown });
                return;
            }
            IList list = o as IList;
            if (list != null)
            {
                for (int i = 0; i < list.Count && i < 5000; i++) Walk(list[i], path + "[" + i + "]", depth + 1, want, wantStr, nameFilter, outHits);
                return;
            }
            foreach (PropertyInfo pi in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (pi.GetIndexParameters().Length != 0 || !pi.CanRead) continue;
                if (pi.Name == "__InstanceGuid" || pi.Name == "__Id") continue;
                object v;
                try { v = pi.GetValue(o, null); } catch (Exception) { continue; }
                Walk(v, path.Length == 0 ? pi.Name : path + "." + pi.Name, depth + 1, want, wantStr, nameFilter, outHits);
            }
        }

        public static List<ValueHit> Run(AssetManager am, string value, string paths, bool changedToo, string nameFilter, ProgressFn progress)
        {
            List<ValueHit> hits = new List<ValueHit>();
            double want;
            string v = (value ?? "").Trim();
            bool isNum;
            if (v.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) { isNum = true; want = (double)Convert.ToUInt32(v.Substring(2), 16); }
            else isNum = double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out want);
            if (!isNum) want = double.NaN;
            string[] ps = (paths ?? "").Split(new char[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
            int n = 0;
            foreach (EbxAssetEntry e in am.EnumerateEbx())
            {
                bool hit = changedToo && (e.IsAdded || e.HasModifiedData);
                if (!hit) foreach (string pth in ps) if (e.Name.IndexOf(pth, StringComparison.OrdinalIgnoreCase) >= 0) { hit = true; break; }
                if (!hit) continue;
                if (progress != null && ++n % 50 == 0) progress("Checked " + n + " assets...  " + e.Name, -1);
                EbxAsset a;
                try { a = am.GetEbx(e); } catch (Exception) { continue; }
                if (a == null) continue;
                foreach (object o in a.Objects)
                {
                    List<string[]> found = new List<string[]>();
                    Walk(o, "", 0, want, isNum ? null : v, nameFilter, found);
                    string oid = "?";
                    try { MethodInfo mi = o.GetType().GetMethod("GetInstanceGuid", Type.EmptyTypes); if (mi != null) oid = mi.Invoke(o, null).ToString(); } catch (Exception) { }
                    foreach (string[] f in found)
                        hits.Add(new ValueHit { Asset = e.Name, Object = o.GetType().Name + " [" + oid + "]", Path = f[0], Value = f[1] });
                }
            }
            return hits;
        }

        public static string Report(List<ValueHit> hits, string value, string paths, bool changedToo, string nameFilter)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("# value: ").Append(value).Append("   field name filter: ").Append(string.IsNullOrEmpty(nameFilter) ? "(none)" : nameFilter).Append("\r\n");
            sb.Append("# scanned: ").Append(changedToo ? "assets this project changed or added, plus " : "").Append("game assets whose path contains any of: ").Append(paths).Append("\r\n");
            sb.Append("# ").Append(hits.Count).Append(" hit(s)\r\n\r\n");
            foreach (ValueHit h in hits.OrderBy(x => x.Asset, StringComparer.OrdinalIgnoreCase))
                sb.Append(h.Asset).Append("   ").Append(h.Object).Append("   ").Append(h.Path).Append(" = ").Append(h.Value).Append("\r\n");
            return sb.ToString();
        }

        public static void RunUi()
        {
            if (App.AssetManager == null) { MessageBox.Show("Load a game in Frosty first.", "Find a value"); return; }
            ValueWindow w = new ValueWindow();
            if (w.ShowDialog() != true) return;
            List<ValueHit> hits = null;
            string value = w.Value, paths = w.Paths, nf = w.NameFilter; bool ch = w.Changed;
            Exception ex = BusyWindow.Run("Finding value " + value, delegate(ProgressFn pr) { hits = Run(App.AssetManager, value, paths, ch, nf, pr); });
            if (ex != null) { MessageBox.Show("Failed:\n\n" + ex, "Find a value"); return; }
            string text = Report(hits, value, paths, ch, nf);
            Microsoft.Win32.SaveFileDialog dlg = new Microsoft.Win32.SaveFileDialog();
            dlg.Title = "Save value report"; dlg.Filter = "Text file (*.txt)|*.txt"; dlg.FileName = "value_" + value + ".txt";
            string saved = null;
            if (dlg.ShowDialog() == true)
            {
                try { File.WriteAllText(dlg.FileName, text, new UTF8Encoding(false)); saved = dlg.FileName; }
                catch (Exception wex) { MessageBox.Show("Could not write the file:\n\n" + wex.Message, "Find a value"); }
            }
            MessageBox.Show(hits.Count + " hit(s)." + (saved != null ? "\n\nReport: " + saved : ""), "Find a value");
        }
    }

    public class ValueWindow : Window
    {
        public string Value, Paths, NameFilter; public bool Changed;
        public ValueWindow()
        {
            Title = "Find a value"; Width = 600; SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize; Background = Theme.Bg;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            try { Owner = Application.Current.MainWindow; } catch (Exception) { }
            StackPanel p = new StackPanel(); p.Margin = new Thickness(14);
            TextBlock t = new TextBlock(); t.Foreground = Theme.Fg; t.TextWrapping = TextWrapping.Wrap;
            t.Text = "Reports every field (in the assets chosen below) whose value equals the number or text you enter. Read-only.";
            p.Children.Add(t);
            TextBox val = Field(p, "Value to find (number, 0x hex, text, or an object guid to find what references it):", "4000");
            TextBox paths = Field(p, "Game assets whose path contains any of (comma separated):", "Gameplay/GameModes, Gameplay/Kits/Hero, Gameplay/Teams, Addons/PvE, Addons/Mode9, UI/InGame/Spawn, Online");
            TextBox nf = Field(p, "Only fields whose name/path contains (optional, e.g. Cost):", "");
            CheckBox cb = new CheckBox(); cb.Content = "Also scan every asset this project changed or added"; cb.IsChecked = true;
            cb.Foreground = Theme.Fg; cb.Margin = new Thickness(0, 12, 0, 0); p.Children.Add(cb);
            StackPanel b = new StackPanel(); b.Orientation = Orientation.Horizontal; b.HorizontalAlignment = HorizontalAlignment.Right; b.Margin = new Thickness(0, 12, 0, 0);
            Button ok = new Button(); ok.Content = "Find"; ok.Width = 90; ok.Height = 24; ok.IsDefault = true;
            ok.Click += delegate { Value = val.Text; Paths = paths.Text; NameFilter = (nf.Text ?? "").Trim(); Changed = cb.IsChecked == true; DialogResult = true; };
            Button cancel = new Button(); cancel.Content = "Cancel"; cancel.Width = 80; cancel.Height = 24; cancel.Margin = new Thickness(8, 0, 0, 0); cancel.IsCancel = true;
            b.Children.Add(ok); b.Children.Add(cancel); p.Children.Add(b);
            Content = p;
        }
        static TextBox Field(StackPanel p, string label, string value)
        {
            TextBlock l = new TextBlock(); l.Foreground = Theme.Dim; l.Text = label; l.Margin = new Thickness(0, 10, 0, 2); p.Children.Add(l);
            TextBox box = new TextBox(); box.Text = value; box.Background = Theme.Fld; box.Foreground = Theme.Fg; box.FontFamily = Theme.Mono; p.Children.Add(box);
            return box;
        }
    }

    public class ValueFinderMenuExtension : MenuExtension
    {
        public override string TopLevelMenuName { get { return "Tools"; } }
        public override string MenuItemName { get { return "Find a value in assets..."; } }
        public override RelayCommand MenuItemClicked
        { get { return new RelayCommand(delegate(object o) { ValueFinder.RunUi(); }); } }
    }

    // ==================================================================
    // Add assets to bundles. Puts each named ebx asset into every bundle
    // whose name matches the filter (bundle assignment only; content is not
    // changed). Reports what was added, already there, or not found.
    // ==================================================================
    public static class BundleAdder
    {
        public static List<string> Run(AssetManager am, IEnumerable<string> assetNames, string bundleFilter, bool exact)
        {
            List<string> log = new List<string>();
            List<int> ids = new List<int>();
            List<string> bnames = new List<string>();
            foreach (BundleEntry be in am.EnumerateBundles())
            {
                bool hit = exact ? string.Equals(be.Name, bundleFilter, StringComparison.OrdinalIgnoreCase)
                                 : be.Name.IndexOf(bundleFilter, StringComparison.OrdinalIgnoreCase) >= 0;
                if (hit) { ids.Add(am.GetBundleId(be)); bnames.Add(be.Name); }
            }
            if (ids.Count == 0) { log.Add("NO BUNDLE matches \"" + bundleFilter + "\" - nothing done"); return log; }
            log.Add("bundles: " + string.Join(", ", bnames.ToArray()));
            foreach (string raw in assetNames)
            {
                string name = (raw ?? "").Trim();
                if (name.Length == 0 || name.StartsWith("#")) continue;
                EbxAssetEntry e = am.GetEbxEntry(name);
                if (e == null) { log.Add("NOT FOUND  " + name); continue; }
                int n = 0;
                foreach (int id in ids)
                {
                    if (e.Bundles.Contains(id) || e.AddedBundles.Contains(id)) continue;
                    e.AddedBundles.Add(id); n++;
                }
                if (n > 0) { e.IsDirty = true; log.Add("ADDED      " + e.Name + "  (+" + n + ")"); }
                else log.Add("already in " + e.Name);
            }
            return log;
        }

        public static void RunUi()
        {
            if (App.AssetManager == null) { MessageBox.Show("Load a game in Frosty first.", "Add assets to bundles"); return; }
            BundleAddWindow w = new BundleAddWindow();
            if (w.ShowDialog() != true) return;
            List<string> log = Run(App.AssetManager, (w.Assets ?? "").Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries), (w.Bundle ?? "").Trim(), w.Exact);
            string text = string.Join("\r\n", log.ToArray());
            try { Clipboard.SetText(text); } catch (Exception) { }
            MessageBox.Show(text + "\r\n\r\n(copied to the clipboard)", "Add assets to bundles");
        }
    }

    public class BundleAddWindow : Window
    {
        public string Assets, Bundle; public bool Exact;
        public BundleAddWindow()
        {
            Title = "Add assets to bundles"; Width = 640; SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize; Background = Theme.Bg;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            try { Owner = Application.Current.MainWindow; } catch (Exception) { }
            StackPanel p = new StackPanel(); p.Margin = new Thickness(14);
            TextBlock t = new TextBlock(); t.Foreground = Theme.Fg; t.TextWrapping = TextWrapping.Wrap;
            t.Text = "Adds each asset below to the matching bundle(s) so the game loads it there. Asset content is not changed. Use a test copy.";
            p.Children.Add(t);
            TextBlock l1 = new TextBlock(); l1.Foreground = Theme.Dim; l1.Text = "Asset names, one per line:"; l1.Margin = new Thickness(0, 10, 0, 2); p.Children.Add(l1);
            TextBox a = new TextBox(); a.AcceptsReturn = true; a.Height = 140; a.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            a.Background = Theme.Fld; a.Foreground = Theme.Fg; a.FontFamily = Theme.Mono; p.Children.Add(a);
            TextBlock l2 = new TextBlock(); l2.Foreground = Theme.Dim; l2.Text = "Bundle name:"; l2.Margin = new Thickness(0, 10, 0, 2); p.Children.Add(l2);
            TextBox b = new TextBox(); b.Text = "win32/Levels/MP/Tatooine_01/ModeC"; b.Background = Theme.Fld; b.Foreground = Theme.Fg; b.FontFamily = Theme.Mono; p.Children.Add(b);
            CheckBox cb = new CheckBox(); cb.Content = "Exact bundle name (untick to match every bundle containing the text)"; cb.IsChecked = true;
            cb.Foreground = Theme.Fg; cb.Margin = new Thickness(0, 10, 0, 0); p.Children.Add(cb);
            StackPanel bp = new StackPanel(); bp.Orientation = Orientation.Horizontal; bp.HorizontalAlignment = HorizontalAlignment.Right; bp.Margin = new Thickness(0, 12, 0, 0);
            Button ok = new Button(); ok.Content = "Add"; ok.Width = 90; ok.Height = 24; ok.IsDefault = true;
            ok.Click += delegate { Assets = a.Text; Bundle = b.Text; Exact = cb.IsChecked == true; DialogResult = true; };
            Button cancel = new Button(); cancel.Content = "Cancel"; cancel.Width = 80; cancel.Height = 24; cancel.Margin = new Thickness(8, 0, 0, 0); cancel.IsCancel = true;
            bp.Children.Add(ok); bp.Children.Add(cancel); p.Children.Add(bp);
            Content = p;
        }
    }

    public class BundleAddMenuExtension : MenuExtension
    {
        public override string TopLevelMenuName { get { return "Tools"; } }
        public override string MenuItemName { get { return "Add assets to bundles..."; } }
        public override RelayCommand MenuItemClicked
        { get { return new RelayCommand(delegate(object o) { BundleAdder.RunUi(); }); } }
    }


    // ==================================================================
    // Export all changes. Read only. For every asset the project changed,
    // added, or put in extra bundles, writes:
    //   changes_index.txt          every changed asset, its state, added bundles,
    //                              and for edited game assets a field-by-field
    //                              list of what differs from vanilla
    //   modded/<asset path>.xml    full contents as in the project
    //   vanilla/<asset path>.xml   full contents of the untouched game asset
    // Res and chunk changes are listed in the index (binary, no xml).
    // ==================================================================
    public static class ChangeExporter
    {
        public static int Ebx, Xml, Res, Chunks, Diffs;

        static string Gid(object o)
        {
            if (o == null) return "null";
            try { MethodInfo mi = o.GetType().GetMethod("GetInstanceGuid", Type.EmptyTypes); if (mi != null) return mi.Invoke(o, null).ToString(); } catch (Exception) { }
            return "?";
        }

        static bool Leaf(Type t)
        {
            return t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(decimal) || t == typeof(Guid)
                || t.Name == "CString" || t.Name == "PointerRef" || t.Name == "FileRef" || t.Name == "ResourceRef" || t.Name == "TypeRef" || t.Name == "BoxedValueRef";
        }

        static string Val(AssetManager am, object v)
        {
            if (v == null) return "null";
            Type t = v.GetType();
            if (t.Name == "PointerRef")
            {
                try
                {
                    object kind = t.GetProperty("Type").GetValue(v, null);
                    string k = kind == null ? "" : kind.ToString();
                    if (k == "Null") return "nullptr";
                    if (k == "Internal") { object io = t.GetProperty("Internal").GetValue(v, null); return "[" + (io == null ? "?" : io.GetType().Name) + "] " + Gid(io); }
                    object ext = t.GetProperty("External").GetValue(v, null);
                    Type et = ext.GetType();
                    Func<string, object> F = n => et.GetField(n) != null ? et.GetField(n).GetValue(ext) : (et.GetProperty(n) != null ? et.GetProperty(n).GetValue(ext, null) : null);
                    object fg = F("FileGuid"), cg = F("ClassGuid");
                    string name = "?";
                    if (fg is Guid) { EbxAssetEntry e = am.GetEbxEntry((Guid)fg); if (e != null) name = e.Name; }
                    return "[Ebx] " + name + " [" + fg + "] [" + cg + "]";
                }
                catch (Exception) { return v.ToString(); }
            }
            if (t == typeof(float)) return ((float)v).ToString("R", CultureInfo.InvariantCulture);
            if (t == typeof(double)) return ((double)v).ToString("R", CultureInfo.InvariantCulture);
            if (t == typeof(uint) || t == typeof(ulong)) return v + " (0x" + string.Format("{0:x8}", v) + ")";
            return Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        static string Esc(string s) { return System.Security.SecurityElement.Escape(s ?? ""); }

        static IEnumerable<PropertyInfo> Props(Type t)
        {
            foreach (PropertyInfo pi in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (pi.GetIndexParameters().Length != 0 || !pi.CanRead) continue;
                if (pi.Name == "__InstanceGuid" || pi.Name == "__Id") continue;
                yield return pi;
            }
        }

        // flat "path = value" lines of one object (for diffing and the xml)
        static void Flat(AssetManager am, object o, string path, int depth, List<KeyValuePair<string, string>> outp)
        {
            if (depth > 40) { outp.Add(new KeyValuePair<string, string>(path, "(too deep)")); return; }
            if (o == null) { outp.Add(new KeyValuePair<string, string>(path, "null")); return; }
            Type t = o.GetType();
            if (Leaf(t)) { outp.Add(new KeyValuePair<string, string>(path, Val(am, o))); return; }
            IList list = o as IList;
            if (list != null)
            {
                outp.Add(new KeyValuePair<string, string>(path + ".Count", list.Count.ToString()));
                for (int i = 0; i < list.Count; i++) Flat(am, list[i], path + "[" + i + "]", depth + 1, outp);
                return;
            }
            foreach (PropertyInfo pi in Props(t))
            {
                object v; try { v = pi.GetValue(o, null); } catch (Exception) { continue; }
                Flat(am, v, path.Length == 0 ? pi.Name : path + "." + pi.Name, depth + 1, outp);
            }
        }

        static void XmlVal(AssetManager am, StringBuilder sb, object o, string ind, int depth)
        {
            if (o == null) { sb.Append("null"); return; }
            Type t = o.GetType();
            if (Leaf(t) || depth > 40) { sb.Append(Esc(Val(am, o))); return; }
            IList list = o as IList;
            sb.Append("\r\n");
            if (list != null)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    sb.Append(ind).Append("<member Index=\"").Append(i).Append("\">");
                    object it = list[i];
                    bool leaf = it == null || Leaf(it.GetType());
                    if (!leaf) { sb.Append("\r\n").Append(ind).Append("    <").Append(it.GetType().Name).Append(">"); XmlVal(am, sb, it, ind + "        ", depth + 1); sb.Append(ind).Append("    </").Append(it.GetType().Name).Append(">\r\n").Append(ind); }
                    else XmlVal(am, sb, it, ind, depth + 1);
                    sb.Append("</member>\r\n");
                }
            }
            else
            {
                foreach (PropertyInfo pi in Props(t))
                {
                    object v; try { v = pi.GetValue(o, null); } catch (Exception) { continue; }
                    IList l2 = v as IList;
                    sb.Append(ind).Append("<").Append(pi.Name);
                    if (l2 != null) sb.Append(" Count=\"").Append(l2.Count).Append("\"");
                    sb.Append(">");
                    XmlVal(am, sb, v, ind + "    ", depth + 1);
                    if (v != null && !Leaf(v.GetType())) sb.Append(ind);
                    sb.Append("</").Append(pi.Name).Append(">\r\n");
                }
            }
        }

        public static string ToXml(AssetManager am, EbxAsset a, string name)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("<!-- ").Append(Esc(name)).Append("   file guid ").Append(a.FileGuid).Append(" -->\r\n");
            foreach (object o in a.Objects)
            {
                if (o == null) continue;
                sb.Append("<").Append(o.GetType().Name).Append(" Guid=\"").Append(Gid(o)).Append("\">");
                XmlVal(am, sb, o, "    ", 0);
                sb.Append("</").Append(o.GetType().Name).Append(">\r\n");
            }
            return sb.ToString();
        }

        static Dictionary<string, List<KeyValuePair<string, string>>> Objs(AssetManager am, EbxAsset a)
        {
            Dictionary<string, List<KeyValuePair<string, string>>> d = new Dictionary<string, List<KeyValuePair<string, string>>>();
            int n = 0;
            foreach (object o in a.Objects)
            {
                if (o == null) continue;
                string key = o.GetType().Name + " [" + Gid(o) + "]";
                if (d.ContainsKey(key)) key += " #" + (++n);
                List<KeyValuePair<string, string>> f = new List<KeyValuePair<string, string>>();
                Flat(am, o, "", 0, f);
                d[key] = f;
            }
            return d;
        }

        public static List<string> Diff(AssetManager am, EbxAsset van, EbxAsset mod, int max)
        {
            List<string> outp = new List<string>();
            var a = Objs(am, van); var b = Objs(am, mod);
            foreach (var kv in b)
            {
                if (outp.Count >= max) break;
                List<KeyValuePair<string, string>> old;
                if (!a.TryGetValue(kv.Key, out old)) { outp.Add("  + new object " + kv.Key + " (" + kv.Value.Count + " fields)"); continue; }
                Dictionary<string, string> od = new Dictionary<string, string>();
                foreach (var p in old) od[p.Key] = p.Value;
                HashSet<string> seen = new HashSet<string>();
                foreach (var p in kv.Value)
                {
                    seen.Add(p.Key);
                    string ov;
                    if (!od.TryGetValue(p.Key, out ov)) outp.Add("  " + kv.Key + "  " + p.Key + "  added: " + p.Value);
                    else if (ov != p.Value) outp.Add("  " + kv.Key + "  " + p.Key + "  " + ov + "  ->  " + p.Value);
                    if (outp.Count >= max) break;
                }
                foreach (var p in old) if (!seen.Contains(p.Key) && outp.Count < max) outp.Add("  " + kv.Key + "  " + p.Key + "  removed (was " + p.Value + ")");
            }
            foreach (var kv in a) if (!b.ContainsKey(kv.Key) && outp.Count < max) outp.Add("  - removed object " + kv.Key);
            if (outp.Count >= max) outp.Add("  ... (more differences; compare the two xml files)");
            return outp;
        }

        static string Bundles(AssetManager am, AssetEntry e)
        {
            List<string> n = new List<string>();
            foreach (int b in e.AddedBundles) { BundleEntry be = am.GetBundleEntry(b); n.Add(be == null ? b.ToString() : be.Name); }
            return string.Join(", ", n.ToArray());
        }

        static string SafePath(string root, string sub, string name)
        {
            string[] parts = name.Replace('\\', '/').Split('/');
            char[] bad = Path.GetInvalidFileNameChars();
            for (int i = 0; i < parts.Length; i++) parts[i] = new string(parts[i].Select(c => bad.Contains(c) ? '_' : c).ToArray());
            string p = Path.Combine(root, sub, Path.Combine(parts)) + ".xml";
            Directory.CreateDirectory(Path.GetDirectoryName(p));
            return p;
        }

        public static string Run(AssetManager am, string folder, bool writeXml, string project, ProgressFn progress)
        {
            Ebx = Xml = Res = Chunks = Diffs = 0;
            StringBuilder idx = new StringBuilder();
            StringBuilder head = new StringBuilder();
            List<string> rows = new List<string>();
            List<EbxAssetEntry> ebx = am.EnumerateEbx().Where(e => e.IsAdded || e.HasModifiedData || e.AddedBundles.Count > 0)
                .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
            int i = 0;
            foreach (EbxAssetEntry e in ebx)
            {
                i++;
                if (progress != null) progress(i + "/" + ebx.Count + "  " + e.Name, ebx.Count == 0 ? -1 : (double)i / ebx.Count);
                Ebx++;
                string state = e.IsAdded ? "NEW" : (e.HasModifiedData ? "EDITED" : "BUNDLE ONLY");
                rows.Add(state.PadRight(12) + (e.Type ?? "").PadRight(32) + " " + e.Name);
                idx.Append("=== ").Append(state).Append("  ").Append(e.Name).Append("   (").Append(e.Type).Append(", file guid ").Append(e.Guid).Append(")\r\n");
                if (e.AddedBundles.Count > 0) idx.Append("  added to bundles: ").Append(Bundles(am, e)).Append("\r\n");
                EbxAsset mod = null, van = null;
                if (e.IsAdded || e.HasModifiedData) { try { mod = am.GetEbx(e); } catch (Exception ex) { idx.Append("  (could not read project version: ").Append(ex.Message).Append(")\r\n"); } }
                if (!e.IsAdded && e.HasModifiedData) { try { van = am.GetEbx(e, true); } catch (Exception ex) { idx.Append("  (could not read vanilla version: ").Append(ex.Message).Append(")\r\n"); } }
                if (mod != null && van != null)
                {
                    List<string> d = Diff(am, van, mod, 400);
                    Diffs += d.Count;
                    if (d.Count == 0) idx.Append("  (data marked edited but no field differs from vanilla)\r\n");
                    foreach (string l in d) idx.Append(l).Append("\r\n");
                }
                else if (mod != null && e.IsAdded) idx.Append("  new asset, ").Append(mod.Objects.Count()).Append(" objects - see modded xml\r\n");
                if (writeXml)
                {
                    try
                    {
                        if (mod != null) { File.WriteAllText(SafePath(folder, "modded", e.Name), ToXml(am, mod, e.Name), new UTF8Encoding(false)); Xml++; }
                        if (van != null) { File.WriteAllText(SafePath(folder, "vanilla", e.Name), ToXml(am, van, e.Name), new UTF8Encoding(false)); Xml++; }
                    }
                    catch (Exception ex) { idx.Append("  (could not write xml: ").Append(ex.Message).Append(")\r\n"); }
                }
                idx.Append("\r\n");
            }
            foreach (ResAssetEntry e in am.EnumerateRes())
            {
                if (!(e.IsAdded || e.HasModifiedData || e.AddedBundles.Count > 0)) continue;
                Res++;
                string state = e.IsAdded ? "NEW" : (e.HasModifiedData ? "EDITED" : "BUNDLE ONLY");
                rows.Add(state.PadRight(12) + ("res " + e.Type).PadRight(32) + " " + e.Name);
                idx.Append("=== ").Append(state).Append("  res ").Append(e.Name).Append("   (").Append(e.Type).Append(")\r\n");
                if (e.AddedBundles.Count > 0) idx.Append("  added to bundles: ").Append(Bundles(am, e)).Append("\r\n");
                idx.Append("\r\n");
            }
            foreach (ChunkAssetEntry e in am.EnumerateChunks())
            {
                if (!(e.IsAdded || e.HasModifiedData || e.AddedBundles.Count > 0)) continue;
                Chunks++;
                string state = e.IsAdded ? "NEW" : (e.HasModifiedData ? "EDITED" : "BUNDLE ONLY");
                rows.Add(state.PadRight(12) + "chunk".PadRight(32) + " " + e.Id);
                if (e.AddedBundles.Count > 0) idx.Append("=== ").Append(state).Append("  chunk ").Append(e.Id).Append("\r\n  added to bundles: ").Append(Bundles(am, e)).Append("\r\n\r\n");
            }
            head.Append("# project changes   project: ").Append(project).Append("\r\n");
            head.Append("# ").Append(Ebx).Append(" ebx, ").Append(Res).Append(" res, ").Append(Chunks).Append(" chunks changed\r\n");
            head.Append("# NEW = asset the project created (duplicated or imported)\r\n# EDITED = game asset whose contents changed (field list below, vanilla -> modded)\r\n# BUNDLE ONLY = game asset only added to extra bundles\r\n\r\n");
            head.Append("## SUMMARY\r\n");
            foreach (string r in rows) head.Append(r).Append("\r\n");
            head.Append("\r\n## DETAILS\r\n\r\n");
            return head.ToString() + idx.ToString();
        }

        public static void RunUi()
        {
            if (App.AssetManager == null) { MessageBox.Show("Load a game and project in Frosty first.", "Export all changes"); return; }
            string project = "project";
            try
            {
                Window w = Application.Current.MainWindow;
                PropertyInfo p = w.GetType().GetProperty("Project", BindingFlags.Public | BindingFlags.Instance);
                FrostyProject proj = p != null ? p.GetValue(w, null) as FrostyProject : null;
                if (proj != null && !string.IsNullOrEmpty(proj.DisplayName)) project = proj.DisplayName;
            }
            catch (Exception) { }
            MessageBoxResult mb = MessageBox.Show("Export every changed asset to XML?\n\nYes = index + modded and vanilla XML of every changed asset\nNo = index only (smaller, quicker)\n\nNothing in the project is changed.", "Export all changes", MessageBoxButton.YesNoCancel);
            if (mb == MessageBoxResult.Cancel) return;
            bool xml = mb == MessageBoxResult.Yes;
            Microsoft.Win32.SaveFileDialog dlg = new Microsoft.Win32.SaveFileDialog();
            dlg.Title = "Choose where to save (a new folder is made next to this file)";
            dlg.Filter = "Text file (*.txt)|*.txt";
            string safe = new string(project.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
            dlg.FileName = "changes_" + safe + ".txt";
            if (dlg.ShowDialog() != true) return;
            string folder = Path.Combine(Path.GetDirectoryName(dlg.FileName), Path.GetFileNameWithoutExtension(dlg.FileName));
            string text = null;
            Exception ex = BusyWindow.Run("Exporting changes", delegate(ProgressFn pr) { Directory.CreateDirectory(folder); text = Run(App.AssetManager, folder, xml, project, pr); });
            if (ex != null) { MessageBox.Show("Failed:\n\n" + ex, "Export all changes"); return; }
            string idxPath = Path.Combine(folder, "changes_index.txt");
            try { File.WriteAllText(idxPath, text, new UTF8Encoding(false)); }
            catch (Exception wex) { MessageBox.Show("Could not write the index:\n\n" + wex.Message, "Export all changes"); return; }
            MessageBox.Show(Ebx + " ebx, " + Res + " res, " + Chunks + " chunks changed.\n" + (xml ? Xml + " XML files written.\n" : "") + "\nFolder:\n" + folder
                + "\n\nRight-click the folder > Send to > Compressed (zipped) folder, then send me the zip.", "Export all changes");
        }
    }

    public class ChangeExportMenuExtension : MenuExtension
    {
        public override string TopLevelMenuName { get { return "Tools"; } }
        public override string MenuItemName { get { return "Export all changes (vs vanilla)..."; } }
        public override RelayCommand MenuItemClicked
        { get { return new RelayCommand(delegate(object o) { ChangeExporter.RunUi(); }); } }
    }

    public class ModeListMenuExtension : MenuExtension
    {
        public override string TopLevelMenuName { get { return "Tools"; } }
        public override string MenuItemName { get { return "Find game-mode lists..."; } }
        public override RelayCommand MenuItemClicked
        { get { return new RelayCommand(delegate(object o) { ModeListFinder.RunUi(); }); } }
    }

    public class BundleListMenuExtension : MenuExtension
    {
        public override string TopLevelMenuName { get { return "Tools"; } }
        public override string MenuItemName { get { return "Export bundle contents list..."; } }
        public override RelayCommand MenuItemClicked
        { get { return new RelayCommand(delegate(object o) { BundleLister.Run(); }); } }
    }

    public class FilterWindow : Window
    {
        public string Filter;
        public FilterWindow() : this("Import bundle assignments", null) { }
        public FilterWindow(string title, string message) : this(title, message, "/modec") { }
        public FilterWindow(string title, string message, string defaultText)
        {
            Title = title; Width = 560; SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize; Background = Theme.Bg;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            try { Owner = Application.Current.MainWindow; } catch (Exception) { }
            StackPanel p = new StackPanel(); p.Margin = new Thickness(14);
            TextBlock t = new TextBlock(); t.Foreground = Theme.Fg; t.TextWrapping = TextWrapping.Wrap;
            t.Text = message ?? ("Copy only the bundle assignments from another .fbmod, for bundles whose name contains this text. "
                + "No asset data is copied. Example: /modec  (every map's ModeC bundle)");
            p.Children.Add(t);
            TextBox box = new TextBox(); box.Text = defaultText; box.Margin = new Thickness(0, 10, 0, 0);
            box.Background = Theme.Fld; box.Foreground = Theme.Fg; box.FontFamily = Theme.Mono;
            p.Children.Add(box);
            StackPanel b = new StackPanel(); b.Orientation = Orientation.Horizontal;
            b.HorizontalAlignment = HorizontalAlignment.Right; b.Margin = new Thickness(0, 12, 0, 0);
            Button ok = new Button(); ok.Content = "Next"; ok.Width = 90; ok.Height = 24; ok.IsDefault = true;
            ok.Click += delegate { Filter = (box.Text ?? "").Trim(); DialogResult = true; };
            Button cancel = new Button(); cancel.Content = "Cancel"; cancel.Width = 80; cancel.Height = 24;
            cancel.Margin = new Thickness(8, 0, 0, 0); cancel.IsCancel = true;
            b.Children.Add(ok); b.Children.Add(cancel);
            p.Children.Add(b);
            Content = p;
        }
    }

    public class FbmodBundlesMenuExtension : MenuExtension
    {
        public override string TopLevelMenuName { get { return "Tools"; } }
        public override string MenuItemName { get { return "Import bundle assignments from .fbmod..."; } }
        public override RelayCommand MenuItemClicked
        { get { return new RelayCommand(delegate(object o) { ImportAction.Run(true); }); } }
    }

    public class FbmodSubsetMenuExtension : MenuExtension
    {
        public override string TopLevelMenuName { get { return "Tools"; } }
        public override string MenuItemName { get { return "Copy one mode's changes from .fbmod..."; } }
        public override RelayCommand MenuItemClicked
        { get { return new RelayCommand(delegate(object o) { ImportAction.Run(false, true); }); } }
    }

    public class FbmodImportMenuExtension : MenuExtension
    {
        public override string TopLevelMenuName { get { return "Tools"; } }
        public override string MenuItemName { get { return "Import .fbmod into project..."; } }
        public override RelayCommand MenuItemClicked
        { get { return new RelayCommand(delegate(object o) { ImportAction.Run(); }); } }
    }
}
