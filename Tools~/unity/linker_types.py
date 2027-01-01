#!/usr/bin/env python3
"""Lists the TurboHTTP types left in the assemblies of a player build, with their IL size (#872, #863).

  Tools~/unity/linker_types.py <folder> [--app smoke|minimal] [--types <file>]

<folder> holds the TurboHTTP*.dll files: UnityLinker's output (Library/Bee/artifacts/*/ManagedStripped) or a Mono
player's <name>_Data/Managed. build-player.sh runs this after every build. It prints the IL size per assembly and
per namespace and the HTTP/2 share of TurboHTTP.Transport; with --app minimal (build-player.sh --minimal) also the
table of types expected to be absent, one row per issue. --types writes one "assembly<TAB>type<TAB>IL bytes" line
per type.

Report only: it exits 0 whatever it finds, and on a file it cannot read (the assembly is "unreadable" and a row
that could be in it is "unknown", never "absent"). "IL bytes" is the code size of the method bodies (ECMA-335
II.25.4), without headers, exception tables or metadata; it is not the size of the native code IL2CPP makes of it.

The reader is the part of ECMA-335 II.22-II.25 this needs, with the Python standard library only.
"""
import argparse
import collections
import os
import struct
import sys

Type = collections.namedtuple("Type", "namespace name il")
# What a malformed file raises in read_types.
BAD_FILE = (OSError, ValueError, struct.error, IndexError, KeyError)

# Tables 0x00-0x29 (ECMA-335 II.22), which are all that precede and include NestedClass. A column is a byte count
# (int), a heap ("S" #Strings, "G" #GUID, "B" #Blob), a simple index into a table (T) or a coded index (II.24.2.6).
MODULE, TYPEDEF, METHODPTR, METHODDEF, NESTEDCLASS = 0x00, 0x02, 0x05, 0x06, 0x29


def T(table):
    return ("T", table)


CODED = {
    "TypeDefOrRef": (2, (0x02, 0x01, 0x1B)),
    "HasConstant": (2, (0x04, 0x08, 0x17)),
    "HasCustomAttribute": (5, (0x06, 0x04, 0x01, 0x02, 0x08, 0x09, 0x0A, 0x00, 0x0E, 0x17, 0x14, 0x11, 0x1A, 0x1B,
                               0x20, 0x23, 0x26, 0x27, 0x28, 0x2A, 0x2C, 0x2B)),
    "HasFieldMarshal": (1, (0x04, 0x08)),
    "HasDeclSecurity": (2, (0x02, 0x06, 0x20)),
    "MemberRefParent": (3, (0x02, 0x01, 0x1A, 0x06, 0x1B)),
    "HasSemantics": (1, (0x14, 0x17)),
    "MethodDefOrRef": (1, (0x06, 0x0A)),
    "MemberForwarded": (1, (0x04, 0x06)),
    "Implementation": (2, (0x26, 0x23, 0x27)),
    # The tag has 3 bits; only MethodDef (tag 2) and MemberRef (tag 3) are used.
    "CustomAttributeType": (3, (0x06, 0x0A)),
    "ResolutionScope": (2, (0x00, 0x1A, 0x23, 0x01)),
}
SCHEMA = (
    (2, "S", "G", "G", "G"),  # 0x00 Module
    ("ResolutionScope", "S", "S"),  # 0x01 TypeRef
    (4, "S", "S", "TypeDefOrRef", T(0x04), T(0x06)),  # 0x02 TypeDef: flags, name, namespace, extends, fields, methods
    (T(0x04),),  # 0x03 FieldPtr
    (2, "S", "B"),  # 0x04 Field
    (T(0x06),),  # 0x05 MethodPtr
    (4, 2, 2, "S", "B", T(0x08)),  # 0x06 MethodDef: RVA, implFlags, flags, name, signature, params
    (T(0x08),),  # 0x07 ParamPtr
    (2, 2, "S"),  # 0x08 Param
    (T(0x02), "TypeDefOrRef"),  # 0x09 InterfaceImpl
    ("MemberRefParent", "S", "B"),  # 0x0A MemberRef
    (2, "HasConstant", "B"),  # 0x0B Constant
    ("HasCustomAttribute", "CustomAttributeType", "B"),  # 0x0C CustomAttribute
    ("HasFieldMarshal", "B"),  # 0x0D FieldMarshal
    (2, "HasDeclSecurity", "B"),  # 0x0E DeclSecurity
    (2, 4, T(0x02)),  # 0x0F ClassLayout
    (4, T(0x04)),  # 0x10 FieldLayout
    ("B",),  # 0x11 StandAloneSig
    (T(0x02), T(0x14)),  # 0x12 EventMap
    (T(0x14),),  # 0x13 EventPtr
    (2, "S", "TypeDefOrRef"),  # 0x14 Event
    (T(0x02), T(0x17)),  # 0x15 PropertyMap
    (T(0x17),),  # 0x16 PropertyPtr
    (2, "S", "B"),  # 0x17 Property
    (2, T(0x06), "HasSemantics"),  # 0x18 MethodSemantics
    (T(0x02), "MethodDefOrRef", "MethodDefOrRef"),  # 0x19 MethodImpl
    ("S",),  # 0x1A ModuleRef
    ("B",),  # 0x1B TypeSpec
    (2, "MemberForwarded", "S", T(0x1A)),  # 0x1C ImplMap
    (4, T(0x04)),  # 0x1D FieldRVA
    (4, 4),  # 0x1E EncLog
    (4,),  # 0x1F EncMap
    (4, 2, 2, 2, 2, 4, "B", "S", "S"),  # 0x20 Assembly
    (4,),  # 0x21 AssemblyProcessor
    (4, 4, 4),  # 0x22 AssemblyOS
    (2, 2, 2, 2, 4, "B", "S", "S", "B"),  # 0x23 AssemblyRef
    (4, T(0x23)),  # 0x24 AssemblyRefProcessor
    (4, 4, 4, T(0x23)),  # 0x25 AssemblyRefOS
    (4, "S", "B"),  # 0x26 File
    (4, 4, "S", "S", "Implementation"),  # 0x27 ExportedType
    (4, 4, "S", "Implementation"),  # 0x28 ManifestResource
    (T(0x02), T(0x02)),  # 0x29 NestedClass
)


def _u16(data, offset):
    return struct.unpack_from("<H", data, offset)[0]


def _u32(data, offset):
    return struct.unpack_from("<I", data, offset)[0]


def _pe(data):
    """(rva -> file offset, file offset of the metadata root) of a managed PE file (II.25)."""
    if data[:2] != b"MZ":
        raise ValueError("not a PE file")
    pe = _u32(data, 0x3C)
    if data[pe:pe + 4] != b"PE\0\0":
        raise ValueError("no PE signature")
    sections, optional_size = _u16(data, pe + 6), _u16(data, pe + 20)
    optional = pe + 24
    directories = optional + (112 if _u16(data, optional) == 0x20B else 96)
    table = [struct.unpack_from("<IIII", data, optional + optional_size + 40 * i + 8) for i in range(sections)]

    def offset(rva):
        for virtual_size, address, raw_size, raw in table:
            if address <= rva < address + max(virtual_size, raw_size):
                return rva - address + raw
        raise ValueError("address outside every section")

    cli = _u32(data, directories + 14 * 8)
    if not cli:
        raise ValueError("no CLI header")
    return offset, offset(_u32(data, offset(cli) + 8))


def _streams(data, root):
    """{name: file offset} of the metadata streams (II.24.2)."""
    if _u32(data, root) != 0x424A5342:
        raise ValueError("no metadata signature")
    position = root + 16 + _u32(data, root + 12)
    count = _u16(data, position + 2)
    position += 4
    found = {}
    for _ in range(count):
        start = _u32(data, position)
        end = data.index(b"\0", position + 8)
        found[data[position + 8:end].decode("ascii")] = root + start
        position += 8 + ((end - position - 8) // 4 + 1) * 4
    return found


def _tables(data, start):
    """(row counts by table, {table: rows as tuples}) of the tables stream (II.24.2.6)."""
    heap_sizes = data[start + 6]
    valid = struct.unpack_from("<Q", data, start + 8)[0]
    rows = collections.defaultdict(int)
    position = start + 24
    for table in range(64):
        if valid >> table & 1:
            rows[table] = _u32(data, position)
            position += 4
    if heap_sizes & 0x40:
        position += 4
    heaps = {"S": 4 if heap_sizes & 1 else 2, "G": 4 if heap_sizes & 2 else 2, "B": 4 if heap_sizes & 4 else 2}

    def width(column):
        if isinstance(column, int):
            return column
        if isinstance(column, tuple):  # simple index (T)
            return 4 if rows[column[1]] >= 1 << 16 else 2
        if column in heaps:
            return heaps[column]
        bits, tables = CODED[column]
        return 4 if max(rows[t] for t in tables) >= 1 << (16 - bits) else 2

    content = {}
    for table, columns in enumerate(SCHEMA):
        widths = [width(column) for column in columns]
        layout = struct.Struct("<" + "".join("H" if w == 2 else "I" for w in widths))
        size = rows[table] * layout.size
        if position + size > len(data):
            raise ValueError("truncated tables stream")
        content[table] = list(layout.iter_unpack(data[position:position + size]))
        position += size
    return content


def read_types(path):
    """The types of one assembly, without <Module>. Raises one of BAD_FILE for a file it cannot read."""
    with open(path, "rb") as handle:
        data = handle.read()
    offset, root = _pe(data)
    streams = _streams(data, root)
    tables = _tables(data, streams["#~" if "#~" in streams else "#-"])  # "#-": the uncompressed form
    strings = streams["#Strings"]

    def string(index):
        end = data.index(b"\0", strings + index)
        return data[strings + index:end].decode("utf-8")

    methods = tables[METHODDEF]

    def il_size(method):
        rva, impl_flags = method[0], method[1]
        if not rva or impl_flags & 3:  # abstract, extern, runtime or native: no IL body
            return 0
        header = offset(rva)
        kind = data[header] & 3
        if kind == 2:  # tiny (II.25.4.2)
            return data[header] >> 2
        if kind == 3:  # fat (II.25.4.3)
            return _u32(data, header + 4)
        raise ValueError("unknown method header")

    typedefs = tables[TYPEDEF]
    pointers = [row[0] for row in tables[METHODPTR]]
    enclosing = {nested: outer for nested, outer in tables[NESTEDCLASS]}

    def full(row, depth=0):
        _, name, namespace = typedefs[row - 1][:3]
        if row not in enclosing:
            return string(namespace), string(name)
        if depth > 64:
            raise ValueError("nested types form a cycle")
        outer_namespace, outer_name = full(enclosing[row], depth + 1)
        return outer_namespace, outer_name + "/" + string(name)

    types = []
    for row, typedef in enumerate(typedefs, 1):
        first = typedef[5]
        last = typedefs[row][5] if row < len(typedefs) else len(pointers or methods) + 1
        il = 0
        for index in range(first, last):
            il += il_size(methods[(pointers[index - 1] if pointers else index) - 1])
        namespace, name = full(row)
        if name != "<Module>":
            types.append(Type(namespace, name, il))
    return types


def read_folder(folder):
    """{assembly name: types, or None when unreadable} for every TurboHTTP*.dll in the folder."""
    assemblies = {}
    for name in sorted(os.listdir(folder)):
        if not (name.startswith("TurboHTTP") and name.endswith(".dll")):
            continue
        try:
            assemblies[name[:-4]] = read_types(os.path.join(folder, name))
        except BAD_FILE:
            assemblies[name[:-4]] = None
    return assemblies


def _full_name(kind):
    return (kind.namespace + "." if kind.namespace else "") + kind.name


def size_lines(assemblies):
    lines = []
    for name, types in assemblies.items():
        if types is None:
            lines.append(f"{name}.dll: unreadable")
            continue
        lines.append(f"{name}.dll: {len(types)} types, {sum(t.il for t in types)} IL bytes")
        namespaces = collections.defaultdict(list)
        for kind in types:
            namespaces[kind.namespace or "(global)"].append(kind.il)
        lines += [f"  {ns}: {len(sizes)} types, {sum(sizes)} IL bytes" for ns, sizes in sorted(namespaces.items())]
    readable = [t for t in assemblies.values() if t is not None]
    lines.append(f"total: {len(readable)} assemblies, {sum(len(t) for t in readable)} types, "
                 f"{sum(k.il for t in readable for k in t)} IL bytes")
    return lines


def http2_lines(assemblies):
    """#872: the share of the TurboHTTP.Transport.Http2 namespace in the Transport assembly."""
    prefix = "HTTP/2 share (#872): "
    if "TurboHTTP.Transport" not in assemblies or assemblies["TurboHTTP.Transport"] is None:
        return [prefix + "unknown (no readable TurboHTTP.Transport.dll)"]
    types = assemblies["TurboHTTP.Transport"]
    namespace = "TurboHTTP.Transport.Http2"
    inside = [t for t in types if t.namespace == namespace or t.namespace.startswith(namespace + ".")]
    total, part = sum(t.il for t in types), sum(t.il for t in inside)
    lines = [f"{prefix}{namespace}: {len(inside)} types, {part} of {total} IL bytes of TurboHTTP.Transport.dll "
             f"({100.0 * part / total if total else 0.0:.1f}%)"]
    outside = [t for t in types if t not in inside and ("Http2" in t.name or "Hpack" in t.name)]
    if outside:
        lines.append(f"{prefix}named Http2/Hpack outside that namespace, not in the share: {len(outside)} types, "
                     f"{sum(t.il for t in outside)} IL bytes ({', '.join(sorted(t.name for t in outside))})")
    return lines


# The minimal app's table, one row per issue. A matcher takes (assembly name, Type).
def _named(*full_names):
    return lambda assembly, kind: _full_name(kind) in full_names


def _assembly(*names):
    return lambda assembly, kind: assembly in names


def _http2(assembly, kind):
    return kind.name in ("Http2Connection", "Http2Stream") or (kind.name.startswith("Hpack") and "/" not in kind.name)


DECODERS = ("IImageDecoder", "IAudioDecoder", "DecodedImage", "DecodedAudio", "DecoderRegistry",
            "StbImageSharpDecoder", "WavPcmDecoder", "AiffPcmDecoder", "NVorbisDecoder", "NLayerMp3Decoder")
# (label, matcher, assemblies an unreadable one of which makes "not found" unknown; None: any of them)
ROWS = (
    ("#863 TurboHTTP.Unity types", _assembly("TurboHTTP.Unity"), ("TurboHTTP.Unity",)),
    # AlwaysLinkAssembly and a preserved startup hook (#1280) keep it in every player, so it has a row of its own.
    ("#863 TurboHTTP.Unity.WebSocket types (expected present, always linked, #1280)",
     _assembly("TurboHTTP.Unity.WebSocket"), ("TurboHTTP.Unity.WebSocket",)),
    ("#863 Testing types", _assembly("TurboHTTP.Testing"), ("TurboHTTP.Testing",)),
    ("#863 WebSocket.Transport types", _assembly("TurboHTTP.WebSocket.Transport"), ("TurboHTTP.WebSocket.Transport",)),
    ("#872 Http2Connection, Http2Stream, HPACK types (expected present)", _http2, None),
    ("#1008 TurboHTTP.Unity.Decoders types",
     _named(*("TurboHTTP.Unity.Decoders." + name for name in DECODERS)), None),
    ("#1046 LiteJsonSerializer", _named("TurboHTTP.JSON.Lite.LiteJsonSerializer"), None),
    ("#1060 MonitorInterceptor, MonitorHandler, HttpMonitorEvent",
     _named(*("TurboHTTP.Observability." + n for n in ("MonitorInterceptor", "MonitorHandler", "HttpMonitorEvent"))),
     None),
    ("#1136 WebSocketHealthMonitor", _named("TurboHTTP.WebSocket.WebSocketHealthMonitor"), None),
)
# Types the minimal app calls: absent means the report is not of that app, and its "absent" rows prove nothing.
CONTROLS = ("TurboHTTP.Transport.RawSocketTransport", "TurboHTTP.JSON.JsonRequestBuilderExtensions",
            "TurboHTTP.Observability.MetricsInterceptor")


def _state(assemblies, matcher, needed):
    found = {}
    for name, types in assemblies.items():
        matched = [kind.name for kind in types or () if matcher(name, kind)]
        if matched:
            found[name] = matched
    if found:
        counts = ", ".join(f"{name}.dll: {len(matched)}" for name, matched in found.items())
        names = [n for matched in found.values() for n in matched]
        shown = ", ".join(names[:12]) + (f", and {len(names) - 12} more" if len(names) > 12 else "")
        return f"present ({counts}; {shown})"
    unreadable = [name for name, types in assemblies.items()
                  if types is None and (needed is None or name in needed)]
    if unreadable:
        return f"unknown (unreadable: {', '.join(unreadable)})"
    return "absent"


def table_lines(assemblies):
    lines = ["expected absent from the minimal app (report only, nothing fails):"]
    # Without a readable Core this is not a player's assembly folder: never report "absent" from it.
    usable = assemblies.get("TurboHTTP.Core") is not None
    for label, matcher, needed in ROWS:
        state = _state(assemblies, matcher, needed) if usable else "unknown (no readable TurboHTTP.Core.dll)"
        lines.append(f"{label}: {state}")
    for name in CONTROLS:
        found = any(_full_name(kind) == name for types in assemblies.values() for kind in types or ())
        lines.append(f"control, the app calls it: {name}: {'present' if found else 'NOT FOUND'}")
    return lines


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.split("\n", 1)[0])
    parser.add_argument("folder")
    parser.add_argument("--app", choices=("smoke", "minimal"), default="smoke")
    parser.add_argument("--types", help="write every type with its IL size to this file")
    args = parser.parse_args(argv)
    assemblies = read_folder(args.folder)
    lines = size_lines(assemblies) + http2_lines(assemblies)
    if args.app == "minimal":
        lines += table_lines(assemblies)
    if args.types:
        with open(args.types, "w", encoding="utf-8") as out:
            for name, types in assemblies.items():
                for kind in sorted(types or (), key=_full_name):
                    out.write(f"{name}\t{_full_name(kind)}\t{kind.il}\n")
        lines.append(f"types listed in {args.types}")
    for line in lines:
        print("linker-types: " + line)
    return 0


if __name__ == "__main__":
    sys.exit(main())
