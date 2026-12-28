"""Build the fixed-address, uncompressed IA32 S3 PEIM for verified AMI PEI volumes."""
import argparse
import hashlib
from pathlib import Path
import shutil
import struct
import subprocess
import sys
import tempfile
import uuid


HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent / "TurboCheckDxe"))
from build_driver import (FFS_DATA_VALID_PHYSICAL_ERASE_FF,
                          SECTION_PE32, SECTION_UI, section, u24)

IMAGE_BASE = 0xFFEF0000
RELOC_BASE = 0x10000000
FFS_BASE = 0xFFEEFF90
FILE_GUID = uuid.UUID("5fef476a-718b-43c2-8204-7e5ac708c414")
MP_SERVICES = uuid.UUID("ee16160a-e8be-47a6-820a-c6900db0250a")
VARIABLES = uuid.UUID("2ab86ef5-ecb5-4134-b556-3854ca1fe1b4")
DEFAULT_OUTPUT = HERE.parents[1] / "src/XeonV3Control.Core/Firmware/TurboUnlock/XeonV3TurboS3Pei.ffs"
RELOC_OUTPUT = HERE.parents[1] / "src/XeonV3Control.Core/Firmware/TurboUnlock/XeonV3TurboS3PeiReloc.ffs"


def validate_image(pe, relocated):
    nt = struct.unpack_from("<I", pe, 60)[0]
    machine, count = struct.unpack_from("<HH", pe, nt + 4)
    characteristics = struct.unpack_from("<H", pe, nt + 22)[0]
    opt = nt + 24
    magic = struct.unpack_from("<H", pe, opt)[0]
    entry = struct.unpack_from("<I", pe, opt + 16)[0]
    base, alignment, raw_alignment = struct.unpack_from("<III", pe, opt + 28)
    expected_base = RELOC_BASE if relocated else IMAGE_BASE
    if (pe[nt:nt + 4] != b"PE\0\0" or magic != 0x10B or machine != 0x14C or
            count != (2 if relocated else 1) or
            base != expected_base or alignment != raw_alignment or
            struct.unpack_from("<H", pe, opt + 68)[0] != 11):
        raise ValueError("Unexpected PEIM image layout")
    text = opt + struct.unpack_from("<H", pe, nt + 20)[0]
    directories = struct.unpack_from("<I", pe, opt + 92)[0]
    if text + 40 > len(pe) or opt + 96 + directories * 8 > text:
        raise ValueError("Unexpected PEIM section table")
    # No imports: the image must not depend on a loader-provided import table.
    if 1 < directories and any(struct.unpack_from("<II", pe, opt + 96 + 8)):
        raise ValueError("PEIM must not import")
    reloc = struct.unpack_from("<II", pe, opt + 96 + 5 * 8) if 5 < directories else (0, 0)
    if relocated:
        # A pad-placed PEIM is loaded at an address chosen at runtime.
        if reloc == (0, 0) or characteristics & 0x0001:
            raise ValueError("Relocatable PEIM must carry base relocations")
    elif reloc != (0, 0):
        raise ValueError("Fixed PEIM must not relocate")
    size, rva, raw_size, raw = struct.unpack_from("<4I", pe, text + 8)
    if (raw != rva or size > raw_size or not rva <= entry < rva + size or
            (count == 1 and raw + raw_size != len(pe))):
        raise ValueError("PEIM cannot execute in place")
    if not (struct.unpack_from("<I", pe, text + 36)[0] & 0x20000000):  # IMAGE_SCN_MEM_EXECUTE
        raise ValueError("PEIM section is not executable")
    if pe.count(b"SLIMRG_S3_UV01\0\0" + bytes(68)) != 1:
        raise ValueError("Invalid PEIM voltage profile")


def build_ffs(pe, relocated=False):
    validate_image(pe, relocated)
    # Diagnostic build: dispatch unconditionally. The PEIM locates the PPIs at
    # runtime and records a stage failure when they are absent, so a DEPEX would
    # hide whether the dispatcher reaches this file during S3 resume.
    dependency = b""
    body = (section(0x1B, dependency) if dependency else b"") + section(SECTION_UI, "SlimRG S3 Undervolt\0".encode("utf-16le"))
    if relocated:
        # The image is relocated by the dispatcher, so the PE32 needs no fixed gap.
        body += section(SECTION_PE32, pe)
        extra = (-(24 + len(body))) % 8
        if extra:
            body += section(0x19, bytes((extra - 4) % 8))  # EFI_SECTION_RAW filler
    else:
        # The XIP PE32 must start exactly at IMAGE_BASE; pad the sections before it.
        gap = IMAGE_BASE - (FFS_BASE + 24 + len(body) + 4)
        if gap:
            if gap < 4:
                raise ValueError("Unexpected PE32 section offset")
            body += section(0x19, bytes(gap - 4))  # EFI_SECTION_RAW filler
        if FFS_BASE + 24 + len(body) + 4 != IMAGE_BASE:
            raise ValueError("Unexpected PE32 section offset")
        body += section(SECTION_PE32, pe)
    attributes = 0x40 if relocated else 0x44  # CHECKSUM, plus FIXED for the XIP image
    header = bytearray(FILE_GUID.bytes_le + bytes([0, 0, 6, attributes]))  # PEIM
    header += u24(24 + len(body))
    header[16] = -sum(header) & 0xFF
    header[17] = -sum(body) & 0xFF
    header.append(FFS_DATA_VALID_PHYSICAL_ERASE_FF)
    return header + body


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--ffs-output", type=Path, default=None)
    parser.add_argument("--clang", default=shutil.which("clang") or "clang")
    parser.add_argument("--lld-link", dest="lld", default=shutil.which("lld-link") or "lld-link")
    parser.add_argument("--reloc", action="store_true",
                        help="build the relocatable pad-placed PEIM instead of the fixed XIP one")
    args = parser.parse_args()
    relocated = args.reloc
    output = args.ffs_output or (RELOC_OUTPUT if relocated else DEFAULT_OUTPUT)
    with tempfile.TemporaryDirectory() as directory:
        obj = Path(directory) / "s3.obj"
        image = obj.with_suffix(".efi")
        subprocess.run([args.clang, "--target=i686-pc-windows-msvc", "-std=c11", "-Wall", "-Wextra",
                        "-Werror", "-ffreestanding", "-fshort-wchar", "-fno-stack-protector",
                        "-fno-asynchronous-unwind-tables", "-fno-builtin", "-mno-sse", "-mno-sse2",
                        "-Oz", "-c", HERE / "TurboS3Pei.c", "-o", obj], check=True)
        link = [args.lld, "/machine:x86", "/entry:TurboS3Entry", "/nodefaultlib",
                "/subsystem:efi_boot_service_driver,0.0", "/driver", "/filealign:32", "/align:32",
                "/timestamp:0", "/safeseh:no", "/merge:.rdata=.text", "/merge:.edata=.text",
                f"/out:{image}", obj]
        if relocated:
            link += [f"/base:{RELOC_BASE:#x}"]
        else:
            link += [f"/base:{IMAGE_BASE:#x}", "/fixed"]
        subprocess.run(link, check=True)
        result = build_ffs(image.read_bytes(), relocated)
    output.write_bytes(result)
    print(f"{output}: {len(result)} bytes, SHA-256 {hashlib.sha256(result).hexdigest()}")


if __name__ == "__main__":
    main()
