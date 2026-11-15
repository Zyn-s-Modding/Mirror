#!/usr/bin/env python3
"""Extract USMAP schemas from generated registrations in a Win64 Unreal editor.

Supports the UE 5.1 MSVC registration layout used by the Fortnite 24.20 editor.
The executable is read as a PE image. It is never loaded or run.
"""

import argparse
from bisect import bisect_right
from collections import defaultdict
from dataclasses import dataclass
from functools import cache
import mmap
from pathlib import Path
import re
import struct


IDENTIFIER = re.compile(r"[A-Za-z_][A-Za-z0-9_]*")
# EPropertyGenFlags -> USMAP EPropertyType. Class and delegate variants have
# the same wire representation as their corresponding object/delegate types.
PROPERTY_TYPES = {
    0x00: 0, 0x01: 23, 0x02: 22, 0x03: 2, 0x04: 21, 0x05: 20,
    0x06: 19, 0x07: 18, 0x0A: 3, 0x0B: 7, 0x0C: 1, 0x0D: 33,
    0x0E: 14, 0x0F: 15, 0x10: 17, 0x11: 31, 0x12: 4, 0x13: 12,
    0x14: 5, 0x15: 10, 0x16: 8, 0x17: 24, 0x18: 25, 0x19: 9,
    0x1A: 6, 0x1B: 32, 0x1C: 13, 0x1D: 11, 0x1E: 26, 0x1F: 27,
    0x20: 7, 0x21: 28,
}
EDITOR_ONLY_PROPERTY = 0x0000000800000000


@dataclass(frozen=True)
class Section:
    address: int
    offset: int
    size: int

    def contains(self, address, width=1):
        return self.address <= address and address + width <= self.address + self.size


class Image:
    def __init__(self, data):
        self.data = data
        pe, = struct.unpack_from("<I", data, 0x3C)
        if data[:2] != b"MZ" or data[pe:pe + 6] != b"PE\0\0\x64\x86":
            raise ValueError("Expected a Windows x86-64 PE image")
        section_count, = struct.unpack_from("<H", data, pe + 6)
        optional_size, = struct.unpack_from("<H", data, pe + 20)
        optional = pe + 24
        magic, = struct.unpack_from("<H", data, optional)
        if magic != 0x20B:
            raise ValueError("Expected a PE32+ optional header")
        base, = struct.unpack_from("<Q", data, optional + 24)
        self.sections = {}
        table = optional + optional_size
        for index in range(section_count):
            entry = table + index * 40
            name = data[entry:entry + 8].rstrip(b"\0")
            rva, size, offset = struct.unpack_from("<III", data, entry + 12)
            if offset + size > len(data):
                raise ValueError(f"Section {name!r} extends beyond the file")
            self.sections[name] = Section(base + rva, offset, size)

        self.code = self.sections[b".text"]
        pdata = self.sections[b".pdata"]
        self.functions = []
        for offset in range(pdata.offset, pdata.offset + pdata.size - 11, 12):
            start, end = struct.unpack_from("<II", data, offset)
            if end > start:
                self.functions.append((base + start, base + end))
        self.functions.sort()
        self.starts = [start for start, _ in self.functions]

    def section_at(self, address, width=1):
        return next((section for section in self.sections.values() if section.contains(address, width)), None)

    def offset(self, address, width=1):
        section = self.section_at(address, width)
        if section is None:
            raise ValueError(f"Unmapped address {address:#x}")
        return section.offset + address - section.address

    def unpack(self, fmt, address):
        return struct.unpack_from(fmt, self.data, self.offset(address, struct.calcsize(fmt)))[0]

    def pointer(self, address):
        return self.unpack("<Q", address)

    def string(self, address, wide=False):
        section = self.section_at(address)
        if section is None:
            return ""
        start = section.offset + address - section.address
        end = min(start + 512, section.offset + section.size)
        if wide:
            for offset in range(start, end - 1, 2):
                if self.data[offset:offset + 2] == b"\0\0":
                    return self.data[start:offset].decode("utf-16-le", errors="replace")
            return ""
        stop = self.data.find(b"\0", start, end)
        return self.data[start:stop].decode("utf-8", errors="replace") if stop >= 0 else ""

    def function(self, address):
        index = bisect_right(self.starts, address) - 1
        if index >= 0 and address < self.functions[index][1]:
            return self.functions[index]
        return None

    def relative(self, offset, width):
        address = self.code.address + offset - self.code.offset
        return address + width + struct.unpack_from("<i", self.data, offset + width - 4)[0]

    def occurrences(self, pattern, start, end):
        offset = self.data.find(pattern, start, end)
        while offset >= 0:
            yield offset
            offset = self.data.find(pattern, offset + 1, end)

    @cache
    def follow_jump(self, address):
        seen = set()
        while self.code.contains(address, 5) and address not in seen:
            seen.add(address)
            offset = self.offset(address, 5)
            if self.data[offset] != 0xE9:
                break
            address = self.relative(offset, 5)
        return address

    def is_data(self, address):
        return any(self.sections[name].contains(address) for name in (b".rdata", b".data"))

    def registrations(self):
        # Z_Construct_* wrappers pass the generated descriptor in RDX and the
        # singleton storage in RCX before calling the shared constructor.
        groups = defaultdict(dict)
        code = self.code
        for offset in self.occurrences(b"\x48\x8d\x15", code.offset, code.offset + code.size - 18):
            if self.data[offset + 7:offset + 10] != b"\x48\x8d\x0d" or self.data[offset + 14] != 0xE8:
                continue
            descriptor = self.relative(offset, 7)
            if descriptor % 8 or not self.is_data(descriptor):
                continue
            target = self.relative(offset + 14, 5)
            if not code.contains(target):
                continue
            address = code.address + offset - code.offset
            function = self.function(address)
            if function and address - function[0] <= 80:
                groups[target][function[0]] = descriptor
        return groups.values()

    def custom_versions(self):
        # A generated static initializer copies the FGuid, passes the
        # version in EDX and the name in R8, then calls Register.
        groups = defaultdict(dict)
        code = self.code
        pattern = re.compile(
            rb"\x0f\x10\x05....\x45\x33\xc9\x4c\x8d\x05...."
            rb"(?:(?:\x48\x8d\x4c\x24\x20\x0f\x29\x44\x24\x20"
            rb"\x0f\x11\x05....)(?:\x41\x8d\x51(.)|\xba(....))|"
            rb"\x33\xd2\x48\x8d\x4c\x24\x20\x0f\x29\x44\x24\x20"
            rb"\x0f\x11\x05....)\xe8....",
            re.DOTALL,
        )
        for match in pattern.finditer(self.data, code.offset, code.offset + code.size):
            guid = self.relative(match.start(), 7)
            name = self.relative(match.start() + 10, 7)
            if not self.is_data(guid) or not self.string(name, wide=True).isprintable():
                continue
            target = self.relative(match.end() - 5, 5)
            version = int.from_bytes(match[1] or match[2] or b"\0", "little", signed=True)
            offset = self.offset(guid, 16)
            groups[target][self.data[offset:offset + 16]] = version
        # Other initializers may match the register setup. The registration
        # function is shared across modules and has far more call sites.
        ordered = sorted(groups.values(), key=len, reverse=True)
        if not ordered or len(ordered[0]) < 16 or len(ordered) > 1 and len(ordered[0]) < 2 * len(ordered[1]):
            return {}
        return ordered[0]

    def class_name(self, descriptor):
        address = self.follow_jump(self.pointer(descriptor))
        function = self.function(address)
        if function is None:
            return ""
        start, end = function
        for offset in self.occurrences(b"\x48\x8d\x15", self.offset(start), self.offset(end - 1)):
            name = self.string(self.relative(offset, 7), wide=True)
            if IDENTIFIER.fullmatch(name):
                return name
        return ""

    def struct_name(self, descriptor):
        size = self.unpack("<H", descriptor + 42)
        alignment = self.unpack("<B", descriptor + 44)
        return self.string(self.pointer(descriptor + 24)) if size and alignment in (1, 2, 4, 8, 16, 32, 64) else ""

    def enum_entry(self, descriptor):
        name = self.string(self.pointer(descriptor + 16))
        count = self.unpack("<h", descriptor + 44)
        array = self.pointer(descriptor + 32)
        if not IDENTIFIER.fullmatch(name) or not 0 < count <= 8192 or not self.is_data(array):
            return None
        members = []
        for index in range(count):
            entry = array + 16 * index
            member = self.string(self.pointer(entry))
            if not re.fullmatch(r"[\w:]+", member):
                return None
            members.append((self.unpack("<q", entry + 8), member.rsplit("::", 1)[-1]))
        return name, members


class Schema:
    def __init__(self, image):
        self.image = image
        self.unknown = set()
        readers = (image.class_name, image.struct_name, image.enum_entry)
        candidates = defaultdict(list)
        for group in image.registrations():
            if len(group) < 32:
                continue
            sample = list(group.values())[:96]
            for kind, read in enumerate(readers):
                matches = sum(self.try_entry(read, address) is not None for address in sample)
                if matches >= len(sample) * 0.95:
                    candidates[kind].append(group)
        if any(len(candidates[kind]) != 1 for kind in range(len(readers))):
            raise ValueError("Could not identify one class, struct and enum registration layout")

        self.tables = []
        for kind, reader in enumerate(readers):
            table = {}
            for function, address in candidates[kind][0].items():
                entry = self.try_entry(reader, address)
                if entry is not None:
                    table[function] = entry if kind == 2 else (entry, address)
            self.tables.append(table)

    @staticmethod
    def try_entry(reader, address):
        try:
            entry = reader(address)
            if isinstance(entry, tuple) or entry and IDENTIFIER.fullmatch(entry):
                return entry
        except (ValueError, struct.error):
            pass
        return None

    @cache
    def resolve(self, kind, address):
        image = self.image
        address = image.follow_jump(address)
        table = self.tables[kind]
        if address in table:
            return table[address][0]

        # Some native StaticStruct wrappers call the registration wrapper.
        function = image.function(address)
        if function:
            start, end = function
            for offset in range(image.offset(start), image.offset(end - 1) - 3):
                if image.data[offset] in (0xE8, 0xE9):
                    target = image.relative(offset, 5)
                    if target in table:
                        return table[target][0]
        return None

    def properties(self, owner, array, count):
        image = self.image
        descriptors = [image.pointer(array + 8 * index) for index in range(count)]

        def read():
            address = descriptors.pop()
            name = image.string(image.pointer(address))
            kind = image.unpack("<B", address + 24) & 0x3F
            width = image.unpack("<H", address + 48)
            if not IDENTIFIER.fullmatch(name) or kind not in PROPERTY_TYPES or not 1 <= width <= 255:
                raise ValueError(f"Invalid property descriptor for {owner}.{name}")
            value = (PROPERTY_TYPES[kind],)
            if kind == 0x19:
                name_of_struct = self.resolve(1, image.pointer(address + 56))
                if name_of_struct is None:
                    self.unknown.add(f"{owner}.{name} struct")
                    name_of_struct = "__UnresolvedEditorStruct"
                value += (name_of_struct,)
            elif kind == 0x1E or (kind == 0 and image.pointer(address + 56)):
                name_of_enum = self.resolve(2, image.pointer(address + 56))
                if name_of_enum is None:
                    self.unknown.add(f"{owner}.{name} enum")
                value = (26, read()[2] if kind == 0x1E else (0,), name_of_enum)
            elif kind in (0x16, 0x18, 0x21):
                value += (read()[2],)
            elif kind == 0x17:
                value += (read()[2], read()[2])
            editor_only = bool(image.unpack("<Q", address + 16) & EDITOR_ONLY_PROPERTY)
            return name, width, value, editor_only

        # Unreal builds properties backwards. Container children precede the
        # parent in the descriptor array and are consumed while reading it.
        ordered = []
        while descriptors:
            ordered.append(read())
        return list(reversed(ordered))

    def types(self):
        image = self.image
        result = {}
        for kind, table in enumerate(self.tables[:2]):
            for function, (name, address) in table.items():
                if kind == 0:
                    counts = image.unpack("<I", address + 56)
                    count = (counts >> 15) & 0x7FF
                    array = image.pointer(address + 40)
                    parent = image.pointer(image.pointer(address + 24)) if (counts & 15) > 1 else 0
                else:
                    count = image.unpack("<H", address + 40)
                    array = image.pointer(address + 32)
                    parent = image.pointer(address + 8)
                parent_name = self.resolve(kind, parent) if parent and parent != function else None
                if parent and parent != function and parent_name is None:
                    self.unknown.add(f"{name} parent")
                    parent_name = "__UnresolvedEditorParent"
                fields = self.properties(name, array, count)
                entry = parent_name, fields
                if name in result and result[name] != entry:
                    raise ValueError(f"Conflicting schemas for {name}; USMAP names are unqualified")
                result[name] = entry
        return result


def write_usmap(output, types, enums, custom_versions, strip_editor_data=False):
    names = {}

    def pack(fmt, *values):
        return struct.pack("<" + fmt, *values)

    def name(value):
        return pack("i", names.setdefault(value, len(names)) if value is not None else -1)

    def property_type(value):
        code, *args = value
        data = pack("B", code)
        if code == 9:
            return data + name(args[0])
        if code == 26:
            return data + property_type(args[0]) + name(args[1])
        return data + b"".join(property_type(child) for child in args)

    enum_data = bytearray()
    for enum, members in sorted(enums.items()):
        enum_data += name(enum) + pack("H", len(members))
        for value, member in members:
            enum_data += pack("q", value) + name(member)

    type_data = bytearray()
    for typename, (parent, declared) in sorted(types.items()):
        fields = [(field, width, value) for field, width, value, editor_only in declared
                  if not strip_editor_data or not editor_only]
        type_data += name(typename) + name(parent) + pack("HH", sum(width for _, width, _ in fields), len(fields))
        index = 0
        for field, width, value in fields:
            type_data += pack("HB", index, width) + name(field) + property_type(value)
            index += width

    data = bytearray(pack("I", len(names)))
    for value in names:
        encoded = value.encode("utf-8")
        data += pack("H", len(encoded)) + encoded
    data += pack("I", len(enums)) + enum_data + pack("I", len(types)) + type_data

    # The executable registrations give the custom versions. The package
    # version and network changelist can still come from the profile.
    header = pack("HBI", 0x30C4, 4, int(bool(custom_versions)))
    if custom_versions:
        header += pack("iiI", 0, 0, len(custom_versions))
        header += b"".join(guid + pack("i", version) for guid, version in sorted(custom_versions.items()))
        header += pack("I", 0)
    output.write_bytes(header + pack("BII", 0, len(data), len(data)) + data)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("editor", type=Path, help="matching Win64 Unreal editor executable")
    parser.add_argument("cooked_mappings", type=Path, help="cooked .usmap configured in the Mirror profile")
    parser.add_argument("--show-unresolved", action="store_true", help="list unresolved native registrations")
    parser.add_argument("--overwrite", action="store_true", help="replace an existing editor sidecar")
    parser.add_argument("--cooked-output", type=Path, help="also write a mapping with editor-only fields stripped")
    args = parser.parse_args()
    if args.cooked_mappings.suffix.lower() != ".usmap" or not args.cooked_mappings.is_file():
        parser.error("cooked_mappings must be an existing .usmap")
    output = args.cooked_mappings.with_suffix(".editor.usmap")
    projected_editor = None
    if args.cooked_output is not None:
        if args.cooked_output.suffix.lower() != ".usmap":
            parser.error("cooked output must be a .usmap")
        projected_editor = args.cooked_output.with_suffix(".editor.usmap")
        base_paths = {args.cooked_mappings.resolve(), output.resolve()}
        if any(path.resolve() in base_paths for path in (args.cooked_output, projected_editor)):
            parser.error("cooked output and its editor sidecar must use separate paths")
    if output.exists() and not args.overwrite:
        parser.error(f"editor mappings already exist at {output}")
    if projected_editor is not None and not args.overwrite:
        for path in (args.cooked_output, projected_editor):
            if path.exists():
                parser.error(f"mapping already exists at {path}")
    try:
        with args.editor.open("rb") as file, mmap.mmap(file.fileno(), 0, access=mmap.ACCESS_READ) as data:
            image = Image(data)
            schema = Schema(image)
            types = schema.types()
            enums = dict(schema.tables[2].values())
            custom_versions = image.custom_versions()
            write_usmap(output, types, enums, custom_versions)
            if projected_editor is not None:
                write_usmap(args.cooked_output, types, enums, custom_versions, strip_editor_data=True)
                write_usmap(projected_editor, types, enums, custom_versions)
    except (IndexError, KeyError, OSError, ValueError, struct.error) as error:
        parser.exit(1, f"Could not extract editor mappings: {error}\n")
    print(f"Wrote {len(types)} types, {len(enums)} enums and {len(custom_versions)} custom versions to {output}")
    if schema.unknown:
        print(f"{len(schema.unknown)} native type references could not be resolved")
        if args.show_unresolved:
            print("\n".join(sorted(schema.unknown)))


if __name__ == "__main__":
    main()
