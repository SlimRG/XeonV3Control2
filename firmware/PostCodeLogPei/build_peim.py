"""Build the standalone debug PEIM that logs port 0x80 into an NVRAM variable."""
import argparse
import hashlib
from pathlib import Path
import struct
import subprocess
import sys
import tempfile
import uuid

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent / "TurboCheckDxe"))
from build_driver import DEP_AND, DEP_END, DEP_PUSH, FFS_DATA_VALID_PHYSICAL_ERASE_FF, section, u24

FILE_GUID = uuid.UUID("7e5d2c91-4b8a-4f03-9c21-6d840a3fb572")
VARIABLES = uuid.UUID("2ab86ef5-ecb5-4134-b556-3854ca1fe1b4")
FFS_TYPE_PEIM = 0x06


def build_ffs(pe: bytes) -> bytes:
    dependency = bytes([DEP_PUSH]) + VARIABLES.bytes_le + bytes([DEP_END])
    body = (section(0x15, "XeonV3 Post Code Log PEI\0".encode("utf-16le")) +
            section(0x1B, dependency) + section(0x10, pe))
    header = bytearray(FILE_GUID.bytes_le + bytes([0, 0, FFS_TYPE_PEIM, 0x40]))  # checksum attribute
    header += u24(24 + len(body))
    header[16] = -sum(header) & 0xFF
    header[17] = -sum(body) & 0xFF
    header.append(FFS_DATA_VALID_PHYSICAL_ERASE_FF)
    return bytes(header + body)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--clang", default="clang")
    parser.add_argument("--lld-link", dest="lld", default="lld-link")
    parser.add_argument("--ffs-output", type=Path, default=HERE / "out" / "XeonV3PostCodeLogPei.ffs")
    args = parser.parse_args()
    args.ffs_output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory() as directory:
        obj = Path(directory) / "postlog-pei.obj"
        image = obj.with_suffix(".efi")
        subprocess.run([args.clang, "--target=i686-pc-windows-msvc", "-std=c11", "-Wall", "-Wextra",
                        "-Werror", "-ffreestanding", "-fshort-wchar", "-fno-stack-protector",
                        "-fno-asynchronous-unwind-tables", "-fno-builtin", "-mno-sse", "-mno-sse2",
                        "-Oz", "-c", HERE / "PostCodeLogPei.c", "-o", obj], check=True)
        subprocess.run([args.lld, "/machine:x86", "/entry:PostCodeLogPeiEntry", "/nodefaultlib",
                        "/subsystem:efi_boot_service_driver,0.0", "/base:0", "/driver",
                        "/filealign:32", "/align:32", "/timestamp:0", "/safeseh:no",
                        "/merge:.rdata=.text", f"/out:{image}", obj], check=True)
        result = build_ffs(image.read_bytes())
    args.ffs_output.write_bytes(result)
    print(f"{args.ffs_output}: {len(result)} bytes, SHA-256 {hashlib.sha256(result).hexdigest()}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
