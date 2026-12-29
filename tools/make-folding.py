#!/usr/bin/env python3
"""Writes shared/folding.txt and src/FastFiles.Core/FoldingTable.cs, the same data twice. Needs macOS; no download,
no package.

    python3 tools/make-folding.py <FoldingTable.cs of FastPdf>            write both
    python3 tools/make-folding.py <FoldingTable.cs of FastPdf> --check    make them again and compare, change nothing
    add --classes to print the Han classes of three and more characters for review

Apply the width or symbol entry of FastPdf's table, then any one-unit alias, the representative of the Han class
and the simple upper case of ICU (u_toupper).

Han classes: the ICU transforms Hant-Hans and Hans-Hant of this Mac, asked for every Han character of the Basic
Multilingual Plane on its own. Every answer links two characters; linked characters, and the links written below by
hand, form one class, represented by the Simplified one. So 发, 發 and 髮 are one.
"""
import ctypes as C
import datetime
import hashlib
import pathlib
import platform
import re
import sys
import unicodedata

VERSION = 1
SOURCE_COMMIT = "81666789404729469cce022ad8be09cf09ad0a5a"
# Of FoldingTable.cs at that commit. Another file would be named in the header as something it is not.
SOURCE_SHA256 = "a941164e549e511b0ee32525dc8e231e50c70365f77d5bfe0e7811a36d855426"

# Written by hand: links that the transforms do not give and that an office user expects.
HAND = [
    ("账", "帐"),  # 賬 and 帳 are both used for accounts.
    ("画", "划"),  # 計畫 in Taiwan, 計劃 and 计划 elsewhere.
    ("覆", "复"),  # 回覆 is 回复 in Simplified; the transforms keep 覆.
    ("擡", "抬"),  # Two spellings of one word.
    ("峯", "峰"),  # Two forms of one character, common in names of people.
]

# One-way choices preserve the existing representatives, even when the alias sorts before them.
# No expansion into SS or i plus a combining dot. Offsets in names and text must stay the same.
ALIASES = {"ß": "ẞ", "İ": "i", "衞": "衛", "麪": "麵", "値": "值", "査": "查"}

HAN = [(0x3400, 0x4DBF), (0x4E00, 0x9FFF), (0xF900, 0xFAFF)]
ROOT = pathlib.Path(__file__).resolve().parent.parent
TABLE = ROOT / "src/FastFiles.Core/FoldingTable.cs"
SHARED = ROOT / "shared/folding.txt"


def transforms():
    cf = C.CDLL("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")
    ref = C.c_void_p

    class Range(C.Structure):
        _fields_ = [("location", C.c_long), ("length", C.c_long)]

    units = C.POINTER(C.c_uint16)
    cf.CFStringCreateMutable.restype = ref
    cf.CFStringCreateMutable.argtypes = [ref, C.c_long]
    cf.CFStringAppendCharacters.argtypes = [ref, units, C.c_long]
    cf.CFStringGetLength.restype = C.c_long
    cf.CFStringGetLength.argtypes = [ref]
    cf.CFStringGetCharacters.argtypes = [ref, Range, units]
    cf.CFStringTransform.restype = C.c_bool
    cf.CFStringTransform.argtypes = [ref, C.POINTER(Range), ref, C.c_bool]
    cf.CFStringCreateWithCString.restype = ref
    cf.CFStringCreateWithCString.argtypes = [ref, C.c_char_p, C.c_uint32]
    cf.CFRelease.argtypes = [ref]

    def transform(identifier):
        name = cf.CFStringCreateWithCString(None, identifier, 0x08000100)

        def one(character):
            text = cf.CFStringCreateMutable(None, 0)
            cf.CFStringAppendCharacters(text, (C.c_uint16 * 1)(ord(character)), 1)
            if not cf.CFStringTransform(text, None, name, False):
                raise SystemExit(f"This Mac has no transform {identifier.decode()}.")
            length = cf.CFStringGetLength(text)
            out = (C.c_uint16 * length)()
            cf.CFStringGetCharacters(text, Range(0, length), out)
            cf.CFRelease(text)
            usable = length == 1 and out[0] != 0 and not 0xD800 <= out[0] <= 0xDFFF
            return chr(out[0]) if usable else character

        return one

    return transform(b"Hant-Hans"), transform(b"Hans-Hant")


def classes():
    to_simplified, to_traditional = transforms()
    parent = {}
    targets = {}

    def root(c):
        while parent.setdefault(c, c) != c:
            parent[c] = parent[parent[c]]
            c = parent[c]
        return c

    def link(a, b):
        parent[root(a)] = root(b)

    for first, last in HAN:
        for code in range(first, last + 1):
            c = chr(code)
            simplified = to_simplified(c)
            if simplified != c:
                link(c, simplified)
                targets[simplified] = targets.get(simplified, 0) + 1
            traditional = to_traditional(c)
            if traditional != c:
                link(c, traditional)
    for a, b in HAND:
        link(a, b)
    groups = {}
    for c in list(parent):
        groups.setdefault(root(c), []).append(c)
    result = []
    for members in groups.values():
        members.sort()
        # The character that most others turn into on the way to Simplified; then one that stays as it is.
        chosen = max(members, key=lambda c: (targets.get(c, 0), to_simplified(c) == c, -ord(c)))
        result.append((chosen, members))
    return sorted(result, key=lambda r: (-len(r[1]), r[0]))


def icu_version():
    version = (C.c_uint8 * 4)()
    C.CDLL("/usr/lib/libicucore.dylib").u_getVersion(version)
    return f"{version[0]}.{version[1]}"


def width_pairs(source):
    literal = source.decode("utf-8").split('Entries = "', 1)[1].rsplit('";', 1)[0]
    text = re.sub(r"\\u([0-9A-Fa-f]{4})", lambda m: chr(int(m[1], 16)), literal)
    return [(e[0], e[1]) for e in text.split("\0") if len(e) == 2]


def fold_map(width, han):
    upper = C.CDLL("/usr/lib/libicucore.dylib").u_toupper
    upper.restype, upper.argtypes = C.c_int32, [C.c_int32]

    def once(c):
        c = width.get(c, c)
        c = ALIASES.get(c, c)
        c = han.get(c, c)
        to = upper(ord(c))
        return chr(to) if to <= 0xFFFF else c

    result = {}
    for code in range(0x10000):
        if 0xD800 <= code <= 0xDFFF:
            continue
        c = chr(code)
        to = once(c)
        # Until nothing changes, so that folding twice is folding once.
        seen = {c}
        while to not in seen:
            seen.add(to)
            to = once(to)
        if once(to) != to:
            raise SystemExit(f"Folding U+{code:04X} reached a cycle at U+{ord(to):04X}.")
        if to != c:
            if to == "\0" or 0xD800 <= ord(to) <= 0xDFFF:
                raise SystemExit(f"U+{code:04X} would be found as U+{ord(to):04X}.")
            result[c] = to
    return result


def shown(c):
    return c if unicodedata.category(c)[0] in "LNPS" else ""


def escaped(c):
    # Unified ideographs are readable and safe in a source file; everything else is written as its number.
    return c if "\u3400" <= c <= "\u4DBF" or "\u4E00" <= c <= "\u9FFF" else f"\\u{ord(c):04X}"


def lines(pairs, per_line):
    rows = ["".join(escaped(a) + escaped(b) for a, b in pairs[i:i + per_line]) for i in range(0, len(pairs), per_line)]
    return " +\n".join(f'        "{row}"' for row in rows) + ";"


def main():
    options = [a for a in sys.argv[1:] if a.startswith("--")]
    paths = [a for a in sys.argv[1:] if not a.startswith("--")]
    if len(paths) != 1 or set(options) - {"--check", "--classes"}:
        raise SystemExit(__doc__)
    source = pathlib.Path(paths[0]).read_bytes()
    if hashlib.sha256(source).hexdigest() != SOURCE_SHA256:
        raise SystemExit(f"{paths[0]} is not FoldingTable.cs of FastPdf, commit {SOURCE_COMMIT}.")
    groups = classes()
    if "--classes" in options:
        for chosen, members in groups:
            if len(members) > 2:
                print(chosen, "".join(members))
    width = dict(width_pairs(source))
    han = {c: chosen for chosen, members in groups for c in members if c != chosen}
    pairs = sorted(fold_map(width, han).items())

    together = {}
    for c, to in pairs:
        together.setdefault(to, []).append(c)
    data = [" ".join(f"{ord(c):04X}" for c in [to, *members]) for to, members in sorted(together.items())]
    digest = hashlib.sha256("".join(line + "\n" for line in data).encode("utf-8")).hexdigest()

    old = SHARED.read_text(encoding="utf-8") if "--check" in options and SHARED.exists() else ""
    made = re.search(r"^# made: (\S+)", old, re.M)
    date = made[1] if made else datetime.date.today().isoformat()
    head = f"""# Characters that are found as the same, for FastFiles and FastEdit. Written by tools/make-folding.py.
# Do not edit by hand. Only for FINDING: never to decide that two names are the same file.
#
# A data line is one class: code points in hex, separated by one space. Every one of them is folded to the first.
# A UTF-16 unit that no line names stays as it is. Folding is per UTF-16 unit; surrogates are never changed.
# Text after "#" is a comment.
#
# version: {VERSION}
# made: {date} on macOS {platform.mac_ver()[0]} with ICU {icu_version()} (Unicode CLDR data in it)
# source, width and symbols: {len(width)} one-to-one entries of FoldingTable.cs of FastPdf, commit {SOURCE_COMMIT},
#   SHA-256 of that file {hashlib.sha256(source).hexdigest()}
# source, Han: ICU transforms Hant-Hans and Hans-Hant, plus {len(HAND)} links written by hand in the script:
#   {", ".join(a + "=" + b for a, b in HAND)}
# source, case: simple upper case of ICU (u_toupper)
# one-unit aliases before Han and case: {", ".join(a + "=" + b for a, b in ALIASES.items())}
# licence: width and symbols MIT, Copyright (c) 2026 cct08311github (../licenses/FastPdf-folding.txt);
#   data from ICU under the Unicode License v3 (../licenses/Unicode.txt)
# classes: {len(data)}
# pairs: {len(pairs)}
# sha256: {digest}
#   (of the data lines without comments, in this order, each followed by one line feed)
"""
    body = "".join(f"{line}  # {''.join(shown(chr(int(x, 16))) for x in line.split())}\n" for line in data)
    # FindFolding.Build indexes one final value per source character; pair order has no effect on lookup.
    # Put aliases last in the packed string so adding one does not shift every following source line.
    packed = sorted(pairs, key=lambda pair: pair[0] in ALIASES)
    table = f"""// Written by tools/make-folding.py. Do not edit by hand.
// The data of shared/folding.txt, version {VERSION}, in the form that costs least at the start. Its header says where
// the data come from and under which licences. A test fails when the two differ.
namespace FastFiles.Core;

internal static class FindFoldingTable
{{
    /// <summary>{len(pairs)} pairs of one UTF-16 unit and the one it is found as.</summary>
    public const string Pairs =
{lines(packed, 24)}
}}
"""
    summary = f"{len(data)} classes, {len(pairs)} pairs, SHA-256 {digest}"
    if "--check" in options:
        # The day and the machine say nothing about the data.
        def data_of(text):
            return re.sub(r"(?m)^# made: .*\n", "", text)

        for target, text in ((SHARED, head + body), (TABLE, table)):
            if not target.exists() or data_of(target.read_text(encoding="utf-8")) != data_of(text):
                raise SystemExit(f"{target} differs from what the script makes now ({summary}).")
        print(f"Both files are what the script makes: {summary}")
    else:
        SHARED.parent.mkdir(exist_ok=True)
        # As bytes: the line ends stay as they are, also on Windows and before Python 3.10.
        SHARED.write_bytes((head + body).encode("utf-8"))
        TABLE.write_bytes(table.encode("utf-8"))
        print(f"Written: {summary}")


main()
