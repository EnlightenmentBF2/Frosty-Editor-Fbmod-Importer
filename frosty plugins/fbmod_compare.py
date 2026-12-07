#!/usr/bin/env python3
"""
fbmod_compare.py - check an .fbmod before you play it.

    py fbmod_compare.py ORIGINAL.fbmod EXPORTED.fbmod     compare two mods
    py fbmod_compare.py MOD.fbmod                         check one mod on its own

COMPARE lists everything EXPORTED lost or changed compared with ORIGINAL:
  * assets missing from the export
  * bundle assignments an asset lost          <- a new asset in no bundle
  * new bundles (added-bundle records) lost        crashes the game at startup
  * "new asset" flags, merge data (localization etc.), res/chunk data changes
Ebx is re-written by Frosty on every export, so a changed ebx checksum is
normal and is only counted.

CHECK (one file) looks for the problems that crash a game:
  * new ebx assets that are in no bundle
  * new bundles nothing goes into
and lists which plugins the mod's merge data needs in Mod Manager.
(Frosty 1.0.6.3 only marks new EBX as "new" inside an .fbmod - res and chunk
records lose that flag on export - so the one-file check can only judge ebx.
Compare mode catches lost bundles for every type.)

Bundle names are stored in an .fbmod only as hash numbers. This tool names
them where it can (new bundles, and guesses built from the asset paths);
others are shown as 0x........ - the same hash means the same bundle.

Exit code: 0 = nothing lost / no problems, 1 = problems found, 2 = unreadable.
Requires fbmod.py in the same folder.
"""
import hashlib
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from fbmod import FbMod, FbModError

ASSET_TYPES = ("Ebx", "Res", "Chunk")
LEGACY_HANDLER = 0xBD9BFB65


def _signed(h):
    return h - (1 << 32) if h & 0x80000000 else h


def fnv1(s):
    """FrostyHash Fnv1 (seed 5381, prime 33, over UTF-8) as a signed int."""
    h = 5381
    for b in s.encode("utf-8"):
        h = ((h * 33) ^ b) & 0xFFFFFFFF
    return _signed(h)


def bundle_hash(name):
    """What FrostyModWriter stores for 'asset goes into bundle <name>'."""
    if len(name) == 8:
        try:
            return _signed(int(name, 16))
        except ValueError:
            pass
    return fnv1(name.lower())


CHUNKS_BUNDLE = bundle_hash("chunks")


def key(r):
    return (r["type"], (r.get("name") or "").lower())


def handler_type(payload):
    """Merge data starts with the .NET type name of the plugin class."""
    end = payload.find(b"\x00")
    if end <= 0:
        return "?"
    return payload[:min(end, 512)].decode("latin-1")


def plugin_of(aqn):
    parts = [p.strip() for p in aqn.split(",")]
    return parts[1] if len(parts) > 1 else "?"


class Names:
    """Best-effort hash -> bundle name."""
    def __init__(self, *mods):
        self.known = {CHUNKS_BUNDLE: "chunks (special bundle)"}
        for m in mods:
            for r in m.resources:
                if r["type"] == "Bundle":
                    self.known[bundle_hash(r["name"])] = r["name"]
            for r in m.resources:
                if r["type"] in ("Ebx", "Res"):
                    parts = (r.get("name") or "").lower().split("/")
                    for i in range(1, len(parts) + 1):
                        n = "win32/" + "/".join(parts[:i])
                        self.known.setdefault(bundle_hash(n), n)

    def __call__(self, h):
        n = self.known.get(h)
        return "%s (0x%08x)" % (n, h & 0xFFFFFFFF) if n else "0x%08x" % (h & 0xFFFFFFFF)


def describe(m, label):
    n = {t: 0 for t in ASSET_TYPES}
    for r in m.resources:
        if r["type"] in n:
            n[r["type"]] += 1
    print("  %-9s '%s' by %s, version %s   (.fbmod v%d, %s, game %d)"
          % (label, m.title, m.author, m.mod_version, m.version, m.profile, m.game_version))
    print("  %-9s %d ebx, %d res, %d chunk records, %d new bundle(s)"
          % ("", n["Ebx"], n["Res"], n["Chunk"],
             sum(1 for r in m.resources if r["type"] == "Bundle")))


def self_check(m, names, out):
    """Problems inside one mod that make the game crash or ignore assets."""
    problems = 0
    targets = set()
    for r in m.resources:
        if r["type"] not in ASSET_TYPES:
            continue
        b = r.get("bundles") or []
        targets.update(b)
        # only ebx keep the "new asset" flag (0x08) in a 1.0.6.3 export
        if r["type"] != "Ebx" or r["index"] == -1 or not (r.get("flags", 0) & 0x08):
            continue
        if not [h for h in b if h != CHUNKS_BUNDLE]:
            out.append("  PROBLEM  ebx   %s is a NEW asset in NO bundle - the game will crash or ignore it"
                       % r["name"])
            problems += 1
    for r in m.resources:
        if r["type"] == "Bundle" and bundle_hash(r["name"]) not in targets:
            out.append("  note     new bundle %s has no assets going into it" % r["name"])
    return problems


def merge_plugins(m):
    found = {}
    for r in m.resources:
        if r.get("handler") and r["index"] != -1:
            if (r["handler"] & 0xFFFFFFFF) == LEGACY_HANDLER:
                found.setdefault("legacy files (built into Frosty)", []).append(r["name"])
            else:
                aqn = handler_type(m.data(r))
                found.setdefault(plugin_of(aqn), []).append(r["name"])
    return found


def compare(a, b):
    names = Names(a, b)
    lost, blost, changed, info = [], [], [], []
    ebx_rewritten = chunk_size_zero = 0

    ra = {key(r): r for r in a.resources if r["type"] in ASSET_TYPES}
    rb = {key(r): r for r in b.resources if r["type"] in ASSET_TYPES}

    for k, x in ra.items():
        t, n = k[0].lower(), x.get("name", "")
        y = rb.get(k)
        if y is None:
            lost.append("  LOST     %-5s %s%s" % (t, n, "   (a NEW asset)" if x.get("flags", 0) & 8 else ""))
            continue
        fx, fy = x.get("flags", 0), y.get("flags", 0)
        if x["index"] != -1 and y["index"] == -1:
            lost.append("  LOST     %-5s %s   its data is gone (only bundle info left)" % (t, n))
        if x["index"] != -1 and y["index"] != -1:
            if (fx & 8) and not (fy & 8):
                lost.append("  LOST     %-5s %s   no longer marked as a NEW asset" % (t, n))
            if (fx & 2) != (fy & 2):
                changed.append("  CHANGED  chunk %s   chunks-bundle flag %s -> %s" % (n, bool(fx & 2), bool(fy & 2)))
            if x.get("handler") != y.get("handler"):
                lost.append("  LOST     %-5s %s   merge data handler changed (0x%08x -> 0x%08x)"
                            % (t, n, x.get("handler", 0) & 0xFFFFFFFF, y.get("handler", 0) & 0xFFFFFFFF))
            elif x.get("handler"):
                if x["sha1"] != y["sha1"]:
                    changed.append("  CHANGED  %-5s %s   merge data (localization etc.) differs" % (t, n))
            elif t == "ebx":
                if x["sha1"] != y["sha1"]:
                    ebx_rewritten += 1
            elif x["sha1"] != y["sha1"]:
                changed.append("  CHANGED  %-5s %s   data differs" % (t, n))
            elif x.get("size") != y.get("size"):
                if t == "chunk" and y.get("size") == 0:
                    chunk_size_zero += 1
                else:
                    info.append("  info     %-5s %s   size field %s -> %s" % (t, n, x.get("size"), y.get("size")))
            if t == "res":
                for f in ("res_type", "res_rid", "res_meta"):
                    if x.get(f) != y.get(f):
                        changed.append("  CHANGED  res   %s   %s differs" % (n, f))
            if t == "chunk":
                for f in ("range_start", "range_end", "logical_offset", "logical_size", "h32", "first_mip"):
                    if x.get(f) != y.get(f):
                        changed.append("  CHANGED  chunk %s   %s %s -> %s" % (n, f, x.get(f), y.get(f)))
        gone = [h for h in x.get("bundles", []) if h not in y.get("bundles", [])]
        if gone:
            blost.append("  BUNDLES  %-5s %s   lost: %s" % (t, n, ", ".join(names(h) for h in gone)))
        extra = [h for h in y.get("bundles", []) if h not in x.get("bundles", [])]
        if extra:
            info.append("  info     %-5s %s   now also in: %s" % (t, n, ", ".join(names(h) for h in extra)))

    for k, y in rb.items():
        if k not in ra:
            info.append("  info     %-5s %s   only in the export" % (k[0].lower(), y.get("name", "")))

    ba = {r["name"].lower(): r for r in a.resources if r["type"] == "Bundle"}
    bb = {r["name"].lower(): r for r in b.resources if r["type"] == "Bundle"}
    for n, x in ba.items():
        if n not in bb:
            lost.append("  LOST     new bundle %s" % x["name"])
        elif x["superbundle"] != bb[n]["superbundle"]:
            lost.append("  LOST     new bundle %s   now in a different superbundle" % x["name"])
    for n in bb:
        if n not in ba:
            info.append("  info     new bundle %s only in the export" % bb[n]["name"])

    for f, label in (("title", "title"), ("author", "author"), ("mod_version", "version"),
                     ("description", "description"), ("link", "mod page link")):
        if getattr(a, f) != getattr(b, f):
            info.append("  info     %s differs: %r -> %r" % (label, getattr(a, f), getattr(b, f)))
    if a.profile.lower() != b.profile.lower():
        lost.append("  LOST     the export is for a different game (%s vs %s)" % (a.profile, b.profile))
    if ebx_rewritten:
        info.append("  info     %d ebx re-written by Frosty (normal on every export)" % ebx_rewritten)
    if chunk_size_zero:
        info.append("  info     %d chunk size field(s) are 0 (normal after saving/loading a .fbproject)"
                    % chunk_size_zero)
    return lost, blost, changed, info


def main(argv):
    args = [x for x in argv if not x.startswith("--")]
    if not 1 <= len(args) <= 2:
        print(__doc__)
        return 2
    try:
        mods = [FbMod(p) for p in args]
    except (FbModError, OSError) as e:
        print("[error] %s" % e)
        return 2

    if len(mods) == 1:
        m = mods[0]
        print("fbmod_compare - check %s\n" % args[0])
        describe(m, "mod")
        out = []
        problems = self_check(m, Names(m), out)
        print()
        for line in out:
            print(line)
        plugins = merge_plugins(m)
        for p, items in sorted(plugins.items()):
            print("  needs    %s for %d merge item(s): %s" % (p, len(items), ", ".join(items[:3])
                                                              + (" ..." if len(items) > 3 else "")))
        print("\nRESULT: %s" % ("no problems found." if problems == 0
                                else "%d PROBLEM(S) - fix these before playing." % problems))
        return 0 if problems == 0 else 1

    a, b = mods
    print("fbmod_compare\n")
    describe(a, "original")
    describe(b, "export")
    lost, blost, changed, info = compare(a, b)
    out = []
    problems = self_check(b, Names(a, b), out)
    for title, lines in (("LOST - in the original, missing from the export", lost),
                         ("BUNDLES LOST - the export puts these assets in fewer bundles", blost),
                         ("PROBLEMS IN THE EXPORT", out),
                         ("CHANGED - expected only if you edited these", changed),
                         ("INFO", info)):
        if lines:
            print("\n" + title)
            for line in sorted(lines):
                print(line)
    bad = len(lost) + len(blost) + problems
    print("\nRESULT: %s" % ("nothing lost - the export has everything the original had."
                            if bad == 0 else "%d PROBLEM(S) - fix these before playing." % bad))
    return 0 if bad == 0 else 1


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
