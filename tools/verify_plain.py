#!/usr/bin/env python3
# verify_plain.py -- decode an unencrypted UnityFS bundle with a pure-Python LZ4 block decoder.
#
# Interpreter : CPython 3.11, standard library only (argparse, os, struct, sys)
# Link inputs : none
# Includes    : none
# Triple      : x86_64-pc-windows-msvc (platform-independent; any CPython 3.8+ host works)
#
# The claim under test: a bundle with no encryption flag carries its block payload
# in the clear. Method: decode the blocks exactly as Unity's reader would and check
# the result against the archive's own directory -- block lengths, full input
# consumption, node offsets inside the stream, and a SerializedFile header whose
# declared file size equals the directory node that holds it.

from __future__ import annotations

import argparse
import os
import struct
import sys

# ---------------------------------------------------------------------------
# named values -- each derivation says where the number comes from
# ---------------------------------------------------------------------------
SIGNATURE_LEN = 8               # "UnityFS" (7 bytes) + NUL at offset 0
FORMAT_VERSION_LEN = 4          # u32 big-endian format version after the signature
MAX_VERSION_STRING = 256        # version/revision strings are short NUL-terminated ASCII
FIXED_TAIL_LEN = 20             # i64 size + u32 blocksInfo sizes + u32 flags
BLOCK_INFO_HASH_LEN = 16        # blocksInfo opens with the uncompressed data hash
BLOCK_INFO_ENTRY_LEN = 10       # per block: u32 uncompressedSize, u32 compressedSize, u16 flags
BLOCK_NODE_MIN_LEN = 20         # per node: i64 offset, i64 size, u32 flags, path
MAX_NODE_PATH = 4096            # a member path longer than this is malformed
MAX_BLOCKS = 1_000_000          # ceiling so a corrupt count cannot spin the table walk
BLOCK_FLAG_COMPRESSION_MASK = 0x3F  # per-block u16 flags: low 6 bits are the codec
CODEC_NONE = 0
CODEC_LZ4 = 2
CODEC_LZ4HC = 3                  # same block stream as LZ4, only the encoder's effort differs
LZ4_MIN_MATCH = 4               # LZ4 encodes match length as value + 4
LZ4_MAX_TOKEN = 15              # token nibble 15 means "read extension bytes"
LZ4_EXTENSION = 255             # extension bytes accumulate until one is below this
SERIALIZED_MAGIC_CHECK = 24     # highest SerializedFile version this check accepts
SF_U32_HEADER_LEN = 20          # metadata_size, file_size, version, data_offset, endianness + 3 reserved
SERIALIZED_HEADER_LEN = 48      # version >= 22 total: 16 legacy words + endian byte + 3 reserved + u32 + three i64
TYPE_TREE_NODE_LEN = 32         # blob node: u16 version, u8 level, u8 flags, u32 type, u32 name, i32 size, i32 index, u32 meta, u64 ref hash
OBJECT_INFO_LEN = 24            # version 22 object: i64 pathID, i64 byteStart, u32 byteSize, i32 typeID
SCRIPT_REF_LEN = 12             # i32 file index, then i64 pathID on the next 4-byte boundary
GUID_LEN = 16                   # old_type_hash, and the script id written for MonoBehaviour types
CLASS_MONOBEHAVIOUR = 114       # the only class whose type name needs the MonoScript it points at
CLASS_MONOSCRIPT = 115
CLASS_GAMEOBJECT = 1            # stores its components before its name, so its name is not at offset 0
# Unity's ClassIDType values, for the classes these caches actually hold. This is only the
# fallback for a type whose tree names it by a common-string index; the tree's own name wins.
# 23 is MeshRenderer and 43 is Mesh - the two are easy to swap, and the cached bundles' own
# type trees are what caught it (hashed into the earlier revision the other way round).
CLASS_NAMES = {
    1: "GameObject", 2: "Component", 4: "Transform", 8: "Behaviour", 20: "Camera", 21: "Material",
    23: "MeshRenderer", 25: "Renderer", 28: "Texture2D", 33: "MeshFilter", 43: "Mesh", 48: "Shader",
    49: "TextAsset", 56: "Collider", 74: "AnimationClip", 82: "AudioSource", 83: "AudioClip",
    90: "Avatar", 91: "AnimatorController", 95: "Animator", 108: "Light", 114: "MonoBehaviour",
    115: "MonoScript", 128: "Font", 137: "SkinnedMeshRenderer", 142: "AssetBundle",
    198: "ParticleSystem", 199: "ParticleSystemRenderer", 213: "Sprite", 222: "CanvasRenderer",
    223: "Canvas", 224: "RectTransform",
}
MAX_NAME_LEN = 512              # serialized strings here are names and paths, never longer
MAX_TYPES = 4096                # ceiling so a corrupt count cannot spin the walk
MAX_OBJECTS = 1_000_000


class DecodeError(Exception):
    """Raised when the byte stream cannot be what it claims; nothing is guessed."""


def read_exact(handle, count: int, what: str) -> bytes:
    start = handle.tell()
    data = handle.read(count)
    if len(data) != count:
        raise DecodeError(f"short read for {what}: wanted {count} B, got {len(data)} B at 0x{start:X}")
    return data


def read_cstring(handle, limit: int, what: str) -> str:
    out = bytearray()
    while True:
        if len(out) >= limit:
            raise DecodeError(f"{what} not terminated within {limit} B")
        ch = handle.read(1)
        if not ch:
            raise DecodeError(f"{what} ran past end of file")
        if ch == b"\x00":
            break
        out += ch
    return out.decode("ascii", "replace")


def parse_unityfs(handle, file_size: int) -> dict:
    """Read the plaintext header, block table and directory of a UnityFS archive."""
    handle.seek(0)
    signature = read_exact(handle, SIGNATURE_LEN, "signature")
    if signature[:7] != b"UnityFS" or signature[7] != 0:
        raise DecodeError("not a UnityFS bundle")

    read_exact(handle, FORMAT_VERSION_LEN, "format version")
    read_cstring(handle, MAX_VERSION_STRING, "player version")
    engine_version = read_cstring(handle, MAX_VERSION_STRING, "engine revision")

    tail = read_exact(handle, FIXED_TAIL_LEN, "header tail")
    declared_size = struct.unpack(">q", tail[0:8])[0]
    info_compressed = struct.unpack(">I", tail[8:12])[0]
    info_uncompressed = struct.unpack(">I", tail[12:16])[0]
    (flags,) = struct.unpack(">I", tail[16:20])
    header_end = handle.tell()

    if flags & 0x400:
        raise DecodeError("bundle carries the GCM encryption flag; this verifier does not touch ciphertext")
    if flags & 0x80:
        info_offset = file_size - info_compressed
        data_start = (header_end + 15) & ~15
        data_end = info_offset
    else:
        info_offset = (header_end + 15) & ~15  # an inline table starts on a 16-byte boundary
        data_start = (info_offset + info_compressed + 15) & ~15
        data_end = file_size

    if not (header_end <= info_offset <= data_end <= file_size):
        raise DecodeError(f"header/table/data bounds are inconsistent: {header_end} {info_offset} {data_end} {file_size}")

    codec = flags & 0x3F
    handle.seek(info_offset)
    raw_table = read_exact(handle, info_compressed, "blocksInfo blob")
    if codec == CODEC_NONE:
        blob = raw_table
    elif codec in (CODEC_LZ4, CODEC_LZ4HC):
        blob = lz4_block_decompress(raw_table, info_uncompressed)
    else:
        raise DecodeError(f"blocksInfo uses codec {codec}, which this verifier does not decode")
    cursor = BLOCK_INFO_HASH_LEN
    (block_count,) = struct.unpack(">I", blob[cursor:cursor + 4])
    cursor += 4
    if block_count > MAX_BLOCKS:
        raise DecodeError(f"{block_count} blocks exceeds the {MAX_BLOCKS} ceiling")

    blocks = []
    for index in range(block_count):
        if cursor + BLOCK_INFO_ENTRY_LEN > len(blob):
            raise DecodeError(f"blocksInfo ends inside block entry {index}")
        uncompressed, compressed, block_flags = struct.unpack(">IIH", blob[cursor:cursor + BLOCK_INFO_ENTRY_LEN])
        cursor += BLOCK_INFO_ENTRY_LEN
        blocks.append({"index": index, "uncompressed": uncompressed, "compressed": compressed, "flags": block_flags})

    (node_count,) = struct.unpack(">I", blob[cursor:cursor + 4])
    cursor += 4
    nodes = []
    for index in range(node_count):
        if cursor + BLOCK_NODE_MIN_LEN > len(blob):
            raise DecodeError(f"blocksInfo ends inside node {index}")
        node_offset, node_size, node_flags = struct.unpack(">qqI", blob[cursor:cursor + BLOCK_NODE_MIN_LEN])
        cursor += BLOCK_NODE_MIN_LEN
        terminator = blob.find(b"\x00", cursor, cursor + MAX_NODE_PATH)
        if terminator < 0:
            raise DecodeError(f"node {index} path is unterminated")
        nodes.append(
            {
                "offset": node_offset,
                "size": node_size,
                "flags": node_flags,
                "path": blob[cursor:terminator].decode("utf-8", "replace"),
            }
        )
        cursor = terminator + 1

    return {
        "engine_version": engine_version,
        "declared_size": declared_size,
        "table_codec": codec,
        "flags": flags,
        "data_start": data_start,
        "data_end": data_end,
        "blocks": blocks,
        "nodes": nodes,
    }


def lz4_block_decompress(source: bytes, expected_size: int) -> bytes:
    """Decode one raw LZ4 block (no frame header), as Unity stores it. Every read is bounds-checked."""
    out = bytearray()
    ip = 0
    end = len(source)

    while ip < end:
        if len(out) > expected_size:
            raise DecodeError(f"output grew past the declared {expected_size} B at input 0x{ip:X}")
        token = source[ip]
        ip += 1

        literal_length = token >> 4
        if literal_length == LZ4_MAX_TOKEN:
            while True:
                if ip >= end:
                    raise DecodeError(f"literal length ran past the block at 0x{ip:X}")
                extension = source[ip]
                ip += 1
                literal_length += extension
                if extension != LZ4_EXTENSION:
                    break
        if ip + literal_length > end:
            raise DecodeError(f"literal run of {literal_length} B overruns the block at 0x{ip:X}")
        out += source[ip:ip + literal_length]
        ip += literal_length

        if ip == end:
            break  # the last sequence of a block carries no match

        if ip + 2 > end:
            raise DecodeError(f"match offset truncated at 0x{ip:X}")
        match_offset = source[ip] | (source[ip + 1] << 8)
        ip += 2
        if match_offset == 0 or match_offset > len(out):
            raise DecodeError(
                f"match offset {match_offset} points before the output start (have {len(out)} B) at 0x{ip - 2:X}"
            )

        match_length = token & 0x0F
        if match_length == LZ4_MAX_TOKEN:
            while True:
                if ip >= end:
                    raise DecodeError(f"match length ran past the block at 0x{ip:X}")
                extension = source[ip]
                ip += 1
                match_length += extension
                if extension != LZ4_EXTENSION:
                    break
        match_length += LZ4_MIN_MATCH

        start = len(out) - match_offset
        if match_offset >= match_length:
            out += out[start:start + match_length]
        else:
            for index in range(match_length):
                out.append(out[start + index])

    if len(out) != expected_size:
        raise DecodeError(f"decoded {len(out)} B, the block table declares {expected_size} B")
    return bytes(out)


def read_u32(stream: bytes, offset: int, what: str, endian: str = ">") -> int:
    if offset + 4 > len(stream):
        raise DecodeError(f"{what} at 0x{offset:X} runs past the stream")
    return struct.unpack_from(endian + "I", stream, offset)[0]


def read_i32(stream: bytes, offset: int, what: str, endian: str = ">") -> int:
    if offset + 4 > len(stream):
        raise DecodeError(f"{what} at 0x{offset:X} runs past the stream")
    return struct.unpack_from(endian + "i", stream, offset)[0]


def read_i16(stream: bytes, offset: int, what: str, endian: str = ">") -> int:
    if offset + 2 > len(stream):
        raise DecodeError(f"{what} at 0x{offset:X} runs past the stream")
    return struct.unpack_from(endian + "h", stream, offset)[0]


def read_u64(stream: bytes, offset: int, what: str, endian: str = ">") -> int:
    if offset + 8 > len(stream):
        raise DecodeError(f"{what} at 0x{offset:X} runs past the stream")
    return struct.unpack_from(endian + "Q", stream, offset)[0]


def read_i64(stream: bytes, offset: int, what: str, endian: str = ">") -> int:
    if offset + 8 > len(stream):
        raise DecodeError(f"{what} at 0x{offset:X} runs past the stream")
    return struct.unpack_from(endian + "q", stream, offset)[0]


def read_aligned_string(stream: bytes, offset: int, what: str, endian: str = ">") -> tuple[str, int]:
    """Unity's AlignString: i32 byte length, the bytes, then padding to the next 4-byte boundary."""
    length = read_i32(stream, offset, what, endian)
    if not 0 <= length <= MAX_NAME_LEN:
        raise DecodeError(f"{what} at 0x{offset:X} has an implausible length of {length}")
    start = offset + 4
    if start + length > len(stream):
        raise DecodeError(f"{what} at 0x{offset:X} runs past the stream")
    return stream[start:start + length].decode("utf-8", "replace"), (start + length + 3) & ~3


def read_cstring_at(stream: bytes, offset: int, what: str) -> tuple[str, int]:
    end = stream.find(b"\x00", offset, offset + MAX_NAME_LEN)
    if end < 0:
        raise DecodeError(f"{what} at 0x{offset:X} is not NUL-terminated within {MAX_NAME_LEN} B")
    return stream[offset:end].decode("utf-8", "replace"), end + 1


def serialized_header(stream: bytes) -> dict:
    """Parse the SerializedFile header. Its fixed fields are big-endian whatever the platform."""
    if len(stream) < SERIALIZED_HEADER_LEN:
        raise DecodeError(f"stream is {len(stream)} B, too short for a SerializedFile header")
    meta32, file32, version, data32 = struct.unpack(">IIII", stream[0:16])
    endian = stream[16]
    if not (6 <= version <= SERIALIZED_MAGIC_CHECK):
        raise DecodeError(f"SerializedFile version {version} is outside 6..{SERIALIZED_MAGIC_CHECK}")
    if endian not in (0, 1):
        raise DecodeError(f"endianness byte is {endian}, expected 0 or 1")

    metadata_size, file_size, data_offset = meta32, file32, data32
    extended = None
    if version >= 22:
        # version 22 restates the three sizes below the legacy words as u32 + i64 + i64, then an i64 unknown
        metadata_size = read_u32(stream, SF_U32_HEADER_LEN, "metadata_size")
        file_size = read_u64(stream, SF_U32_HEADER_LEN + 4, "file_size")
        data_offset = read_u64(stream, SF_U32_HEADER_LEN + 12, "data_offset")
        unknown = read_u64(stream, SF_U32_HEADER_LEN + 20, "unknown")
        extended = {
            "metadata_size": metadata_size,
            "file_size": file_size,
            "data_offset": data_offset,
            "unknown": unknown,
            "legacy_fields_zero": meta32 == 0 and file32 == 0 and data32 == 0,
        }

    if metadata_size == 0 or metadata_size >= file_size or data_offset >= file_size:
        raise DecodeError(
            f"SerializedFile sizes are implausible: metadata {metadata_size}, file {file_size}, data at {data_offset}"
        )

    return {
        "metadata_size": metadata_size,
        "file_size": file_size,
        "version": version,
        "data_offset": data_offset,
        "endian": endian,
        "extended": extended,
    }


def type_tree_string(strings: bytes, offset: int) -> str:
    """Resolve a type-tree string reference: a plain buffer offset, or a 0x80000000-flagged common-table index."""
    if offset & 0x80000000:
        return f"<common string {offset & 0x7FFFFFFF}>"
    if offset >= len(strings):
        raise DecodeError(f"type-tree string offset {offset} is past the {len(strings)} B buffer")
    end = strings.find(b"\x00", offset)
    if end < 0:
        raise DecodeError(f"type-tree string at {offset} is not NUL-terminated")
    return strings[offset:end].decode("utf-8", "replace")


def child_indices(nodes: list[dict], index: int) -> list[int]:
    """The direct children of one type-tree node: the run of nodes exactly one level deeper."""
    depth = nodes[index]["level"] + 1
    children = []
    for position in range(index + 1, len(nodes)):
        if nodes[position]["level"] < depth:
            break
        if nodes[position]["level"] == depth:
            children.append(position)
    return children


def is_string_node(nodes: list[dict], index: int) -> bool:
    """A string field is variable-size and wraps one variable array holding an int length and char data."""
    if nodes[index]["size"] != -1:
        return False
    inner = child_indices(nodes, index)
    if len(inner) != 1 or nodes[inner[0]]["size"] != -1:
        return False
    return [nodes[leaf]["size"] for leaf in child_indices(nodes, inner[0])] == [4, 1]


def name_field(nodes: list[dict]) -> dict:
    """Locate m_Name by summing the fixed-size fields before the first variable one, and note the PPtr before it.

    Asset-style classes open with the name string itself; components open with an m_GameObject PPtr and have no
    name at all, which is what the None in the result reports.
    """
    if not nodes:
        return {"name_offset": None, "pointer_offset": None}
    offset = 0
    last_pointer = None
    for index in range(1, len(nodes)):
        node = nodes[index]
        if node["level"] != 1:
            continue
        if node["size"] < 0:
            if is_string_node(nodes, index):
                return {"name_offset": offset, "pointer_offset": last_pointer}
            return {"name_offset": None, "pointer_offset": None}
        if node["size"] == 12:
            last_pointer = offset
        offset = (offset + node["size"] + 3) & ~3
    return {"name_offset": None, "pointer_offset": None}


def parse_object_table(stream: bytes, header: dict) -> dict:
    """Walk a version-22 metadata section: type list, object table, script references, externals."""
    if header["version"] < 22:
        raise DecodeError(f"the object table is walked for version 22+, this file is version {header['version']}")
    meta_end = SERIALIZED_HEADER_LEN + header["metadata_size"]
    if meta_end > len(stream) or meta_end > header["data_offset"]:
        raise DecodeError(f"metadata ends at 0x{meta_end:X}, past the data at 0x{header['data_offset']:X}")

    endian = ">" if header["endian"] else "<"   # the flag says 0 = little-endian body, 1 = big-endian body
    unity_version, cursor = read_cstring_at(stream, SERIALIZED_HEADER_LEN, "unity version")
    platform = read_i32(stream, cursor, "target platform", endian)
    cursor += 4
    if cursor >= meta_end:
        raise DecodeError("metadata ends before the type-tree flag")
    has_type_trees = stream[cursor]
    cursor += 1
    if has_type_trees not in (0, 1):
        raise DecodeError(f"type-tree flag is {has_type_trees}, expected 0 or 1")

    type_count = read_i32(stream, cursor, "type count", endian)
    cursor += 4
    if not 0 < type_count <= MAX_TYPES:
        raise DecodeError(f"type count {type_count} is outside 1..{MAX_TYPES}")

    types = []
    for index in range(type_count):
        class_id = read_i32(stream, cursor, "type class id", endian)
        cursor += 4
        stripped = stream[cursor]
        cursor += 1
        script_index = read_i16(stream, cursor, "type script index", endian)
        cursor += 2
        if class_id == CLASS_MONOBEHAVIOUR:
            cursor += GUID_LEN          # the script id hash, written only for this class
        cursor += GUID_LEN              # old_type_hash
        class_name = f"class {class_id}"
        nodes = []
        if has_type_trees:
            node_count = read_u32(stream, cursor, "type-tree node count", endian)
            string_size = read_u32(stream, cursor + 4, "type-tree string buffer size", endian)
            cursor += 8
            nodes_start = cursor
            cursor += node_count * TYPE_TREE_NODE_LEN
            strings = stream[cursor:cursor + string_size]
            if len(strings) != string_size:
                raise DecodeError(f"type {index} string buffer runs past the stream")
            cursor += string_size
            for node_index in range(node_count):
                base = nodes_start + node_index * TYPE_TREE_NODE_LEN
                nodes.append({
                    "level": stream[base + 2],
                    "type_token": read_u32(stream, base + 4, "type-tree type name", endian),
                    "size": read_i32(stream, base + 12, "type-tree node size", endian),
                })
            if node_count:
                class_name = type_tree_string(strings, nodes[0]["type_token"]) or class_name
        dependency_count = read_i32(stream, cursor, "type dependency count", endian)
        cursor += 4
        if not 0 <= dependency_count <= MAX_TYPES or cursor + 4 * dependency_count > meta_end:
            raise DecodeError(f"type {index} declares {dependency_count} dependencies, which cannot fit the metadata")
        cursor += 4 * dependency_count
        types.append({"index": index, "class_id": class_id, "stripped": stripped,
                      "script_index": script_index, "name": class_name, "layout": name_field(nodes)})

    object_count = read_i32(stream, cursor, "object count", endian)
    cursor += 4
    if not 0 <= object_count <= MAX_OBJECTS:
        raise DecodeError(f"object count {object_count} is outside 0..{MAX_OBJECTS}")

    objects = []
    for _ in range(object_count):
        path_id = read_i64(stream, cursor, "object path id", endian)
        byte_start = read_i64(stream, cursor + 8, "object start", endian)
        byte_size = read_u32(stream, cursor + 16, "object size", endian)
        type_id = read_i32(stream, cursor + 20, "object type id", endian)
        cursor += OBJECT_INFO_LEN
        if not 0 <= type_id < type_count:
            raise DecodeError(f"object {path_id} names type {type_id}, past the {type_count} declared")
        if byte_start < 0 or byte_size == 0:
            raise DecodeError(f"object {path_id} has start {byte_start} and size {byte_size}, which cannot be read")
        objects.append({"path_id": path_id, "byte_start": byte_start, "byte_size": byte_size, "type_id": type_id})

    # byteStart is written relative to the data section here, but older writers store the absolute file
    # offset; accept whichever convention the whole table agrees on and reject a table that fits neither.
    offset_origin = 0
    if objects:
        data_size = header["file_size"] - header["data_offset"]
        if all(row["byte_start"] >= header["data_offset"] and
               row["byte_start"] + row["byte_size"] <= header["file_size"] for row in objects):
            offset_origin = 0
        elif all(row["byte_start"] + row["byte_size"] <= data_size for row in objects):
            offset_origin = header["data_offset"]
            for row in objects:
                row["byte_start"] += offset_origin
        else:
            raise DecodeError("object offsets fit neither the whole file nor the data section")

    script_count = read_i32(stream, cursor, "script reference count", endian)
    cursor += 4
    if not 0 <= script_count <= MAX_TYPES:
        raise DecodeError(f"script reference count {script_count} is implausible")
    script_refs = []
    for _ in range(script_count):
        file_index = read_i32(stream, cursor, "script reference file index", endian)
        path_id = read_i64(stream, cursor + 4, "script reference path id", endian)
        cursor += SCRIPT_REF_LEN
        script_refs.append({"file_index": file_index, "path_id": path_id})

    external_count = read_i32(stream, cursor, "external count", endian)
    cursor += 4
    if not 0 <= external_count <= MAX_TYPES:
        raise DecodeError(f"external count {external_count} is implausible")
    externals = []
    for _ in range(external_count):
        _, cursor = read_cstring_at(stream, cursor, "external temporary name")
        cursor += GUID_LEN + 4          # guid, then the external's type
        path, cursor = read_cstring_at(stream, cursor, "external path")
        externals.append(path)

    if cursor > meta_end:
        raise DecodeError(f"metadata walk ended at 0x{cursor:X}, past its declared end 0x{meta_end:X}")

    return {
        "unity_version": unity_version,
        "platform": platform,
        "has_type_trees": bool(has_type_trees),
        "types": types,
        "objects": objects,
        "script_refs": script_refs,
        "externals": externals,
        "metadata_used": cursor - SERIALIZED_HEADER_LEN,
        "offset_origin": offset_origin,
        "endian": endian,
    }


def class_type_name(class_id: int, tree_name: str) -> str:
    """The bundle's own type-tree name wins; the class-id table is the fallback.

    A type tree written into the file names the class the bundle was built with, so it is
    the file's own word on what an object is; CLASS_NAMES is a compiled-in recollection of
    Unity's ClassIDType and can only be wrong for a custom or newer class. When the root
    name is a common-table reference ("<common string N>") or absent, the table answers.
    """
    if tree_name and not tree_name.startswith("<common string") and not tree_name.startswith("class "):
        return tree_name
    known = CLASS_NAMES.get(class_id)
    return known or f"class {class_id}"


def script_class(stream: bytes, table: dict, row: dict, script_offset: int,
                 cache: dict[int, str], endian: str) -> str:
    """Read the m_Script PPtr and return the MonoScript's m_ClassName."""
    base = row["byte_start"] + script_offset
    file_index = read_i32(stream, base, "m_Script file index", endian)
    path_id = read_i64(stream, base + 4, "m_Script path id", endian)
    if file_index != 0:
        return f"external script in file {file_index}"
    if path_id not in cache:
        script = table["by_path_id"].get(path_id)
        if script is None or table["types"][script["type_id"]]["class_id"] != CLASS_MONOSCRIPT:
            cache[path_id] = f"script {path_id} not in this file"
        else:
            # MonoScript: m_Name, m_ExecutionOrder (int), m_PropertiesHash (Hash128), then the three name strings
            _, position = read_aligned_string(stream, script["byte_start"], "MonoScript m_Name", endian)
            position += 4 + 16
            class_name, _ = read_aligned_string(stream, position, "MonoScript m_ClassName", endian)
            cache[path_id] = class_name or "unnamed script"
    return cache[path_id]


def gameobject_name(stream: bytes, row: dict, endian: str) -> str:
    """A GameObject stores its component vector, then m_Layer, then m_Name."""
    count = read_u32(stream, row["byte_start"], "GameObject m_Component count", endian)
    if count > MAX_TYPES:
        raise DecodeError(f"GameObject {row['path_id']} declares {count} components")
    offset = row["byte_start"] + 4 + count * 12 + 4
    return read_aligned_string(stream, offset, f"GameObject {row['path_id']} m_Name", endian)[0]


def owner_name(stream: bytes, table: dict, row: dict, endian: str) -> str:
    """A Component opens with a PPtr to its GameObject, which is where the name lives."""
    file_index = read_i32(stream, row["byte_start"], "m_GameObject file index", endian)
    path_id = read_i64(stream, row["byte_start"] + 4, "m_GameObject path id", endian)
    if file_index != 0:
        return f"[GameObject in external file {file_index}]"
    owner = table["by_path_id"].get(path_id)
    if owner is None or table["types"][owner["type_id"]]["class_id"] != CLASS_GAMEOBJECT:
        return f"[GameObject {path_id} not in this file]"
    return gameobject_name(stream, owner, endian)


def print_objects(stream: bytes, header: dict) -> None:
    """Print every object in the SerializedFile with its type and its name."""
    table = parse_object_table(stream, header)
    table["by_path_id"] = {row["path_id"]: row for row in table["objects"]}
    endian = table["endian"]
    print(f"metadata      : {table['unity_version']}, platform {table['platform']}, type trees"
          f" {'on' if table['has_type_trees'] else 'off'}, {len(table['types'])} type(s),"
          f" {len(table['objects'])} object(s), {len(table['externals'])} external(s)")
    print(f"  {'#':>3s}  {'pathID':>21s}  {'type':<34s} {'bytes':>7s}  name")
    cache: dict[int, str] = {}
    for index, row in enumerate(table["objects"]):
        type_row = table["types"][row["type_id"]]
        class_id = type_row["class_id"]
        layout = type_row["layout"]
        label = class_type_name(class_id, type_row["name"])
        if class_id == CLASS_MONOBEHAVIOUR and layout["pointer_offset"] is not None:
            label = f"MonoBehaviour<{script_class(stream, table, row, layout['pointer_offset'], cache, endian)}>"
        if layout["name_offset"] is not None:
            name = read_aligned_string(stream, row["byte_start"] + layout["name_offset"],
                                       f"name of {row['path_id']}", endian)[0]
        elif class_id == CLASS_GAMEOBJECT:
            name = gameobject_name(stream, row, endian)
        else:
            name = owner_name(stream, table, row, endian)
        print(f"  {index:3d}  {row['path_id']:21d}  {label:<34s} {row['byte_size']:7d}  {name}")


def decode_blocks(archive: dict, region: bytes, blocks: list[dict]) -> tuple[bytes, list[dict]]:
    """Decode the given blocks out of the payload region, in order, and account for every byte."""
    stream = bytearray()
    cursor = 0
    decoded = []
    for block in blocks:
        payload = region[cursor:cursor + block["compressed"]]
        if len(payload) != block["compressed"]:
            raise DecodeError(f"block {block['index']} runs past the data region")
        codec = block["flags"] & BLOCK_FLAG_COMPRESSION_MASK
        if codec == CODEC_NONE:
            data = payload
        elif codec in (CODEC_LZ4, CODEC_LZ4HC):
            data = lz4_block_decompress(payload, block["uncompressed"])
        else:
            raise DecodeError(f"block {block['index']} uses codec {codec}, which this verifier does not decode")
        if len(data) != block["uncompressed"]:
            raise DecodeError(f"block {block['index']} decoded to {len(data)} B, table says {block['uncompressed']}")
        stream += data
        decoded.append({"index": block["index"], "in": len(payload), "out": len(data), "codec": codec})
        cursor += block["compressed"]
    return bytes(stream), decoded


def read_payload(path: str, block_limit: int | None) -> tuple[dict, bytes, list[dict]]:
    """Read the bundle header and block payload, then decode the blocks (all of them by default)."""
    file_size = os.stat(path).st_size
    with open(path, "rb") as handle:
        archive = parse_unityfs(handle, file_size)
        blocks = archive["blocks"] if block_limit is None else archive["blocks"][:block_limit]

        needed = sum(block["compressed"] for block in blocks)
        handle.seek(archive["data_start"])
        region = handle.read(needed)
        if len(region) != needed:
            raise DecodeError(f"data region was cut short by the read: wanted {needed} B, got {len(region)} B")

    stream, decoded = decode_blocks(archive, region, blocks)
    return archive, stream, decoded


def verify(path: str, block_limit: int | None) -> dict:
    """Decode the bundle's blocks and check the result against its own directory."""
    file_size = os.stat(path).st_size
    archive, stream, decoded = read_payload(path, block_limit)
    header = serialized_header(stream)
    node_zero = archive["nodes"][0]
    checks = []

    total_uncompressed = sum(block["uncompressed"] for block in archive["blocks"])
    checks.append(("header's declared size matches the file", archive["declared_size"] == file_size,
                   f"{archive['declared_size']} vs {file_size}"))
    checks.append(("SerializedFile size equals node 0 size", header["file_size"] == node_zero["size"],
                   f"{header['file_size']} vs {node_zero['size']}"))
    checks.append(("node 0 starts at stream offset 0", node_zero["offset"] == 0, f"offset {node_zero['offset']}"))
    checks.append(("node table fits inside the stream",
                   all(0 <= node["offset"] and node["offset"] + node["size"] <= total_uncompressed
                       for node in archive["nodes"]),
                   f"stream {total_uncompressed} B"))
    checks.append(("block sizes sum to the data region",
                   sum(block["compressed"] for block in archive["blocks"]) == archive["data_end"] - archive["data_start"],
                   f"{sum(block['compressed'] for block in archive['blocks'])} vs {archive['data_end'] - archive['data_start']}"))
    if header["extended"]:
        checks.append(("version-22 legacy fields are zeroed", header["extended"]["legacy_fields_zero"],
                       f"{header['extended']}"))
        checks.append(("64-bit header stays inside the node",
                       header["metadata_size"] < header["file_size"] and header["data_offset"] < header["file_size"],
                       f"{header['extended']}"))

    return {
        "archive": archive,
        "decoded": decoded,
        "stream_bytes": len(stream),
        "stream": stream,
        "header": header,
        "checks": checks,
        "ok": all(passed for _, passed, _ in checks),
    }


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description="Decode an unencrypted UnityFS bundle's blocks and validate the result.")
    parser.add_argument("bundle", help="path to a bundle with no encryption flag")
    parser.add_argument("--blocks", type=int, default=None,
                        help="decode only the first N blocks (default: all)")
    parser.add_argument("--objects", action="store_true",
                        help="print every SerializedFile object's type and name (version 22+)")
    args = parser.parse_args(argv)

    try:
        result = verify(args.bundle, args.blocks)
    except DecodeError as error:
        print(f"decode failed: {error}", file=sys.stderr)
        return 2
    except OSError as error:
        print(f"error: {error}", file=sys.stderr)
        return 1

    archive = result["archive"]
    print(f"bundle        : {os.path.abspath(args.bundle)}")
    print(f"engine        : {archive['engine_version']}  flags=0x{archive['flags']:03X}  blocks={len(archive['blocks'])}")
    for entry in result["decoded"][:8]:
        print(f"  block {entry['index']:3d}  {entry['in']:7d} B in -> {entry['out']:7d} B out  codec={entry['codec']}")
    if len(result["decoded"]) > 8:
        print(f"  ... {len(result['decoded']) - 8} more block(s)")

    header = result["header"]
    print(f"SerializedFile: version {header['version']}, metadata {header['metadata_size']} B,"
          f" file {header['file_size']} B, data at {header['data_offset']}, body endian {header['endian']}")
    if header["extended"]:
        print(f"  64-bit header: {header['extended']}")
    print(f"node 0        : {archive['nodes'][0]['size']} B  {archive['nodes'][0]['path']}")
    print(f"stream        : {result['stream_bytes']} B decoded")

    for label, passed, detail in result["checks"]:
        print(f"  [{'PASS' if passed else 'FAIL'}] {label}" + (f"  ({detail})" if detail and not passed else ""))
    objects_failed = False
    if args.objects:
        print()
        try:
            print_objects(result["stream"], header)
        except DecodeError as error:
            print(f"object table unavailable: {error}", file=sys.stderr)
            objects_failed = True
    print(f"verdict       : {'plaintext confirmed' if result['ok'] else 'NOT confirmed'}")
    if not result["ok"]:
        return 3
    return 2 if objects_failed else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
