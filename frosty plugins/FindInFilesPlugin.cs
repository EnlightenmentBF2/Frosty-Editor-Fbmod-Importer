// FindInFilesPlugin.cs
// Frosty Editor plugin: search every EBX asset for a string or value, looking
// inside object properties, nested structs, arrays, and connections.
//
//   Tools -> "Find in Files..."
//   or right-click an asset -> "Find in Folder..."
//
// ---------------------------------------------------------------------------
// ENHANCED v2 FEATURES
//   - true reverse-reference GUID search (external PointerRef FileGuid + ClassGuid)
//   - raw GUID/ID search inside loaded EBX objects
//   - References/IDs-only targeted scan
//   - optional metadata search across non-EBX asset catalogs (RES/chunks/other Enumerate* catalogs)
//   - max-depth control for deep object walks
//   - external reference results show BOTH resolved name and raw file/class GUIDs
//
// MATCH MODES
//   Contains  substring match. "400" finds 4000, 14000, 40000.
//   Exact     the WHOLE value must equal the query, nothing before or after.
//             "ModeC" will NOT match "ModeCharlie" or "GameModeC".
//   Number    parses the query as a number and compares numerically against
//             numeric properties only. 4000 will not match 14000, and guids
//             containing "4000" are ignored entirely. Use Tolerance for floats.
//   Regex     .NET regular expression.
//
// ---------------------------------------------------------------------------
// GUID SEARCH  (tick "GUIDs" under Look at)
//   Paste a COMPLETE guid and it resolves straight to its asset with no scan
//   at all - the fastest way to answer "what asset is this guid?". Useful for
//   the guid-named assets mods create, and for chasing pointer refs.
//
//   Partial guids work too in Contains mode, e.g. "3bb48f0a".
//
//   Asset guids are free to search (no loading). Object instance guids - the
//   ones inside a prefab, like 00000000-0000-0000-0000-000000000145 - need the
//   asset loaded, so they only appear when property values or property names
//   are also ticked.
//
//   SHORTCUT: wrap the query in double quotes to force Exact mode, whatever
//   the radio buttons say. Typing  "4000"  or  "ModeC"  (quotes included)
//   returns only values that are exactly that and nothing else.
//
// ---------------------------------------------------------------------------
// NARROWING DOWN  (the main tool for cutting a big result list)
//   "Must ALSO contain"  a result is only kept if this second term is found
//                        too - e.g. search 4000 and also-contain Vader to get
//                        only the hero assets that have both.
//   "Must NOT contain"   drops results where this term is present.
//
//   Both are auto-detected the same way as the quote shortcut:
//     "quoted"  -> exact whole-value match
//     4000      -> Number  (numeric compare, guids can never match)
//     Vader     -> Contains (substring)
//
//   "Extra terms must appear in the same ASSET" is the forgiving setting: the
//   cost and the name can live on different objects in the file. "same OBJECT"
//   is much tighter - both must be fields on the same instance. Start with
//   asset, tighten to object if there is still too much.
//
//   The extra terms also match against the asset's own NAME, so a hero at
//   characters/heroes/vader satisfies "Vader" even if no property says it.
//
// ---------------------------------------------------------------------------
// SCOPE
//   Everything            objects, properties and connections
//   Connections only      only results inside event/property/link connections,
//                         with per-kind ticks
//   Exclude connections   everything EXCEPT connections - useful in blueprints
//                         where wiring drowns out the actual data
//
//   Plus an object type filter (which classes to walk INSIDE an asset) and a
//   property path filter (the path must contain this text).
//
// Connections need no special handling: they are arrays of structs on the
// blueprint object, so the walker reports them as e.g.
//   EventConnections[3].SourceEvent.Name = "OnFired"
//   PropertyConnections[7].Target        = [Ebx] gameplay/foo [guid]
//
// Double-click a result to SHOW it in the data explorer (expands the tree to
// its folder and highlights it, so you can see what lives around it).
// Press Enter, or use Open Asset, to open it in an editor tab instead.
//
// Note: showing in the explorer clears any active explorer filter and the
// "modified only" toggle - that is Frosty's own SelectAsset behaviour, and it
// is what guarantees the asset ends up visible.
//
// SPEED: name-only searching is instant. Ticking "property values" means every
// asset in scope must be loaded and parsed - minutes on a whole game. Only the
// asset-level filters (folder, EBX type, modified-only) reduce that work; the
// scope/path filters just reduce the noise in the results. Cancel returns
// partial results rather than throwing them away.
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
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

using Frosty.Core;
using Frosty.Core.Attributes;
using Frosty.Core.Controls;
using Frosty.Core.Windows;
using FrostySdk.Ebx;
using FrostySdk.IO;
using FrostySdk.Managers;

using FindInFilesPlugin;

[assembly: PluginDisplayName("Find In Files")]
[assembly: PluginAuthor("Anonymous")]
[assembly: PluginVersion("2.0.0.0")]
[assembly: RegisterMenuExtension(typeof(FindInFilesMenuExtension))]
[assembly: RegisterDataExplorerContextMenu(typeof(FindInFolderContextMenuItem))]

namespace FindInFilesPlugin
{
    // ------------------------------------------------------------------
    // Options / results
    // ------------------------------------------------------------------
    public enum MatchMode
    {
        Contains,
        Exact,
        Number,
        Regex
    }

    public enum SearchScope
    {
        Everything,
        ConnectionsOnly,
        ExcludeConnections
    }

    // Where the extra terms have to co-occur with the main hit.
    public enum CoScope
    {
        SameAsset,
        SameObject
    }

    public class SearchOptions
    {
        public string Query = "";
        public MatchMode Mode = MatchMode.Contains;
        public bool MatchCase = false;
        public bool WholeWord = false;          // Contains mode only
        public double Tolerance = 0.0001;       // Number mode only

        public bool SearchAssetNames = true;
        public bool SearchValues = true;
        public bool SearchPropertyNames = false;
        public bool SearchGuids = false;

        // v2: when enabled, only reference/identifier leaves are considered during
        // the deep EBX walk. This is ideal for reverse-reference hunts.
        public bool ReferencesOnly = false;

        // v2: cheap metadata-only search of non-EBX catalogs exposed by the
        // AssetManager (RES, chunks and other Enumerate* catalogs where available).
        public bool SearchOtherCatalogs = false;

        // Extra narrowing terms. A result is only kept if the "also" term is
        // ALSO found, and the "not" term is NOT found, within CoScope.
        public string AlsoContains = "";
        public string NotContains = "";
        public CoScope CoScope = CoScope.SameAsset;

        public SearchScope Scope = SearchScope.Everything;
        public bool EventConnections = true;
        public bool PropertyConnections = true;
        public bool LinkConnections = true;

        public string ObjectTypeFilter = "";    // class name inside the asset
        public string PropertyPathFilter = "";  // path must contain this

        public string Folder = "";
        public bool IncludeSubfolders = true;
        public string TypeFilter = "";          // EBX asset type
        public bool ModifiedOnly = false;

        public int MaxResults = 5000;
        public int MaxDepth = 12;
    }

    public class SearchResult
    {
        public string Asset { get; set; }
        public string Type { get; set; }
        public string Object { get; set; }
        public string Property { get; set; }
        public string Value { get; set; }

        public EbxAssetEntry Entry;
        // Non-EBX catalog entries are held here. EBX results set both fields.
        public object AnyEntry;
        public string Kind { get; set; }
    }

    public class SearchSummary
    {
        public int AssetsScanned;
        public int AssetsFailed;
        public bool Cancelled;
        public bool HitResultLimit;
        public List<SearchResult> Results = new List<SearchResult>();
    }

    // ------------------------------------------------------------------
    // Matching
    // ------------------------------------------------------------------
    public class Matcher
    {
        private readonly MatchMode mode;
        private readonly Regex regex;
        private readonly string literal;
        private readonly StringComparison comparison;
        private readonly double target;
        private readonly double tolerance;

        public Matcher(SearchOptions options)
        {
            mode = options.Mode;
            tolerance = Math.Abs(options.Tolerance);

            comparison = options.MatchCase
                ? StringComparison.Ordinal
                : StringComparison.OrdinalIgnoreCase;

            string query = options.Query;

            if (mode == MatchMode.Number)
            {
                if (!double.TryParse(query.Trim(), NumberStyles.Float | NumberStyles.AllowThousands,
                                     CultureInfo.InvariantCulture, out target))
                {
                    throw new FormatException(
                        "'" + query + "' is not a number. Use Contains or Exact for text.");
                }
                return;
            }

            if (mode == MatchMode.Regex)
            {
                RegexOptions flags = RegexOptions.Compiled;
                if (!options.MatchCase)
                    flags |= RegexOptions.IgnoreCase;
                regex = new Regex(query, flags);    // may throw - caller catches
                return;
            }

            if (mode == MatchMode.Exact)
            {
                literal = query;
                return;
            }

            // Contains
            if (options.WholeWord)
            {
                RegexOptions flags = RegexOptions.Compiled;
                if (!options.MatchCase)
                    flags |= RegexOptions.IgnoreCase;
                regex = new Regex("\\b" + Regex.Escape(query) + "\\b", flags);
            }
            else
            {
                literal = query;
            }
        }

        // Strips the surrounding quotes and forces Exact mode when the user
        // typed  "something"  - returns the cleaned query.
        public static string ApplyQuoteShortcut(string query, ref MatchMode mode)
        {
            if (query == null)
                return "";

            string trimmed = query.Trim();
            if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[trimmed.Length - 1] == '"')
            {
                mode = MatchMode.Exact;
                return trimmed.Substring(1, trimmed.Length - 2);
            }
            return query;
        }

        // Builds a matcher for one of the extra narrowing terms. The mode is
        // auto-detected, since these boxes have no radio buttons of their own:
        //   "quoted"   -> exact whole-value match
        //   4000       -> Number (numeric compare, so guids never match)
        //   Vader      -> Contains (substring)
        // Returns null for an empty term.
        public static Matcher CreateSecondary(string term, bool matchCase, double tolerance)
        {
            if (term == null || term.Trim().Length == 0)
                return null;

            MatchMode mode = MatchMode.Contains;
            string query = ApplyQuoteShortcut(term, ref mode);

            if (mode == MatchMode.Contains)
            {
                double ignored;
                if (double.TryParse(query.Trim(), NumberStyles.Float | NumberStyles.AllowThousands,
                                    CultureInfo.InvariantCulture, out ignored))
                {
                    mode = MatchMode.Number;
                }
            }

            SearchOptions options = new SearchOptions();
            options.Query = query;
            options.Mode = mode;
            options.MatchCase = matchCase;
            options.Tolerance = tolerance;
            return new Matcher(options);
        }

        public bool IsNumberMode
        {
            get { return mode == MatchMode.Number; }
        }

        // Used for asset names and property names (always text).
        public bool IsTextMatch(string text)
        {
            if (text == null)
                return false;

            switch (mode)
            {
                case MatchMode.Number:
                    return false;               // numeric mode ignores names
                case MatchMode.Exact:
                    return string.Equals(text, literal, comparison);
                case MatchMode.Regex:
                    return regex.IsMatch(text);
                default:
                    if (regex != null)          // Contains + whole word
                        return regex.IsMatch(text);
                    return text.IndexOf(literal, comparison) >= 0;
            }
        }

        // Used for property values: gets the raw object too, so Number mode can
        // compare numerically instead of by text.
        public bool IsValueMatch(object raw, string text)
        {
            if (mode != MatchMode.Number)
                return IsTextMatch(text);

            double value;
            if (!TryGetNumber(raw, out value))
                return false;

            return Math.Abs(value - target) <= tolerance;
        }

        private static bool TryGetNumber(object raw, out double value)
        {
            value = 0;
            if (raw == null)
                return false;

            // deliberately excludes enums, guids, strings and resource refs:
            // those are what create false positives on a value hunt
            if (raw is sbyte || raw is byte || raw is short || raw is ushort ||
                raw is int || raw is uint || raw is long || raw is ulong ||
                raw is float || raw is double || raw is decimal)
            {
                try
                {
                    value = Convert.ToDouble(raw, CultureInfo.InvariantCulture);
                    return true;
                }
                catch (Exception)
                {
                    return false;
                }
            }
            return false;
        }
    }

    // ------------------------------------------------------------------
    // Shared helpers
    // ------------------------------------------------------------------
    public static class Util
    {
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

        // Frosty generated types expose GetInstanceGuid() but we avoid `dynamic`
        // so the plugin needs no Microsoft.CSharp reference.
        public static string GetInstanceGuid(object obj)
        {
            try
            {
                MethodInfo mi = obj.GetType().GetMethod("GetInstanceGuid");
                if (mi == null)
                    return "";
                object guid = mi.Invoke(obj, null);
                return (guid == null) ? "" : guid.ToString();
            }
            catch (Exception)
            {
                return "";
            }
        }

        public static bool Contains(string haystack, string needle)
        {
            if (string.IsNullOrEmpty(needle))
                return true;
            if (haystack == null)
                return false;
            return haystack.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }

    // ------------------------------------------------------------------
    // The searcher. No UI in here.
    // ------------------------------------------------------------------
    public class EbxSearcher
    {
        private SearchOptions options;
        private Matcher matcher;
        private Matcher alsoMatcher;
        private Matcher notMatcher;
        private SearchSummary summary;
        private CancellationToken token;

        private EbxAssetEntry currentEntry;
        private string currentObject;
        private int currentObjectIndex;

        // A hit found while walking one asset, held back until the whole asset
        // has been seen - we can't know whether the "also"/"not" terms are
        // present until then.
        private class Pending
        {
            public SearchResult Result;
            public int ObjectIndex;
        }

        private List<Pending> pending = new List<Pending>();
        private bool assetHasAlso;
        private bool assetHasNot;
        private HashSet<int> objectsWithAlso = new HashSet<int>();
        private HashSet<int> objectsWithNot = new HashSet<int>();

        private static readonly Dictionary<Type, PropertyInfo[]> propertyCache =
            new Dictionary<Type, PropertyInfo[]>();

        public SearchSummary Run(SearchOptions inOptions, FrostyTaskWindow task, CancellationToken inToken)
        {
            options = inOptions;
            token = inToken;
            summary = new SearchSummary();
            matcher = new Matcher(options);
            alsoMatcher = Matcher.CreateSecondary(options.AlsoContains, options.MatchCase, options.Tolerance);
            notMatcher = Matcher.CreateSecondary(options.NotContains, options.MatchCase, options.Tolerance);

            List<EbxAssetEntry> entries = Util.CollectEbx(
                options.Folder, options.IncludeSubfolders, options.TypeFilter, options.ModifiedOnly);

            // SHORTCUT: a complete GUID resolves straight to its asset, no scan needed.
            if (options.SearchGuids && !options.ReferencesOnly)
            {
                Guid direct;
                if (Guid.TryParse(options.Query.Trim(), out direct))
                {
                    EbxAssetEntry hit = App.AssetManager.GetEbxEntry(direct);
                    if (hit != null)
                    {
                        SearchResult r = new SearchResult();
                        r.Asset = hit.Name;
                        r.Type = hit.Type;
                        r.Object = "";
                        r.Property = "(exact asset guid)";
                        r.Value = hit.Guid.ToString();
                        r.Entry = hit;
                        r.AnyEntry = hit;
                        r.Kind = "EBX";
                        summary.Results.Add(r);   // added directly so gates can't drop it
                    }
                }
            }

            // GUID searching must deep-walk too: object GUIDs, raw external FileGuid/
            // ClassGuid and GUID-valued properties live inside loaded EBX objects.
            bool needsDeepSearch = options.SearchValues || options.SearchPropertyNames ||
                                   options.SearchGuids || options.ReferencesOnly;

            // the extra terms are tested against property values, so even a
            // name-only search has to load each asset once they're in play
            if (alsoMatcher != null || notMatcher != null)
                needsDeepSearch = true;

            for (int i = 0; i < entries.Count; i++)
            {
                if (token.IsCancellationRequested)
                {
                    summary.Cancelled = true;
                    break;
                }
                if (summary.Results.Count >= options.MaxResults)
                {
                    summary.HitResultLimit = true;
                    break;
                }

                EbxAssetEntry entry = entries[i];
                currentEntry = entry;

                pending.Clear();
                objectsWithAlso.Clear();
                objectsWithNot.Clear();
                assetHasAlso = false;
                assetHasNot = false;
                currentObjectIndex = -1;

                // the extra terms can also be satisfied by the asset's own name,
                // e.g. characters/heroes/vader
                if (alsoMatcher != null && !alsoMatcher.IsNumberMode && alsoMatcher.IsTextMatch(entry.Name))
                    assetHasAlso = true;
                if (notMatcher != null && !notMatcher.IsNumberMode && notMatcher.IsTextMatch(entry.Name))
                    assetHasNot = true;

                if (task != null && (i % 25) == 0)
                    task.Update(entry.Name, (i / (double)entries.Count) * 100.0d);

                // ---- cheap pass: the asset name itself ----
                // skipped unless the scope is Everything, since an asset name is
                // neither a connection nor a property
                if (options.SearchAssetNames &&
                    options.Scope == SearchScope.Everything &&
                    string.IsNullOrEmpty(options.PropertyPathFilter) &&
                    string.IsNullOrEmpty(options.ObjectTypeFilter) &&
                    matcher.IsTextMatch(entry.Name))
                {
                    currentObject = "";
                    AddResult("(asset name)", entry.Name, true);
                }

                // asset GUID - cheap, no loading required
                if (options.SearchGuids &&
                    options.Scope == SearchScope.Everything &&
                    string.IsNullOrEmpty(options.PropertyPathFilter) &&
                    string.IsNullOrEmpty(options.ObjectTypeFilter) &&
                    matcher.IsTextMatch(entry.Guid.ToString()))
                {
                    currentObject = "";
                    AddResult("(asset guid)", entry.Guid.ToString(), true);
                }

                if (!needsDeepSearch)
                {
                    FlushPending();
                    continue;
                }

                // ---- expensive pass: load and walk the object graph ----
                summary.AssetsScanned++;
                try
                {
                    EbxAsset asset = App.AssetManager.GetEbx(entry);
                    if (asset == null || !asset.IsValid)
                    {
                        FlushPending();
                        continue;
                    }

                    int objectIndex = -1;
                    foreach (object obj in asset.Objects)
                    {
                        objectIndex++;

                        if (token.IsCancellationRequested)
                            break;
                        if (obj == null)
                            continue;

                        string typeName = obj.GetType().Name;

                        // object type filter: which classes to walk inside the asset
                        if (!Util.Contains(typeName, options.ObjectTypeFilter))
                            continue;

                        currentObjectIndex = objectIndex;
                        currentObject = typeName + " (" + Util.GetInstanceGuid(obj) + ")";

                        // object instance GUID (the guid shown inside a prefab's objects)
                        if (options.SearchGuids)
                        {
                            string instGuid = Util.GetInstanceGuid(obj);
                            if (instGuid.Length > 0 && matcher.IsTextMatch(instGuid))
                                AddResult("(object guid)", instGuid, false);
                        }

                        WalkObject(obj, "", 0);
                    }
                }
                catch (Exception ex)
                {
                    summary.AssetsFailed++;
                    App.Logger.Log("[Find In Files] could not read {0}: {1}", entry.Name, ex.Message);
                }

                FlushPending();
            }

            // Optional cheap metadata scan of non-EBX catalogs. This does not try
            // to parse RES/chunk payloads; it searches their catalog entry names/IDs.
            if (options.SearchOtherCatalogs && !options.ReferencesOnly &&
                summary.Results.Count < options.MaxResults && !token.IsCancellationRequested)
            {
                ScanOtherCatalogs();
            }

            return summary;
        }

        // ---------------- v2: non-EBX catalog metadata search ----------------
        // Uses reflection deliberately so the plugin remains compatible with older
        // Frosty builds whose AssetManager catalog enumeration APIs differ slightly.
        private void ScanOtherCatalogs()
        {
            // Discover every public Enumerate* catalog API exposed by this Frosty
            // build instead of hard-coding RES/chunk method names. EnumerateEbx is
            // excluded because the main scanner already handles it deeply.
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Type managerType = App.AssetManager.GetType();
            MethodInfo[] methods = managerType.GetMethods(BindingFlags.Public | BindingFlags.Instance);

            for (int m = 0; m < methods.Length; m++)
            {
                if (summary.Results.Count >= options.MaxResults || token.IsCancellationRequested)
                    return;

                MethodInfo mi = methods[m];
                if (!mi.Name.StartsWith("Enumerate", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (mi.Name.Equals("EnumerateEbx", StringComparison.OrdinalIgnoreCase))
                    continue;

                object[] args;
                if (!TryBuildEnumerationArgs(mi, out args))
                    continue;

                object raw;
                try { raw = mi.Invoke(App.AssetManager, args); }
                catch (Exception) { continue; }

                IEnumerable enumerable = raw as IEnumerable;
                if (enumerable == null)
                    continue;

                foreach (object entry in enumerable)
                {
                    if (entry == null)
                        continue;
                    if (summary.Results.Count >= options.MaxResults || token.IsCancellationRequested)
                        return;

                    string key = entry.GetType().FullName + "|" + SafeProperty(entry, "Name") + "|" +
                                 SafeProperty(entry, "Guid") + "|" + SafeProperty(entry, "Id") + "|" +
                                 SafeProperty(entry, "ResourceId");
                    if (!seen.Add(key))
                        continue;

                    SearchCatalogEntry(entry, mi.Name);
                }
            }
        }

        private static bool TryBuildEnumerationArgs(MethodInfo mi, out object[] args)
        {
            ParameterInfo[] ps = mi.GetParameters();
            args = new object[ps.Length];
            for (int i = 0; i < ps.Length; i++)
            {
                Type t = ps[i].ParameterType;
                if (ps[i].IsOptional)
                {
                    args[i] = ps[i].DefaultValue;
                }
                else if (t == typeof(string))
                {
                    args[i] = "";
                }
                else if (t == typeof(bool))
                {
                    args[i] = false;
                }
                else if (t == typeof(int))
                {
                    args[i] = 0;
                }
                else if (t.IsEnum)
                {
                    Array values = Enum.GetValues(t);
                    args[i] = (values.Length > 0) ? values.GetValue(0) : Activator.CreateInstance(t);
                }
                else
                {
                    return false;
                }
            }
            return true;
        }

        private void SearchCatalogEntry(object entry, string source)
        {
            Type et = entry.GetType();
            string scalarEntry = DescribeCatalogScalar(entry);
            string name = FirstNonEmpty(SafeProperty(entry, "Name"), SafeProperty(entry, "Path"), scalarEntry, et.Name);
            string path = SafeProperty(entry, "Path");
            string kind = et.Name;

            // Respect folder/type narrowing where meaningful.
            if (!string.IsNullOrEmpty(options.Folder))
            {
                string combinedPath = string.IsNullOrEmpty(path) ? name : path + "/" + name;
                if (!Util.Contains(combinedPath, options.Folder))
                    return;
            }
            if (!string.IsNullOrEmpty(options.TypeFilter) &&
                !Util.Contains(kind, options.TypeFilter) && !Util.Contains(SafeProperty(entry, "Type"), options.TypeFilter))
                return;

            List<KeyValuePair<string, string>> fields = GetCatalogFields(entry);
            if (!string.IsNullOrEmpty(scalarEntry))
                AddMeta(fields, "Value", scalarEntry);

            bool hasAlso = (alsoMatcher == null);
            bool hasNot = false;
            for (int i = 0; i < fields.Count; i++)
            {
                if (alsoMatcher != null && alsoMatcher.IsTextMatch(fields[i].Value)) hasAlso = true;
                if (notMatcher != null && notMatcher.IsTextMatch(fields[i].Value)) hasNot = true;
            }
            if (!hasAlso || hasNot)
                return;

            for (int i = 0; i < fields.Count; i++)
            {
                string prop = fields[i].Key;
                string val = fields[i].Value;
                bool isNameish = prop.Equals("Name", StringComparison.OrdinalIgnoreCase) ||
                                 prop.Equals("Path", StringComparison.OrdinalIgnoreCase) ||
                                 prop.Equals("Type", StringComparison.OrdinalIgnoreCase);
                bool valueAllowed = isNameish ? options.SearchAssetNames : (options.SearchValues || options.SearchGuids);
                bool hit = valueAllowed && matcher.IsTextMatch(val);
                if (!hit && options.SearchPropertyNames && matcher.IsTextMatch(prop))
                    hit = true;
                if (!hit)
                    continue;

                SearchResult r = new SearchResult();
                r.Asset = name;
                r.Type = kind;
                r.Kind = source;
                r.Object = "";
                r.Property = "(catalog " + prop + ")";
                r.Value = val;
                r.Entry = entry as EbxAssetEntry;
                r.AnyEntry = entry;
                summary.Results.Add(r);
                if (summary.Results.Count >= options.MaxResults)
                {
                    summary.HitResultLimit = true;
                    return;
                }
            }
        }

        private static string DescribeCatalogScalar(object value)
        {
            if (value == null) return "";
            Type t = value.GetType();
            try
            {
                if (value is string || value is Guid || value is CString || t.IsPrimitive || t.IsEnum || value is decimal ||
                    value is FileRef || value is TypeRef || value is AssetClassGuid)
                    return Convert.ToString(value, CultureInfo.InvariantCulture);
                if (value is ResourceRef)
                {
                    ulong id = (ulong)(ResourceRef)value;
                    return id.ToString("X16") + " (" + id.ToString(CultureInfo.InvariantCulture) + ")";
                }
            }
            catch (Exception) { }
            return "";
        }

        private static List<KeyValuePair<string, string>> GetCatalogFields(object entry)
        {
            List<KeyValuePair<string, string>> fields = new List<KeyValuePair<string, string>>();
            if (entry == null) return fields;

            PropertyInfo[] props = entry.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance);
            for (int i = 0; i < props.Length; i++)
            {
                PropertyInfo pi = props[i];
                if (!pi.CanRead || pi.GetIndexParameters().Length != 0)
                    continue;
                object value;
                try { value = pi.GetValue(entry, null); }
                catch (Exception) { continue; }
                if (value == null) continue;

                Type t = value.GetType();
                if (!(value is string) && !(value is Guid) && !(value is CString) &&
                    !t.IsPrimitive && !t.IsEnum && !(value is decimal) &&
                    !(value is ResourceRef) && !(value is FileRef) && !(value is TypeRef) &&
                    !(value is AssetClassGuid))
                    continue;

                string text;
                try
                {
                    if (value is ResourceRef)
                    {
                        ulong id = (ulong)(ResourceRef)value;
                        text = id.ToString("X16") + " (" + id.ToString(CultureInfo.InvariantCulture) + ")";
                    }
                    else
                    {
                        text = Convert.ToString(value, CultureInfo.InvariantCulture);
                    }
                }
                catch (Exception) { continue; }

                AddMeta(fields, pi.Name, text);
            }

            // Some older entry types expose useful fields rather than properties.
            FieldInfo[] rawFields = entry.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance);
            for (int i = 0; i < rawFields.Length; i++)
            {
                object value;
                try { value = rawFields[i].GetValue(entry); }
                catch (Exception) { continue; }
                if (value == null) continue;
                Type t = value.GetType();
                if (!(value is string) && !(value is Guid) && !t.IsPrimitive && !t.IsEnum && !(value is decimal))
                    continue;
                string text;
                try { text = Convert.ToString(value, CultureInfo.InvariantCulture); }
                catch (Exception) { continue; }
                AddMeta(fields, rawFields[i].Name, text);
            }
            return fields;
        }

        private static void AddMeta(List<KeyValuePair<string, string>> list, string name, string value)
        {
            if (!string.IsNullOrEmpty(value))
                list.Add(new KeyValuePair<string, string>(name, value));
        }

        private static string SafeProperty(object obj, string name)
        {
            try
            {
                PropertyInfo pi = obj.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                if (pi == null || !pi.CanRead || pi.GetIndexParameters().Length != 0)
                    return "";
                object value = pi.GetValue(obj, null);
                return value == null ? "" : Convert.ToString(value, CultureInfo.InvariantCulture);
            }
            catch (Exception) { return ""; }
        }

        private static string FirstNonEmpty(params string[] values)
        {
            for (int i = 0; i < values.Length; i++)
                if (!string.IsNullOrEmpty(values[i])) return values[i];
            return "";
        }

        // Decides which of this asset's hits survive the "also"/"not" gates,
        // then moves them into the real result list.
        private void FlushPending()
        {
            for (int i = 0; i < pending.Count; i++)
            {
                if (summary.Results.Count >= options.MaxResults)
                {
                    summary.HitResultLimit = true;
                    break;
                }

                Pending p = pending[i];

                if (alsoMatcher != null)
                {
                    bool satisfied = (options.CoScope == CoScope.SameObject)
                        ? (p.ObjectIndex >= 0 && objectsWithAlso.Contains(p.ObjectIndex)) || assetHasAlso && p.ObjectIndex < 0
                        : assetHasAlso;

                    if (!satisfied)
                        continue;
                }

                if (notMatcher != null)
                {
                    bool excluded = (options.CoScope == CoScope.SameObject)
                        ? (p.ObjectIndex >= 0 && objectsWithNot.Contains(p.ObjectIndex)) || assetHasNot && p.ObjectIndex < 0
                        : assetHasNot;

                    if (excluded)
                        continue;
                }

                summary.Results.Add(p.Result);
            }

            pending.Clear();
        }

        private static PropertyInfo[] GetProperties(Type type)
        {
            lock (propertyCache)
            {
                PropertyInfo[] cached;
                if (propertyCache.TryGetValue(type, out cached))
                    return cached;

                PropertyInfo[] all = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
                List<PropertyInfo> usable = new List<PropertyInfo>();
                for (int i = 0; i < all.Length; i++)
                {
                    if (!all[i].CanRead)
                        continue;
                    if (all[i].GetIndexParameters().Length != 0)
                        continue;
                    usable.Add(all[i]);
                }

                PropertyInfo[] result = usable.ToArray();
                propertyCache[type] = result;
                return result;
            }
        }

        private void WalkObject(object obj, string path, int depth)
        {
            if (obj == null || depth > options.MaxDepth)
                return;
            if (pending.Count >= options.MaxResults || token.IsCancellationRequested)
                return;

            PropertyInfo[] properties = GetProperties(obj.GetType());
            for (int i = 0; i < properties.Length; i++)
            {
                PropertyInfo pi = properties[i];

                object value;
                try { value = pi.GetValue(obj, null); }
                catch (Exception) { continue; }

                string childPath = string.IsNullOrEmpty(path) ? pi.Name : path + "." + pi.Name;
                WalkValue(value, childPath, pi.Name, depth + 1);
            }
        }

        private void WalkValue(object value, string path, string memberName, int depth)
        {
            if (depth > options.MaxDepth)
                return;
            if (pending.Count >= options.MaxResults || token.IsCancellationRequested)
                return;

            if (options.SearchPropertyNames && !options.ReferencesOnly && memberName != null && matcher.IsTextMatch(memberName))
                AddResult(path, Describe(value), false);

            if (value == null)
                return;

            // arrays / lists
            IList list = value as IList;
            if (list != null && !(value is string))
            {
                for (int i = 0; i < list.Count; i++)
                {
                    WalkValue(list[i], path + "[" + i + "]", null, depth + 1);
                    if (pending.Count >= options.MaxResults || token.IsCancellationRequested)
                        return;
                }
                return;
            }

            // v2: PointerRef gets special treatment. For EXTERNAL pointers we search
            // the raw FileGuid (the referenced asset GUID), raw ClassGuid, resolved
            // asset name, and friendly display text independently. This makes exact
            // GUID reverse-reference searches work correctly.
            if (value is PointerRef)
            {
                HandlePointerRef((PointerRef)value, path);
                return;
            }

            string text;
            if (TryDescribeLeaf(value, out text))
            {
                bool isGuidLike = value is Guid || value is AssetClassGuid;
                bool isIdLike = isGuidLike || value is ResourceRef || value is FileRef || value is TypeRef;

                if (!options.ReferencesOnly || isIdLike)
                {
                    bool mainHit = false;
                    if (options.SearchValues && matcher.IsValueMatch(value, text))
                        mainHit = true;
                    if (options.SearchGuids && isGuidLike && matcher.IsTextMatch(text))
                        mainHit = true;

                    if (mainHit)
                        AddResult(path, text, false);

                    MarkSecondary(value, text);
                }
                return;
            }

            // struct or nested object - recurse.
            // We never follow PointerRef.Internal: those objects are already in
            // asset.Objects, so skipping them avoids cycles for free.
            WalkObject(value, path, depth);
        }

        private void HandlePointerRef(PointerRef pointer, string path)
        {
            try
            {
                if (pointer.Type == PointerRefType.Null)
                    return;

                if (pointer.Type == PointerRefType.Internal)
                {
                    object target = pointer.Internal;
                    if (target == null)
                        return;
                    string instGuid = Util.GetInstanceGuid(target);
                    string internalDisplay = "[" + target.GetType().Name + "] " + instGuid;
                    bool hit = options.SearchValues && matcher.IsTextMatch(internalDisplay);
                    if (options.SearchGuids && instGuid.Length > 0 && matcher.IsTextMatch(instGuid))
                        hit = true;
                    if (hit)
                        AddResult(path, internalDisplay, false);
                    MarkSecondaryText(internalDisplay);
                    if (instGuid.Length > 0) MarkSecondaryText(instGuid);
                    return;
                }

                EbxImportReference import = pointer.External;
                string fileGuid = import.FileGuid.ToString();
                string classGuid = import.ClassGuid.ToString();
                EbxAssetEntry external = App.AssetManager.GetEbxEntry(import.FileGuid);
                string name = (external != null) ? external.Name : "";
                string friendlyName = (external != null) ? external.Name : fileGuid;
                string externalDisplay = "[Ebx] " + friendlyName + " [class=" + classGuid + "] [file=" + fileGuid + "]";

                bool mainHit = false;
                if (options.SearchValues)
                {
                    if (matcher.IsTextMatch(externalDisplay) ||
                        (name.Length > 0 && matcher.IsTextMatch(name)) ||
                        matcher.IsTextMatch(fileGuid) || matcher.IsTextMatch(classGuid))
                        mainHit = true;
                }
                if (options.SearchGuids && (matcher.IsTextMatch(fileGuid) || matcher.IsTextMatch(classGuid)))
                    mainHit = true;

                if (mainHit)
                    AddResult(path + " (external ref)", externalDisplay, false);

                MarkSecondaryText(externalDisplay);
                if (name.Length > 0) MarkSecondaryText(name);
                MarkSecondaryText(fileGuid);
                MarkSecondaryText(classGuid);
            }
            catch (Exception)
            {
                // Keep a bad pointer from aborting the whole asset scan.
            }
        }

        private void MarkSecondary(object raw, string text)
        {
            if (alsoMatcher != null && alsoMatcher.IsValueMatch(raw, text))
            {
                assetHasAlso = true;
                if (currentObjectIndex >= 0) objectsWithAlso.Add(currentObjectIndex);
            }
            if (notMatcher != null && notMatcher.IsValueMatch(raw, text))
            {
                assetHasNot = true;
                if (currentObjectIndex >= 0) objectsWithNot.Add(currentObjectIndex);
            }
        }

        private void MarkSecondaryText(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (alsoMatcher != null && alsoMatcher.IsTextMatch(text))
            {
                assetHasAlso = true;
                if (currentObjectIndex >= 0) objectsWithAlso.Add(currentObjectIndex);
            }
            if (notMatcher != null && notMatcher.IsTextMatch(text))
            {
                assetHasNot = true;
                if (currentObjectIndex >= 0) objectsWithNot.Add(currentObjectIndex);
            }
        }

        private static bool TryDescribeLeaf(object value, out string text)
        {
            text = null;
            if (value == null)
                return false;

            Type type = value.GetType();

            if (value is string)
            {
                text = (string)value;
                return true;
            }
            if (value is CString)
            {
                string s = (string)(CString)value;
                text = (s == null) ? "" : s;
                return true;
            }
            if (value is Guid)
            {
                text = value.ToString();
                return true;
            }
            if (type.IsEnum)
            {
                text = value.ToString();
                return true;
            }
            if (type.IsPrimitive || value is decimal)
            {
                text = Convert.ToString(value, CultureInfo.InvariantCulture);
                return true;
            }
            if (value is PointerRef)
            {
                text = DescribePointer((PointerRef)value);
                return true;
            }
            if (value is ResourceRef)
            {
                ulong id = (ulong)(ResourceRef)value;
                text = id.ToString("X16") + " (" + id.ToString(CultureInfo.InvariantCulture) + ")";
                return true;
            }
            if (value is FileRef || value is TypeRef || value is AssetClassGuid)
            {
                text = value.ToString();
                return true;
            }

            return false;   // composite - caller recurses
        }

        private static string DescribePointer(PointerRef pointer)
        {
            try
            {
                if (pointer.Type == PointerRefType.Null)
                    return "(null)";

                if (pointer.Type == PointerRefType.Internal)
                {
                    object target = pointer.Internal;
                    if (target == null)
                        return "(null)";
                    return "[" + target.GetType().Name + "] " + Util.GetInstanceGuid(target);
                }

                EbxImportReference import = pointer.External;
                EbxAssetEntry external = App.AssetManager.GetEbxEntry(import.FileGuid);
                string name = (external != null) ? external.Name : import.FileGuid.ToString();
                return "[Ebx] " + name + " [" + import.ClassGuid + "]";
            }
            catch (Exception)
            {
                return "(pointer)";
            }
        }

        private static string Describe(object value)
        {
            string text;
            if (TryDescribeLeaf(value, out text))
                return text;
            if (value == null)
                return "(null)";
            IList list = value as IList;
            if (list != null)
                return "(" + list.Count + " item(s))";
            return "(" + value.GetType().Name + ")";
        }

        // ---- connection classification, purely by property path ----
        private static bool IsEventConnection(string path)
        {
            return Util.Contains(path, "EventConnection");
        }

        private static bool IsPropertyConnection(string path)
        {
            return Util.Contains(path, "PropertyConnection");
        }

        private static bool IsLinkConnection(string path)
        {
            return Util.Contains(path, "LinkConnection");
        }

        private static bool IsAnyConnection(string path)
        {
            return Util.Contains(path, "Connection");
        }

        private bool PassesScope(string path)
        {
            switch (options.Scope)
            {
                case SearchScope.ConnectionsOnly:
                    if (!IsAnyConnection(path))
                        return false;
                    if (IsEventConnection(path))
                        return options.EventConnections;
                    if (IsPropertyConnection(path))
                        return options.PropertyConnections;
                    if (IsLinkConnection(path))
                        return options.LinkConnections;
                    return true;    // some other *Connection* array

                case SearchScope.ExcludeConnections:
                    return !IsAnyConnection(path);

                default:
                    return true;
            }
        }

        private void AddResult(string path, string value, bool isAssetName)
        {
            if (!isAssetName)
            {
                if (!PassesScope(path))
                    return;
                if (!Util.Contains(path, options.PropertyPathFilter))
                    return;
            }

            if (value != null && value.Length > 400)
                value = value.Substring(0, 400) + "...";

            SearchResult result = new SearchResult();
            result.Asset = currentEntry.Name;
            result.Type = currentEntry.Type;
            result.Kind = "EBX";
            result.Object = currentObject;
            result.Property = path;
            result.Value = value;
            result.Entry = currentEntry;
            result.AnyEntry = currentEntry;

            // held back until the whole asset is walked - see FlushPending
            Pending p = new Pending();
            p.Result = result;
            p.ObjectIndex = isAssetName ? -1 : currentObjectIndex;
            pending.Add(p);
        }
    }

    // ------------------------------------------------------------------
    // The search window, built in code (csc.exe cannot compile XAML).
    // Modeless, so you can keep it open and double-click through results.
    // ------------------------------------------------------------------
    public class FindInFilesWindow : Window
    {
        private static readonly Brush WindowBg = new SolidColorBrush(Color.FromRgb(0x38, 0x38, 0x38));
        private static readonly Brush FieldBg = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x2A));
        private static readonly Brush FieldBorder = new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x55));
        private static readonly Brush TextFg = new SolidColorBrush(Color.FromRgb(0xDC, 0xDC, 0xDC));
        private static readonly Brush DimFg = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A));

        public static FindInFilesWindow Instance;

        private TextBox queryBox;
        private TextBox folderBox;
        private TextBox typeBox;
        private TextBox objectTypeBox;
        private TextBox pathFilterBox;
        private TextBox alsoBox;
        private TextBox notBox;
        private RadioButton coSameAsset;
        private RadioButton coSameObject;
        private TextBox maxResultsBox;
        private TextBox maxDepthBox;
        private TextBox toleranceBox;

        private RadioButton modeContains;
        private RadioButton modeExact;
        private RadioButton modeNumber;
        private RadioButton modeRegex;

        private RadioButton scopeAll;
        private RadioButton scopeConnections;
        private RadioButton scopeNoConnections;

        private CheckBox eventConnBox;
        private CheckBox propConnBox;
        private CheckBox linkConnBox;

        private CheckBox matchCaseBox;
        private CheckBox wholeWordBox;
        private CheckBox namesBox;
        private CheckBox valuesBox;
        private CheckBox propNamesBox;
        private CheckBox guidsBox;
        private CheckBox refsOnlyBox;
        private CheckBox otherCatalogsBox;
        private CheckBox subfoldersBox;
        private CheckBox modifiedOnlyBox;

        private ListView resultsList;
        private TextBlock statusBlock;

        private List<SearchResult> results = new List<SearchResult>();

        public FindInFilesWindow(string initialFolder)
        {
            Title = "Find in Files v2 - Assets & References";
            Width = 1220;
            Height = 830;
            Background = WindowBg;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;

            try { Owner = Application.Current.MainWindow; }
            catch (Exception) { }

            Grid root = new Grid();
            root.Margin = new Thickness(12);
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition());
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            StackPanel top = new StackPanel();

            // ---- query ----
            top.Children.Add(Label("Search for   (wrap in \"quotes\" to force an exact whole-value match)"));

            Grid queryGrid = new Grid();
            queryGrid.ColumnDefinitions.Add(new ColumnDefinition());
            queryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            queryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            queryBox = Field("");
            queryBox.KeyDown += delegate(object s, System.Windows.Input.KeyEventArgs e)
            {
                if (e.Key == System.Windows.Input.Key.Enter)
                    RunSearch();
            };
            Grid.SetColumn(queryBox, 0);
            queryGrid.Children.Add(queryBox);

            Button searchButton = new Button();
            searchButton.Content = "Search";
            searchButton.Width = 90;
            searchButton.Height = 24;
            searchButton.Margin = new Thickness(6, 0, 0, 0);
            searchButton.IsDefault = true;
            searchButton.Click += delegate { RunSearch(); };
            Grid.SetColumn(searchButton, 1);
            queryGrid.Children.Add(searchButton);

            Button refsButton = new Button();
            refsButton.Content = "Reverse Refs";
            refsButton.Width = 105;
            refsButton.Height = 24;
            refsButton.Margin = new Thickness(6, 0, 0, 0);
            refsButton.Click += delegate
            {
                // Preset for the common modding task: "what references this GUID/path?"
                if (valuesBox != null) valuesBox.IsChecked = true;
                if (guidsBox != null) guidsBox.IsChecked = true;
                if (refsOnlyBox != null) refsOnlyBox.IsChecked = true;
                RunSearch();
            };
            Grid.SetColumn(refsButton, 2);
            queryGrid.Children.Add(refsButton);

            top.Children.Add(queryGrid);

            // ---- match mode ----
            modeContains = Radio("Contains", "mode", true);
            modeExact = Radio("Exact (whole value)", "mode", false);
            modeNumber = Radio("Number", "mode", false);
            modeRegex = Radio("Regex", "mode", false);
            top.Children.Add(Row(Caption("Match:"), modeContains, modeExact, modeNumber, modeRegex));

            matchCaseBox = Check("Match case", false);
            wholeWordBox = Check("Whole word (Contains only)", false);
            top.Children.Add(Row(matchCaseBox, wholeWordBox,
                Caption("Tolerance:"), toleranceBox = SmallField("0.0001", 80)));

            // ---- what to search ----
            namesBox = Check("Asset names", true);
            valuesBox = Check("Property values", true);
            propNamesBox = Check("Property names", false);
            guidsBox = Check("GUIDs / raw reference IDs", false);
            top.Children.Add(Row(Caption("Look at:"), namesBox, valuesBox, propNamesBox, guidsBox));

            refsOnlyBox = Check("References / IDs only (targeted reverse-ref scan)", false);
            otherCatalogsBox = Check("Also search non-EBX catalog names/IDs (RES, chunks, etc.)", false);
            top.Children.Add(Row(refsOnlyBox, otherCatalogsBox));

            // ---- scope ----
            scopeAll = Radio("Everything", "scope", true);
            scopeConnections = Radio("Connections only", "scope", false);
            scopeNoConnections = Radio("Exclude connections", "scope", false);
            top.Children.Add(Row(Caption("Scope:"), scopeAll, scopeConnections, scopeNoConnections));

            eventConnBox = Check("Event", true);
            propConnBox = Check("Property", true);
            linkConnBox = Check("Link", true);
            top.Children.Add(Row(Caption("Connection kinds:"), eventConnBox, propConnBox, linkConnBox));

            // ---- filters ----
            Grid filters = new Grid();
            filters.Margin = new Thickness(0, 10, 0, 0);
            filters.ColumnDefinitions.Add(new ColumnDefinition());
            filters.ColumnDefinitions.Add(new ColumnDefinition());
            filters.ColumnDefinitions.Add(new ColumnDefinition());
            filters.ColumnDefinitions.Add(new ColumnDefinition());

            folderBox = Field((initialFolder == null) ? "" : initialFolder.Trim('/'));
            filters.Children.Add(FilterCell("Folder (blank = all)", folderBox, 0));

            typeBox = Field("");
            filters.Children.Add(FilterCell("EBX asset type", typeBox, 1));

            objectTypeBox = Field("");
            filters.Children.Add(FilterCell("Object class inside asset", objectTypeBox, 2));

            pathFilterBox = Field("");
            filters.Children.Add(FilterCell("Property path contains", pathFilterBox, 3));

            top.Children.Add(filters);

            // ---- narrowing terms ----
            Grid narrow = new Grid();
            narrow.Margin = new Thickness(0, 10, 0, 0);
            narrow.ColumnDefinitions.Add(new ColumnDefinition());
            narrow.ColumnDefinitions.Add(new ColumnDefinition());

            alsoBox = Field("");
            narrow.Children.Add(FilterCell("Must ALSO contain (e.g. Vader)", alsoBox, 0));

            notBox = Field("");
            narrow.Children.Add(FilterCell("Must NOT contain", notBox, 1));

            top.Children.Add(narrow);

            coSameAsset = Radio("in the same asset", "coscope", true);
            coSameObject = Radio("in the same object", "coscope", false);
            top.Children.Add(Row(Caption("Extra terms must appear:"), coSameAsset, coSameObject));

            subfoldersBox = Check("Include subfolders", true);
            modifiedOnlyBox = Check("Modified assets only", false);
            top.Children.Add(Row(subfoldersBox, modifiedOnlyBox,
                Caption("Max results:"), maxResultsBox = SmallField("5000", 90),
                Caption("Max depth:"), maxDepthBox = SmallField("12", 60)));

            Grid.SetRow(top, 0);
            root.Children.Add(top);

            // ---- results ----
            resultsList = new ListView();
            resultsList.Margin = new Thickness(0, 12, 0, 0);
            resultsList.Background = FieldBg;
            resultsList.Foreground = TextFg;
            resultsList.BorderBrush = FieldBorder;
            resultsList.MouseDoubleClick += delegate { RevealSelected(); };
            resultsList.KeyDown += delegate(object snd, System.Windows.Input.KeyEventArgs ev)
            {
                if (ev.Key == System.Windows.Input.Key.Enter)
                    OpenSelected();
            };

            GridView grid = new GridView();
            grid.Columns.Add(Column("Asset", "Asset", 300));
            grid.Columns.Add(Column("Kind", "Kind", 90));
            grid.Columns.Add(Column("Type", "Type", 125));
            grid.Columns.Add(Column("Object", "Object", 190));
            grid.Columns.Add(Column("Property", "Property", 250));
            grid.Columns.Add(Column("Value", "Value", 260));
            resultsList.View = grid;

            Grid.SetRow(resultsList, 1);
            root.Children.Add(resultsList);

            // ---- bottom ----
            Grid bottom = new Grid();
            bottom.Margin = new Thickness(0, 10, 0, 0);
            bottom.ColumnDefinitions.Add(new ColumnDefinition());
            bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            statusBlock = new TextBlock();
            statusBlock.Foreground = DimFg;
            statusBlock.FontSize = 11;
            statusBlock.VerticalAlignment = VerticalAlignment.Center;
            statusBlock.TextWrapping = TextWrapping.Wrap;
            statusBlock.Text = "Tip: for reverse references, paste a full asset GUID or path, tick GUIDs/raw IDs + References/IDs only.";
            Grid.SetColumn(statusBlock, 0);
            bottom.Children.Add(statusBlock);

            StackPanel buttons = new StackPanel();
            buttons.Orientation = Orientation.Horizontal;
            buttons.HorizontalAlignment = HorizontalAlignment.Right;

            buttons.Children.Add(SmallButton("Show in Explorer", 118, delegate { RevealSelected(); }, 0));
            buttons.Children.Add(SmallButton("Open Asset", 100, delegate { OpenSelected(); }, 8));
            buttons.Children.Add(SmallButton("Copy Value", 100, delegate { CopySelected(); }, 8));
            buttons.Children.Add(SmallButton("Save as CSV", 100, delegate { SaveCsv(); }, 8));

            Button closeButton = SmallButton("Close", 90, delegate { Close(); }, 8);
            closeButton.IsCancel = true;
            buttons.Children.Add(closeButton);

            Grid.SetColumn(buttons, 1);
            bottom.Children.Add(buttons);

            Grid.SetRow(bottom, 2);
            root.Children.Add(bottom);

            Content = root;

            Closed += delegate { Instance = null; };
            Loaded += delegate { queryBox.Focus(); };
        }

        public void SetFolder(string folder)
        {
            if (folderBox != null && !string.IsNullOrEmpty(folder))
                folderBox.Text = folder.Trim('/');
        }

        // ---------------- small UI builders ----------------
        private static GridViewColumn Column(string header, string property, double width)
        {
            GridViewColumn column = new GridViewColumn();
            column.Header = header;
            column.Width = width;
            column.DisplayMemberBinding = new System.Windows.Data.Binding(property);
            return column;
        }

        private TextBlock Label(string text)
        {
            TextBlock tb = new TextBlock();
            tb.Text = text;
            tb.Foreground = TextFg;
            tb.Margin = new Thickness(0, 8, 0, 4);
            return tb;
        }

        private TextBlock Caption(string text)
        {
            TextBlock tb = new TextBlock();
            tb.Text = text;
            tb.Foreground = DimFg;
            tb.VerticalAlignment = VerticalAlignment.Center;
            tb.Margin = new Thickness(0, 0, 10, 0);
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

        private TextBox SmallField(string text, double width)
        {
            TextBox box = Field(text);
            box.Width = width;
            box.VerticalAlignment = VerticalAlignment.Center;
            box.Margin = new Thickness(0, 0, 18, 0);
            return box;
        }

        private CheckBox Check(string text, bool isChecked)
        {
            CheckBox box = new CheckBox();
            box.Content = text;
            box.IsChecked = isChecked;
            box.Foreground = TextFg;
            box.Margin = new Thickness(0, 0, 18, 0);
            box.VerticalAlignment = VerticalAlignment.Center;
            return box;
        }

        private RadioButton Radio(string text, string group, bool isChecked)
        {
            RadioButton button = new RadioButton();
            button.Content = text;
            button.GroupName = group;
            button.IsChecked = isChecked;
            button.Foreground = TextFg;
            button.Margin = new Thickness(0, 0, 18, 0);
            button.VerticalAlignment = VerticalAlignment.Center;
            return button;
        }

        private Button SmallButton(string text, double width, RoutedEventHandler handler, double leftMargin)
        {
            Button button = new Button();
            button.Content = text;
            button.Width = width;
            button.Height = 24;
            button.Margin = new Thickness(leftMargin, 0, 0, 0);
            button.Click += handler;
            return button;
        }

        private StackPanel Row(params UIElement[] children)
        {
            StackPanel panel = new StackPanel();
            panel.Orientation = Orientation.Horizontal;
            panel.Margin = new Thickness(0, 10, 0, 0);
            for (int i = 0; i < children.Length; i++)
                panel.Children.Add(children[i]);
            return panel;
        }

        private StackPanel FilterCell(string caption, TextBox box, int column)
        {
            StackPanel panel = new StackPanel();
            panel.Margin = new Thickness(column == 0 ? 0 : 8, 0, 0, 0);
            panel.Children.Add(Label(caption));
            panel.Children.Add(box);
            Grid.SetColumn(panel, column);
            return panel;
        }

        // ---------------- actions ----------------
        private void RunSearch()
        {
            if (string.IsNullOrEmpty(queryBox.Text))
            {
                MessageBox.Show("Type something to search for.", "Find in Files");
                return;
            }

            SearchOptions options = new SearchOptions();

            MatchMode mode = MatchMode.Contains;
            if (modeExact.IsChecked == true) mode = MatchMode.Exact;
            else if (modeNumber.IsChecked == true) mode = MatchMode.Number;
            else if (modeRegex.IsChecked == true) mode = MatchMode.Regex;

            // "quoted" forces exact, whatever the radio buttons say
            string query = Matcher.ApplyQuoteShortcut(queryBox.Text, ref mode);

            options.Query = query;
            options.Mode = mode;
            options.MatchCase = matchCaseBox.IsChecked == true;
            options.WholeWord = wholeWordBox.IsChecked == true;

            double tolerance;
            if (!double.TryParse(toleranceBox.Text.Trim(), NumberStyles.Float,
                                 CultureInfo.InvariantCulture, out tolerance) || tolerance < 0)
                tolerance = 0.0001;
            options.Tolerance = tolerance;

            options.SearchAssetNames = namesBox.IsChecked == true;
            options.SearchValues = valuesBox.IsChecked == true;
            options.SearchPropertyNames = propNamesBox.IsChecked == true;
            options.SearchGuids = guidsBox.IsChecked == true;
            options.ReferencesOnly = refsOnlyBox.IsChecked == true;
            options.SearchOtherCatalogs = otherCatalogsBox.IsChecked == true;

            // References-only implies a deep identifier/reference search even if
            // the user forgot to tick Property values/GUIDs explicitly.
            if (options.ReferencesOnly)
            {
                options.SearchGuids = true;
                options.SearchValues = true;
            }

            if (scopeConnections.IsChecked == true) options.Scope = SearchScope.ConnectionsOnly;
            else if (scopeNoConnections.IsChecked == true) options.Scope = SearchScope.ExcludeConnections;
            else options.Scope = SearchScope.Everything;

            options.EventConnections = eventConnBox.IsChecked == true;
            options.PropertyConnections = propConnBox.IsChecked == true;
            options.LinkConnections = linkConnBox.IsChecked == true;

            options.ObjectTypeFilter = objectTypeBox.Text.Trim();
            options.PropertyPathFilter = pathFilterBox.Text.Trim();

            options.AlsoContains = alsoBox.Text.Trim();
            options.NotContains = notBox.Text.Trim();
            options.CoScope = (coSameObject.IsChecked == true) ? CoScope.SameObject : CoScope.SameAsset;

            options.Folder = folderBox.Text.Trim('/');
            options.IncludeSubfolders = subfoldersBox.IsChecked == true;
            options.TypeFilter = typeBox.Text.Trim();
            options.ModifiedOnly = modifiedOnlyBox.IsChecked == true;

            int maxResults;
            if (!int.TryParse(maxResultsBox.Text.Trim(), out maxResults) || maxResults < 1)
                maxResults = 5000;
            options.MaxResults = maxResults;

            int maxDepth;
            if (!int.TryParse(maxDepthBox.Text.Trim(), out maxDepth) || maxDepth < 1)
                maxDepth = 12;
            if (maxDepth > 64) maxDepth = 64;
            options.MaxDepth = maxDepth;

            if (!options.SearchAssetNames && !options.SearchValues &&
                !options.SearchPropertyNames && !options.SearchGuids)
            {
                MessageBox.Show("Tick at least one of asset names, property values, property names or GUIDs.",
                    "Find in Files");
                return;
            }

            if (options.Scope == SearchScope.ConnectionsOnly &&
                !options.EventConnections && !options.PropertyConnections && !options.LinkConnections)
            {
                MessageBox.Show("Connections only is selected but no connection kinds are ticked.",
                    "Find in Files");
                return;
            }

            // validate the patterns before kicking off a long job
            try
            {
                new Matcher(options);
                Matcher.CreateSecondary(options.AlsoContains, options.MatchCase, options.Tolerance);
                Matcher.CreateSecondary(options.NotContains, options.MatchCase, options.Tolerance);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Cannot search for that:\n\n" + ex.Message, "Find in Files");
                return;
            }

            SearchSummary summary = null;
            CancellationTokenSource cts = new CancellationTokenSource();

            FrostyTaskWindow.Show("Searching", "",
                delegate(FrostyTaskWindow task)
                {
                    EbxSearcher searcher = new EbxSearcher();
                    summary = searcher.Run(options, task, cts.Token);
                },
                true,
                delegate(FrostyTaskWindow task)
                {
                    cts.Cancel();
                });

            if (summary == null)
                return;

            results = summary.Results;
            resultsList.ItemsSource = null;
            resultsList.ItemsSource = results;

            StringBuilder status = new StringBuilder();
            status.Append(results.Count);
            status.Append(" result(s)");
            if (summary.AssetsScanned > 0)
            {
                status.Append(" in ");
                status.Append(summary.AssetsScanned);
                status.Append(" asset(s) scanned");
            }
            if (summary.AssetsFailed > 0)
            {
                status.Append(", ");
                status.Append(summary.AssetsFailed);
                status.Append(" unreadable");
            }
            if (mode == MatchMode.Exact && queryBox.Text.Trim().StartsWith("\""))
                status.Append(" [exact: \"" + options.Query + "\"]");
            if (options.AlsoContains.Length > 0)
                status.Append(" [+also '" + options.AlsoContains + "']");
            if (options.NotContains.Length > 0)
                status.Append(" [-not '" + options.NotContains + "']");
            if (options.AlsoContains.Length > 0 || options.NotContains.Length > 0)
                status.Append(options.CoScope == CoScope.SameObject ? " per-object" : " per-asset");
            if (summary.Cancelled)
                status.Append(" - CANCELLED, partial results");
            if (options.ReferencesOnly)
                status.Append(" [references/IDs only]");
            if (options.SearchOtherCatalogs)
                status.Append(" [other catalogs]");
            status.Append(" [depth " + options.MaxDepth.ToString(CultureInfo.InvariantCulture) + "]");
            if (summary.HitResultLimit)
                status.Append(" - hit the max results limit");

            statusBlock.Text = status.ToString();
            App.Logger.Log("[Find In Files] '{0}' ({1}) -> {2}",
                options.Query, mode.ToString(), status.ToString());
        }

        private void OpenSelected()
        {
            SearchResult result = resultsList.SelectedItem as SearchResult;
            if (result == null)
                return;

            try
            {
                if (result.Entry != null)
                {
                    App.EditorWindow.OpenAsset(result.Entry);
                    return;
                }

                if (result.AnyEntry != null && TryInvokeSingleArg(App.EditorWindow, "OpenAsset", result.AnyEntry))
                    return;

                MessageBox.Show("This catalog entry cannot be opened by this Frosty build. Use Show in Explorer or copy its value.",
                    "Find in Files");
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not open asset:\n" + ex.Message, "Find in Files");
            }
        }

        private static bool TryInvokeSingleArg(object target, string methodName, object arg)
        {
            if (target == null || arg == null) return false;
            MethodInfo[] methods = target.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance);
            for (int i = 0; i < methods.Length; i++)
            {
                if (!methods[i].Name.Equals(methodName, StringComparison.Ordinal)) continue;
                ParameterInfo[] ps = methods[i].GetParameters();
                if (ps.Length != 1) continue;
                if (!ps[0].ParameterType.IsAssignableFrom(arg.GetType())) continue;
                methods[i].Invoke(target, new object[] { arg });
                return true;
            }
            return false;
        }

        /// <summary>
        /// Expands the data explorer tree to the asset's folder and highlights it,
        /// so you can see where it sits and what lives around it.
        /// Note this clears any active explorer filter and the "modified only"
        /// toggle - that is FrostyDataExplorer.SelectAsset's own behaviour, and it
        /// is what guarantees the asset is actually visible.
        /// </summary>
        private void RevealSelected()
        {
            SearchResult result = resultsList.SelectedItem as SearchResult;
            if (result == null)
                return;

            try
            {
                FrostyDataExplorer explorer = App.EditorWindow.DataExplorer;
                if (explorer == null)
                {
                    MessageBox.Show("No data explorer available.", "Find in Files");
                    return;
                }

                object entry = (result.AnyEntry != null) ? result.AnyEntry : (object)result.Entry;
                if (entry == null || !TryInvokeSingleArg(explorer, "SelectAsset", entry))
                {
                    MessageBox.Show("This catalog entry cannot be selected by this Frosty build.", "Find in Files");
                    return;
                }

                Window main = Application.Current.MainWindow;
                if (main != null)
                    main.Activate();

                statusBlock.Text = "Revealed in data explorer: " + result.Asset;
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not reveal asset:\n" + ex.Message, "Find in Files");
            }
        }

        private void CopySelected()
        {
            SearchResult result = resultsList.SelectedItem as SearchResult;
            if (result == null)
                return;

            try { Clipboard.SetText(result.Value == null ? "" : result.Value); }
            catch (Exception) { }
        }

        private void SaveCsv()
        {
            if (results.Count == 0)
            {
                MessageBox.Show("Nothing to save.", "Find in Files");
                return;
            }

            Microsoft.Win32.SaveFileDialog dialog = new Microsoft.Win32.SaveFileDialog();
            dialog.Title = "Save search results";
            dialog.Filter = "CSV files (*.csv)|*.csv|All files (*.*)|*.*";
            dialog.FileName = "search_results.csv";
            if (dialog.ShowDialog() != true)
                return;

            try
            {
                using (StreamWriter writer = new StreamWriter(dialog.FileName, false, Encoding.UTF8))
                {
                    writer.WriteLine("Asset,Type,Object,Property,Value");
                    for (int i = 0; i < results.Count; i++)
                    {
                        SearchResult r = results[i];
                        writer.WriteLine(
                            Csv(r.Asset) + "," + Csv(r.Type) + "," + Csv(r.Object) + "," +
                            Csv(r.Property) + "," + Csv(r.Value));
                    }
                }
                statusBlock.Text = "Saved " + results.Count + " result(s) to " + dialog.FileName;
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not save:\n" + ex.Message, "Find in Files");
            }
        }

        private static string Csv(string value)
        {
            if (value == null)
                return "\"\"";
            return "\"" + value.Replace("\"", "\"\"").Replace("\r", " ").Replace("\n", " ") + "\"";
        }
    }

    // ------------------------------------------------------------------
    // Menu entries
    // ------------------------------------------------------------------
    internal static class FindAction
    {
        public static void Execute(bool useSelectedFolder)
        {
            string folder = useSelectedFolder ? Util.GetSelectedExplorerPath() : "";

            if (FindInFilesWindow.Instance != null)
            {
                try
                {
                    if (useSelectedFolder)
                        FindInFilesWindow.Instance.SetFolder(folder);
                    FindInFilesWindow.Instance.Activate();
                    return;
                }
                catch (Exception)
                {
                    FindInFilesWindow.Instance = null;
                }
            }

            FindInFilesWindow window = new FindInFilesWindow(folder);
            FindInFilesWindow.Instance = window;
            window.Show();   // modeless, so you can browse assets while it's open
        }
    }

    public class FindInFilesMenuExtension : MenuExtension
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
            get { return "Find in Files..."; }
        }

        public override ImageSource Icon
        {
            get
            {
                return Util.LoadIcon(
                    "pack://application:,,,/FrostyEditor;component/Images/Filter.png");
            }
        }

        public override RelayCommand MenuItemClicked
        {
            get
            {
                return new RelayCommand(delegate(object o) { FindAction.Execute(false); });
            }
        }
    }

    public class FindInFolderContextMenuItem : DataExplorerContextMenuExtension
    {
        public override string ContextItemName
        {
            get { return "Find in Folder..."; }
        }

        public override ImageSource Icon
        {
            get
            {
                return Util.LoadIcon(
                    "pack://application:,,,/FrostyEditor;component/Images/Filter.png");
            }
        }

        public override RelayCommand ContextItemClicked
        {
            get
            {
                return new RelayCommand(delegate(object o) { FindAction.Execute(true); });
            }
        }
    }
}
