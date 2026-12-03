#!/usr/bin/env python3
# dwr_inspect.py -- structural report for VRChat cache bundles (UnityFS, DWR-wrapped).
#
# Interpreter : CPython 3.11, standard library only (argparse, json, os, struct, sys)
# Link inputs : none
# Includes    : none
# Triple      : x86_64-pc-windows-msvc (platform-independent; any CPython 3.8+ host works)
#
# Single file : print the container report for that file
# Directory   : walk every regular file under it and print one aggregate summary
#
# Reads the container, never the plaintext: the header and the block table are
# unencrypted, the data region is a run of AES-GCM envelopes. No key is accepted
# and nothing is decrypted.

from __future__ import annotations

import argparse
import json
import os
import struct
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
try:  # the LZ4 block decoder and the block-0 check both live in the verifier beside this script
    from verify_plain import CODEC_LZ4, CODEC_LZ4HC, CODEC_NONE, DecodeError as TableDecodeError
    from verify_plain import lz4_block_decompress, verify as verify_bundle
    TABLE_DECODER = True
except ImportError:
    TABLE_DECODER = False

# ---------------------------------------------------------------------------
# named values -- each derivation says where the number comes from
# ---------------------------------------------------------------------------
SIGNATURE_LEN = 8               # "UnityFS" (7 bytes) + NUL, fixed at offset 0
FORMAT_VERSION_LEN = 4          # u32 big-endian format version follows the signature block
MAX_VERSION_STRING = 256        # UnityFS version/revision strings are short NUL-terminated ASCII
FIXED_TAIL_LEN = 20             # i64 size + u32 compressedBlocksInfoSize + u32 uncompressedBlocksInfoSize + u32 flags
FLAG_COMPRESSION_MASK = 0x3F    # dataflags low 6 bits select the codec for the blocksInfo blob
FLAG_BLOCKS_INFO_AT_END = 0x80  # blocksInfo is the file's tail: data region ends at file_len - compressedBlocksInfoSize
FLAG_ENCRYPTED_GCM = 0x400      # Unity 6 DWR: data region is the GCM envelope sequence; cleared by the published decryptor
FLAG_ENCRYPTED_LEGACY = 0x200   # older DWR generation: same marker family, framing not identified here
GCM_NONCE_LEN = 12              # NIST SP 800-38D recommended IV length; first field of each envelope
GCM_LEN_FIELD_LEN = 4           # second field: little-endian u32 ciphertext length
GCM_TAG_LEN = 16                # GCM authentication tag, trailing each ciphertext
GCM_PLAINTEXT_MAX = 65536       # 2^16: largest plaintext chunk a single envelope carries
ENVELOPE_OVERHEAD = GCM_NONCE_LEN + GCM_LEN_FIELD_LEN + GCM_TAG_LEN  # 32 bytes of framing per envelope
DATA_ALIGN = 16                 # the data region starts on a 16-byte boundary after the header
BLOCK_INFO_HASH_LEN = 16        # blocksInfo opens with the 16-byte uncompressed data hash
BLOCK_INFO_ENTRY_LEN = 10       # per block: u32 uncompressedSize, u32 compressedSize, u16 flags
BLOCK_NODE_MIN_LEN = 20         # per node: i64 offset, i64 size, u32 flags, then NUL-terminated path
MAX_FILE_BYTES = 8 * 1024**3    # 8 GiB ceiling: no shipped bundle is near it, and it bounds every length below
MAX_BLOCKS = 1_000_000          # ceiling so a corrupt count cannot spin the table walk
MAX_NODES = 1_000_000           # same, for the directory
MAX_NODE_PATH = 4096            # a member path longer than this is malformed
MAX_ENVELOPES = 8_000_000       # ceiling so a corrupt length field cannot spin the envelope walk
TOP_BY_SIZE = 10                # how many entries each summary list shows
LISTED_KINDS = frozenset({"world", "cab-only", "unencrypted"})  # the only classes print_summary ranks
PLAINTEXT_KINDS = frozenset({"unencrypted", "unencrypted-0x200"})  # classes whose block 0 the summary decodes

CODEC_NAMES = {
    0: "none (raw)",
    1: "LZMA",
    2: "LZ4",
    3: "LZ4HC",
}


class FormatError(Exception):
    """Raised on any byte-level inconsistency; nothing is guessed past this point."""


def read_exact(handle, count: int, what: str) -> bytes:
    """Read exactly count bytes or fail with the offset the read started at."""
    start = handle.tell()
    data = handle.read(count)
    if len(data) != count:
        raise FormatError(f"short read for {what}: wanted {count} B, got {len(data)} B at 0x{start:X}")
    return data


def read_cstring(handle, limit: int, what: str) -> str:
    """Read a NUL-terminated ASCII string, bounded by limit bytes."""
    out = bytearray()
    while True:
        if len(out) >= limit:
            raise FormatError(f"{what} not terminated within {limit} B at 0x{handle.tell():X}")
        ch = handle.read(1)
        if not ch:
            raise FormatError(f"{what} ran past end of file")
        if ch == b"\x00":
            break
        out += ch
    return out.decode("ascii", "replace")


def align_up(value: int, alignment: int) -> int:
    return (value + alignment - 1) & ~(alignment - 1)


def parse_header(handle, file_size: int) -> dict:
    handle.seek(0)
    signature = read_exact(handle, SIGNATURE_LEN, "signature")
    if signature[:7] != b"UnityFS" or signature[7] != 0:
        raise FormatError("not a UnityFS bundle: signature is not 'UnityFS\\0'")

    (format_version,) = struct.unpack(">I", read_exact(handle, FORMAT_VERSION_LEN, "format version"))
    player_version = read_cstring(handle, MAX_VERSION_STRING, "player version")
    engine_version = read_cstring(handle, MAX_VERSION_STRING, "engine revision")

    tail = read_exact(handle, FIXED_TAIL_LEN, "fixed header tail")
    declared_size = struct.unpack(">q", tail[0:8])[0]
    compressed_info_size = struct.unpack(">I", tail[8:12])[0]
    uncompressed_info_size = struct.unpack(">I", tail[12:16])[0]
    (flags,) = struct.unpack(">I", tail[16:20])
    header_end = handle.tell()

    if declared_size < 0:
        raise FormatError(f"declared bundle size is negative ({declared_size}) at 0x{header_end - FIXED_TAIL_LEN + 8:X}")
    if header_end > file_size:
        raise FormatError(f"header ends at 0x{header_end:X}, past end of file (0x{file_size:X})")
    if compressed_info_size > file_size:
        raise FormatError(f"blocksInfo size {compressed_info_size} B exceeds file size {file_size} B")

    if flags & FLAG_BLOCKS_INFO_AT_END:
        info_offset = file_size - compressed_info_size
        if info_offset < header_end:
            raise FormatError(f"blocksInfo starts at 0x{info_offset:X}, inside the header (end 0x{header_end:X})")
        data_start = align_up(header_end, DATA_ALIGN)
        data_end = info_offset
    else:
        info_offset = align_up(header_end, DATA_ALIGN)  # an inline table starts on a 16-byte boundary
        data_start = align_up(info_offset + compressed_info_size, DATA_ALIGN)
        data_end = file_size

    if data_start > data_end:
        raise FormatError(f"data region is empty or inverted: 0x{data_start:X}-0x{data_end:X}")

    return {
        "format_version": format_version,
        "player_version": player_version,
        "engine_version": engine_version,
        "declared_size": declared_size,
        "compressed_info_size": compressed_info_size,
        "uncompressed_info_size": uncompressed_info_size,
        "flags": flags,
        "codec": flags & FLAG_COMPRESSION_MASK,
        "encrypted_gcm": bool(flags & FLAG_ENCRYPTED_GCM),
        "encrypted_legacy": bool(flags & FLAG_ENCRYPTED_LEGACY),
        "blocks_info_at_end": bool(flags & FLAG_BLOCKS_INFO_AT_END),
        "header_end": header_end,
        "info_offset": info_offset,
        "data_start": data_start,
        "data_end": data_end,
    }


def walk_envelopes(handle, start: int, end: int) -> dict:
    """Walk [12B nonce][4B LE length][ciphertext][16B tag] without reading any payload."""
    cursor = start
    count = 0
    plaintext_total = 0
    first_nonce = None
    smallest = None
    largest = None

    while cursor < end:
        if count >= MAX_ENVELOPES:
            raise FormatError(f"more than {MAX_ENVELOPES} envelopes before 0x{end:X}; geometry is wrong")
        handle.seek(cursor)
        nonce = read_exact(handle, GCM_NONCE_LEN, f"nonce of envelope {count} at 0x{cursor:X}")
        (cipher_len,) = struct.unpack("<I", read_exact(handle, GCM_LEN_FIELD_LEN, f"length of envelope {count}"))
        if cipher_len == 0 or cipher_len > GCM_PLAINTEXT_MAX:
            raise FormatError(
                f"envelope {count} at 0x{cursor:X}: ciphertext length {cipher_len} outside 1..{GCM_PLAINTEXT_MAX}"
            )
        next_cursor = cursor + ENVELOPE_OVERHEAD + cipher_len
        if next_cursor > end:
            raise FormatError(
                f"envelope {count} at 0x{cursor:X} overruns the data region "
                f"(needs 0x{next_cursor:X}, region ends 0x{end:X})"
            )

        if first_nonce is None:
            first_nonce = nonce.hex()
        smallest = cipher_len if smallest is None else min(smallest, cipher_len)
        largest = cipher_len if largest is None else max(largest, cipher_len)
        plaintext_total += cipher_len
        count += 1
        cursor = next_cursor

    return {
        "count": count,
        "plaintext_total": plaintext_total,
        "overhead_total": count * ENVELOPE_OVERHEAD,
        "first_nonce": first_nonce,
        "smallest_ciphertext": smallest,
        "largest_ciphertext": largest,
    }


def parse_block_info(handle, offset: int, length: int, uncompressed_size: int, codec: int) -> dict:
    """Parse the blocksInfo blob, decompressing it first when the codec field says so."""
    if codec != CODEC_NONE and not TABLE_DECODER:
        return {
            "parsed": False,
            "reason": f"blocksInfo is {CODEC_NAMES.get(codec, hex(codec))}-compressed and verify_plain is missing",
            "blocks": [],
            "nodes": [],
        }
    if codec not in (CODEC_NONE, CODEC_LZ4, CODEC_LZ4HC):
        return {
            "parsed": False,
            "reason": f"blocksInfo uses codec {codec}, which has no decoder here",
            "blocks": [],
            "nodes": [],
        }

    handle.seek(offset)
    raw = read_exact(handle, length, "blocksInfo blob")
    if codec == CODEC_NONE:
        blob = raw
    else:
        try:
            blob = lz4_block_decompress(raw, uncompressed_size)
        except TableDecodeError as error:
            return {"parsed": False, "reason": f"blocksInfo did not decode: {error}", "blocks": [], "nodes": []}
    if len(blob) < BLOCK_INFO_HASH_LEN + 4:
        raise FormatError(f"blocksInfo blob is {len(blob)} B, too short to hold a hash and a block count")

    cursor = BLOCK_INFO_HASH_LEN
    (block_count,) = struct.unpack(">I", blob[cursor:cursor + 4])
    cursor += 4
    if block_count > MAX_BLOCKS:
        raise FormatError(f"blocksInfo declares {block_count} blocks, above the {MAX_BLOCKS} ceiling")

    blocks = []
    for index in range(block_count):
        if cursor + BLOCK_INFO_ENTRY_LEN > len(blob):
            raise FormatError(f"blocksInfo ends inside block entry {index}")
        uncompressed, compressed, block_flags = struct.unpack(">IIH", blob[cursor:cursor + BLOCK_INFO_ENTRY_LEN])
        cursor += BLOCK_INFO_ENTRY_LEN
        blocks.append({"uncompressed_size": uncompressed, "compressed_size": compressed, "flags": block_flags})

    if cursor + 4 > len(blob):
        raise FormatError("blocksInfo ends before the directory node count")
    (node_count,) = struct.unpack(">I", blob[cursor:cursor + 4])
    cursor += 4
    if node_count > MAX_NODES:
        raise FormatError(f"blocksInfo declares {node_count} nodes, above the {MAX_NODES} ceiling")

    nodes = []
    for index in range(node_count):
        if cursor + BLOCK_NODE_MIN_LEN > len(blob):
            raise FormatError(f"blocksInfo ends inside node {index}")
        _, node_size, _ = struct.unpack(">qqI", blob[cursor:cursor + BLOCK_NODE_MIN_LEN])
        cursor += BLOCK_NODE_MIN_LEN
        terminator = blob.find(b"\x00", cursor, cursor + MAX_NODE_PATH)
        if terminator < 0:
            raise FormatError(f"node {index} path is unterminated within {MAX_NODE_PATH} B")
        nodes.append({"index": index, "size": node_size, "path": blob[cursor:terminator].decode("utf-8", "replace")})
        cursor = terminator + 1

    return {
        "parsed": True,
        "reason": None,
        "trailing_bytes": len(blob) - cursor,
        "blocks": blocks,
        "nodes": nodes,
    }


def check_overhead_model(blocks: list[dict], envelope_plaintext_total: int) -> dict:
    """The stored compressedSize carries 32 B per envelope; undo it and compare with the walk."""
    expected_total = 0
    for block in blocks:
        stored = block["compressed_size"]
        envelopes = max(1, (stored + (GCM_PLAINTEXT_MAX + ENVELOPE_OVERHEAD) - 1) // (GCM_PLAINTEXT_MAX + ENVELOPE_OVERHEAD))
        expected_total += stored - envelopes * ENVELOPE_OVERHEAD
    return {
        "table_plaintext_total": expected_total,
        "walk_plaintext_total": envelope_plaintext_total,
        "consistent": expected_total == envelope_plaintext_total,
    }


def build_report(handle, file_size: int) -> dict:
    header = parse_header(handle, file_size)
    block_info = parse_block_info(
        handle, header["info_offset"], header["compressed_info_size"],
        header["uncompressed_info_size"], header["codec"],
    )
    envelopes = walk_envelopes(handle, header["data_start"], header["data_end"]) if header["encrypted_gcm"] else None
    report = {
        "file_size": file_size,
        "header": header,
        "envelopes": envelopes,
        "block_info": block_info,
        "overhead_check": None,
    }

    if envelopes and block_info["parsed"] and block_info["blocks"]:
        report["overhead_check"] = check_overhead_model(block_info["blocks"], envelopes["plaintext_total"])

    if envelopes:
        report["verdict"] = (
            f"DWR-encrypted: {envelopes['count']} AES-256-GCM envelopes, "
            f"{envelopes['plaintext_total']} B plaintext behind them, key required"
        )
    elif header["encrypted_legacy"]:
        fits = block_info["parsed"] and (
            sum(block["compressed_size"] for block in block_info["blocks"])
            == header["data_end"] - header["data_start"]
        )
        report["verdict"] = (
            "flag 0x200 set but no GCM envelopes: the block table is plaintext and its sizes cover the "
            "data region exactly, so the payload is stored per the table"
            if fits
            else "flag 0x200 set, no GCM envelopes, and the block table does not cover the data region"
        )
    else:
        report["verdict"] = "unencrypted UnityFS bundle: no encryption flag, data region is block payload"
    return report


def inspect_file(path: str) -> dict:
    """Inspect one path and never raise: the status field names every failure."""
    record = {"path": path, "size": None, "status": "ok", "detail": None, "report": None}
    try:
        record["size"] = os.stat(path).st_size
    except OSError as error:
        record["status"] = "unreadable"
        record["detail"] = str(error)
        return record

    if record["size"] == 0:
        record["status"] = "empty"
        return record
    if record["size"] > MAX_FILE_BYTES:
        record["status"] = "oversize"
        record["detail"] = f"{record['size']} B exceeds the {MAX_FILE_BYTES} B ceiling"
        return record

    try:
        with open(path, "rb") as handle:
            if handle.read(SIGNATURE_LEN)[:7] != b"UnityFS":
                record["status"] = "not-a-bundle"
                return record
            record["report"] = build_report(handle, record["size"])
    except FormatError as error:
        record["status"] = "malformed"
        record["detail"] = str(error)
    except OSError as error:
        record["status"] = "unreadable"
        record["detail"] = str(error)
    return record


def storage_kind(record: dict) -> str:
    """How the data region is carried."""
    if record["status"] != "ok":
        return record["status"]
    header = record["report"]["header"]
    if header["encrypted_gcm"]:
        return "gcm"
    return "unencrypted-0x200" if header["encrypted_legacy"] else "unencrypted"


def content_kind(record: dict) -> str:
    """What the plaintext directory says this bundle is; nothing is inferred from the payload."""
    if record["status"] != "ok":
        return "n/a"
    block_info = record["report"]["block_info"]
    if not block_info["parsed"]:
        return "table-unreadable"
    paths = [node["path"] for node in block_info["nodes"]]
    if any(name.startswith("BuildPlayer-") or name.endswith(".sharedAssets") for name in paths):
        return "world"
    if paths and all(name.startswith("CAB-") for name in paths):
        return "cab-only"
    return "unrecognised"


def scene_name(record: dict) -> str:
    report = record.get("report")
    if not report or not report["block_info"]["parsed"]:
        return ""
    for node in report["block_info"]["nodes"]:
        if node["path"].startswith("BuildPlayer-") or node["path"].endswith(".sharedAssets"):
            return node["path"]
    return ""


def block_decode_check(record: dict, deep: bool) -> tuple[bool, str]:
    """Decode block 0 -- or every block -- and validate the SerializedFile header it produces."""
    if not TABLE_DECODER:
        return False, "verify_plain.py is missing"
    try:
        result = verify_bundle(record["path"], None if deep else 1)
    except TableDecodeError as error:
        return False, str(error)
    except OSError as error:
        return False, str(error)
    failed = [label for label, passed, _ in result["checks"] if not passed]
    return result["ok"], "; ".join(failed)


def walk_tree(root: str) -> list[str]:
    paths = []
    for dirpath, dirnames, filenames in os.walk(root):
        dirnames.sort()
        for name in sorted(filenames):
            paths.append(os.path.join(dirpath, name))
    return paths


def summarise(records: list[dict], deep: bool) -> dict:
    storage: dict[str, dict] = {}
    content: dict[str, dict] = {}
    malformed = []
    mismatched = []
    unverified = []
    histogram: dict[int, int] = {}
    plaintext_total = 0
    decoded_bytes = 0

    for record in records:
        if record["status"] == "ok":
            flags = record["report"]["header"]["flags"]
            histogram[flags] = histogram.get(flags, 0) + 1
            if record["report"]["envelopes"]:
                plaintext_total += record["report"]["envelopes"]["plaintext_total"]
            overhead = record["report"]["overhead_check"]
            if overhead and not overhead["consistent"]:
                mismatched.append(record["path"])
        elif record["status"] == "malformed":
            malformed.append({"path": record["path"], "size": record["size"], "detail": record["detail"]})

        storage_name = storage_kind(record)
        for table, kind in ((storage, storage_name), (content, content_kind(record))):
            bucket = table.setdefault(kind, {"count": 0, "bytes": 0, "largest": [], "verified": 0})
            bucket["count"] += 1
            bucket["bytes"] += record["size"] or 0
            if record["status"] == "ok" and kind in LISTED_KINDS:
                bucket["largest"].append(
                    (record["size"], record["path"], scene_name(record) if kind == "world" else "")
                )

        if storage_name in PLAINTEXT_KINDS and record["status"] == "ok":
            decoded, reason = block_decode_check(record, deep)
            if decoded:
                storage[storage_name]["verified"] += 1
                block_info = record["report"]["block_info"]
                if deep and block_info["parsed"]:
                    decoded_bytes += sum(block["uncompressed_size"] for block in block_info["blocks"])
            else:
                unverified.append({"path": record["path"], "reason": reason})

    for table in (storage, content):
        for bucket in table.values():
            bucket["largest"].sort(reverse=True)
            del bucket["largest"][TOP_BY_SIZE:]

    return {
        "files": len(records),
        "bytes": sum(record["size"] or 0 for record in records),
        "plaintext_total": plaintext_total,
        "decoded_bytes": decoded_bytes if deep else None,
        "storage": storage,
        "content": content,
        "malformed": malformed,
        "unverified": unverified,
        "overhead_mismatches": mismatched,
        "flag_histogram": {hex(flags): count for flags, count in sorted(histogram.items(), key=lambda item: -item[1])},
    }


def print_report(report: dict, file_size: int) -> None:
    header = report["header"]
    print(f"signature        : UnityFS, format {header['format_version']}")
    print(f"player version   : {header['player_version'] or '(empty)'}")
    print(f"engine revision  : {header['engine_version'] or '(empty)'}")
    print(f"dataflags        : 0x{header['flags']:08X}  codec={CODEC_NAMES.get(header['codec'], hex(header['codec']))}"
          f"  gcm={int(header['encrypted_gcm'])}  legacy={int(header['encrypted_legacy'])}"
          f"  blocksInfoAtEnd={int(header['blocks_info_at_end'])}")
    print(f"declared size    : {header['declared_size']} B"
          f"  ({'matches file' if header['declared_size'] == file_size else 'DIFFERS from file size'})")
    print(f"blocksInfo       : 0x{header['info_offset']:X}, {header['compressed_info_size']} B"
          f" (uncompressed {header['uncompressed_info_size']} B)")
    print(f"data region      : 0x{header['data_start']:X} - 0x{header['data_end']:X}"
          f"  ({header['data_end'] - header['data_start']} B)")

    envelopes = report["envelopes"]
    if envelopes:
        print(f"envelopes        : {envelopes['count']}"
              f"  plaintext {envelopes['plaintext_total']} B"
              f"  framing {envelopes['overhead_total']} B")
        print(f"chunk sizes      : min {envelopes['smallest_ciphertext']} B, max {envelopes['largest_ciphertext']} B")
        print(f"first nonce      : {envelopes['first_nonce']}")

    block_info = report["block_info"]
    if block_info["parsed"]:
        print(f"table            : {len(block_info['blocks'])} block(s), {len(block_info['nodes'])} node(s),"
              f" {block_info['trailing_bytes']} trailing B")
        for node in block_info["nodes"][:16]:
            print(f"  node {node['index']}: {node['size']} B  {node['path']}")
        if len(block_info["nodes"]) > 16:
            print(f"  ... {len(block_info['nodes']) - 16} more node(s)")
    else:
        print(f"table            : not parsed -- {block_info['reason']}")

    overhead = report["overhead_check"]
    if overhead:
        state = "MATCH" if overhead["consistent"] else "MISMATCH"
        print(f"overhead model   : {state}  table {overhead['table_plaintext_total']} B"
              f" vs envelopes {overhead['walk_plaintext_total']} B"
              "  (32 B of framing per envelope is included in each stored compressedSize)")

    print(f"verdict          : {report['verdict']}")


def print_table(title: str, table: dict, with_verified: bool = False) -> None:
    print()
    header = f"{title:20s} {'count':>8s} {'bytes':>16s}"
    print(header + ("  decoded" if with_verified else ""))
    for kind in sorted(table, key=lambda name: -table[name]["bytes"]):
        bucket = table[kind]
        row = f"{kind:20s} {bucket['count']:8d} {bucket['bytes']:16d}"
        if with_verified:
            row += f"  {bucket['verified']:7d}" if kind in PLAINTEXT_KINDS else f"  {'-':>7s}"
        print(row)


def print_summary(summary: dict, deep: bool) -> None:
    print(f"files            : {summary['files']}  ({summary['bytes']} B on disk)")
    print(f"plaintext behind : {summary['plaintext_total']} B of AES-GCM ciphertext")
    print(f"overhead model   : {len(summary['overhead_mismatches'])} bundle(s) disagree with the envelope walk")
    print("dataflags        : " + ", ".join(f"{flags} x{count}" for flags, count in summary["flag_histogram"].items()))

    print_table("storage", summary["storage"], with_verified=True)
    print_table("content", summary["content"])
    print()
    if deep:
        print(f"decoded          : every block of every enveloped-free bundle decoded, {summary['decoded_bytes']} B")
    else:
        print("decoded          : block 0 LZ4-decoded and its SerializedFile header validated, every bundle")
    print("                   without the envelope flag; failures are listed below")
    for entry in summary["unverified"][:TOP_BY_SIZE]:
        print(f"  UNVERIFIED {entry['path']}\n      {entry['reason']}")

    for kind in ("world", "cab-only"):
        bucket = summary["content"].get(kind)
        if not bucket or not bucket["largest"]:
            continue
        print()
        print(f"largest {kind}:")
        for size, path, label in bucket["largest"]:
            print(f"  {size:12d} B  {os.path.basename(os.path.dirname(path))}/{os.path.basename(path)}"
                  + (f"  [{label}]" if label else ""))

    unencrypted = summary["storage"].get("unencrypted")
    if unencrypted and unencrypted["largest"]:
        print()
        print("largest unencrypted:")
        for size, path, _ in unencrypted["largest"]:
            print(f"  {size:12d} B  {os.path.basename(os.path.dirname(path))}")

    if summary["malformed"]:
        print()
        print(f"malformed ({len(summary['malformed'])}), first {TOP_BY_SIZE}:")
        for entry in summary["malformed"][:TOP_BY_SIZE]:
            print(f"  {entry['size']} B  {entry['path']}\n      {entry['detail']}")


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(
        description=(
            "Report the container structure of VRChat cache bundles. "
            "Pass a file for one report, a directory for an aggregate summary. Does not decrypt."
        )
    )
    parser.add_argument("path", help="a bundle file, or a directory to summarise")
    parser.add_argument("--json", action="store_true", help="emit the result as JSON")
    parser.add_argument("--deep", action="store_true",
                        help="decode every block of each plaintext bundle, not just block 0")
    args = parser.parse_args(argv)

    if os.path.isdir(args.path):
        paths = walk_tree(args.path)
        if not paths:
            print(f"error: {args.path} contains no files", file=sys.stderr)
            return 1
        summary = summarise([inspect_file(path) for path in paths], args.deep)
        if args.json:
            print(json.dumps(summary, indent=2))
        else:
            print_summary(summary, args.deep)
        return 0

    record = inspect_file(args.path)
    if record["status"] != "ok":
        print(f"{record['status']}: {record['detail'] or args.path}", file=sys.stderr)
        return 2 if record["status"] == "malformed" else 1

    if args.json:
        print(json.dumps({"path": os.path.abspath(args.path), **record["report"]}, indent=2))
    else:
        print(f"file             : {os.path.abspath(args.path)}  ({record['size']} B)")
        print_report(record["report"], record["size"])
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
