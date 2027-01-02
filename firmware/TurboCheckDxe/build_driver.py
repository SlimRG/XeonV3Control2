#!/usr/bin/env python3
"""Build an X99/AMI DXE driver and its PI FFS wrapper."""
from __future__ import annotations

import argparse
import hashlib
import lzma
import shutil
import struct
import subprocess
import sys
import uuid
from dataclasses import dataclass
from pathlib import Path

FILE_GUID = uuid.UUID("0d8a3f2e-73ec-4f71-9cf6-59b0e984d25b")
LZMA_GUID = uuid.UUID("ee4e5898-3914-4259-9d6e-dc7bd79403cf")
VARIABLE_ARCH_GUID = uuid.UUID("1e5668e2-8481-11d4-bcf1-0080c73c8881")
VARIABLE_WRITE_ARCH_GUID = uuid.UUID("6441f818-6362-4e44-b570-7dba31dd2453")
MP_SERVICES_GUID = uuid.UUID("3fdda605-a76e-4f46-ad29-12f4531b3d08")
BLOCK_IO_GUID = uuid.UUID("964e5b21-6459-11d2-8e39-00a0c969723b")
# Keep the Unlock FFS GUID stable when updating its executable or version.
UNLOCK_GUID = uuid.UUID("11a1ef73-78b8-45db-828b-fd01667e7e46")
RAID0_GUID = uuid.UUID("b7c4a0e2-3f5d-4e8a-9c61-2d8f7b1a5e30")

FFS_DRIVER = 0x07
FFS_SMM = 0x0A
FFS_ATTRIB_NONE = 0x00
FFS_FIXED_CHECKSUM = 0xAA
FFS_DATA_VALID_PHYSICAL_ERASE_FF = 0xF8
SECTION_GUID_DEFINED = 0x02
SECTION_PE32 = 0x10
SECTION_DXE_DEPEX = 0x13
SECTION_VERSION = 0x14
SECTION_UI = 0x15
GUIDED_PROCESSING_REQUIRED = 0x0001
GUIDED_DATA_OFFSET = 24

DEP_PUSH = 0x02
DEP_AND = 0x03
DEP_END = 0x08

PE32_PLUS = 0x20B
PE_MACHINE_X64 = 0x8664
PE_SUBSYSTEM_EFI_BOOT_SERVICE_DRIVER = 11
PE_CHARACTERISTIC_EXECUTABLE = 0x0002
PE_CHARACTERISTIC_LARGE_ADDRESS_AWARE = 0x0020
PE_CHARACTERISTIC_DLL = 0x2000
PE_EXPECTED_CHARACTERISTICS = (
    PE_CHARACTERISTIC_EXECUTABLE | PE_CHARACTERISTIC_LARGE_ADDRESS_AWARE | PE_CHARACTERISTIC_DLL
)
PE_NATIVE_ALIGNMENT = 0x20


@dataclass(frozen=True)
class Driver:
    name: str
    entry: str
    file_guid: uuid.UUID
    resource: str | None
    ui: str
    version: str
    dependencies: tuple[uuid.UUID, ...]
    compiler_flags: tuple[str, ...] = ()
    outer_metadata: bool = False
    ffs_type: int = FFS_DRIVER


DRIVERS = {
    "smartfan": Driver("SmartFanDxe", "SmartFanEntry", uuid.UUID("42042da8-755b-4fb6-8f18-1202eb58f9ab"),
                       "SmartFan/XeonV3SmartFan.ffs", "XeonV3 SmartFan S3", "1.2",
                       (uuid.UUID("e857caf6-c046-45dc-be3f-ee0765fba887"),), ("-Os",), outer_metadata=True),
    "check": Driver("TurboCheckDxe", "TurboCheckEntry", FILE_GUID, "TurboCheck/XeonV3TurboCheck.ffs",
                    "XeonV3 Turbo Check", "1.1", (VARIABLE_ARCH_GUID, VARIABLE_WRITE_ARCH_GUID)),
    "unlock": Driver("TurboUnlockDxe", "TurboUnlockEntry", UNLOCK_GUID, "TurboUnlock/XeonV3TurboUnlock.ffs",
                     "SlimRG TurboBoost Unlock", "0.54", (MP_SERVICES_GUID,), ("-O2",), outer_metadata=True),
    "raid0": Driver("Raid0Dxe", "Raid0Entry", RAID0_GUID, "Raid0/XeonV3Raid0.ffs",
                    "XeonV3 RAID0 S3", "1.0", (BLOCK_IO_GUID,), ("-Os", "-fno-builtin"), outer_metadata=True),
    # Debugging aid; its FFS stays outside the application resources.
    "postlog": Driver("PostCodeLog", "PostCodeLogEntry", uuid.UUID("7b3c2f10-5a4d-4e2b-8c1f-6d9a0e4b7c35"),
                      None, "XeonV3 Post Code Log", "1.1", (VARIABLE_ARCH_GUID,), ("-Os",), outer_metadata=True),
}


def u24(value: int) -> bytes:
    if not 0 <= value < 0xFFFFFF:
        raise ValueError(f"value does not fit a normal PI 24-bit size: {value}")
    return value.to_bytes(3, "little")


def align(data: bytearray, boundary: int) -> None:
    data.extend(b"\x00" * ((-len(data)) % boundary))


def section(kind: int, payload: bytes) -> bytes:
    size = 4 + len(payload)
    return u24(size) + bytes([kind]) + payload


def depex_payload(driver: Driver) -> bytes:
    payload = bytearray()
    for index, guid in enumerate(driver.dependencies):
        payload.append(DEP_PUSH)
        payload += guid.bytes_le
        if index != 0:
            payload.append(DEP_AND)
    payload.append(DEP_END)
    return bytes(payload)


def lzma_alone(payload: bytes) -> bytes:
    filters = [{
        "id": lzma.FILTER_LZMA1,
        "dict_size": 1 << 24,
        "lc": 3,
        "lp": 0,
        "pb": 2,
        "mode": lzma.MODE_NORMAL,
        "nice_len": 64,
        "mf": lzma.MF_BT4,
    }]
    encoded = bytearray(lzma.compress(payload, format=lzma.FORMAT_ALONE, filters=filters))
    if len(encoded) < 13 or encoded[0] != 0x5D or encoded[1:5] != (1 << 24).to_bytes(4, "little"):
        raise ValueError("unexpected LZMA-alone properties")
    if lzma.decompress(bytes(encoded), format=lzma.FORMAT_ALONE) != payload:
        raise ValueError("LZMA guided payload failed round-trip validation")
    # AMI X99 guided sections carry the exact expanded size rather than the
    # generic unknown-size marker emitted by Python's LZMA-alone encoder.
    encoded[5:13] = len(payload).to_bytes(8, "little")
    return bytes(encoded)


def metadata_sections(driver: Driver) -> tuple[tuple[int, bytes], ...]:
    return (
        (SECTION_UI, (driver.ui + "\0").encode("utf-16le")),
        (SECTION_VERSION, b"\x00\x00" + (driver.version + "\0").encode("utf-16le")),
    )


def build_ffs(pe: bytes, driver: Driver) -> bytes:
    inner = bytearray()
    inner += section(SECTION_PE32, pe)
    # SMM files use the MM dependency section, DXE files the DXE one.
    body = bytearray()
    if driver.dependencies:
        body += section(SECTION_DXE_DEPEX if driver.ffs_type == FFS_DRIVER else 0x1C,
                        depex_payload(driver))
    metadata_stream = body if driver.outer_metadata else inner
    for kind, payload in metadata_sections(driver):
        align(metadata_stream, 4)
        metadata_stream += section(kind, payload)

    guided_payload = bytearray()
    guided_payload += LZMA_GUID.bytes_le
    guided_payload += GUIDED_DATA_OFFSET.to_bytes(2, "little")
    guided_payload += GUIDED_PROCESSING_REQUIRED.to_bytes(2, "little")
    guided_payload += lzma_alone(bytes(inner))

    align(body, 4)
    body += section(SECTION_GUID_DEFINED, bytes(guided_payload))

    # PI FFS FileSize ends at the last section byte.  8-byte alignment belongs
    # to the firmware-volume file stream and must remain erase-byte padding
    # outside the file.  Including zero padding in FileSize leaves a fake
    # zero-sized section header that old AMI DXE dispatchers may reject.
    total = 24 + len(body)
    if total >= 0xFFFFFF:
        raise ValueError("FFS wrapper unexpectedly requires EFI_FFS_FILE_HEADER2")

    header = bytearray(24)
    header[0:16] = driver.file_guid.bytes_le
    header[17] = FFS_FIXED_CHECKSUM
    header[18] = driver.ffs_type
    header[19] = FFS_ATTRIB_NONE
    header[20:23] = u24(total)
    header[23] = FFS_DATA_VALID_PHYSICAL_ERASE_FF

    image = header + body
    image[16] = 0
    header_sum = sum(value for index, value in enumerate(image[:24]) if index not in (17, 23))
    image[16] = (-header_sum) & 0xFF
    validate_ffs(image, pe, driver)
    return bytes(image)


def iter_sections(stream: bytes):
    offset = 0
    while offset <= len(stream) - 4:
        size = int.from_bytes(stream[offset:offset + 3], "little")
        if size == 0:
            return
        if size < 4 or offset + size > len(stream):
            raise ValueError("invalid FFS section stream")
        yield offset, size, stream[offset + 3], stream[offset + 4:offset + size]
        offset = (offset + size + 3) & ~3


def validate_ffs(ffs: bytes | bytearray, pe: bytes, driver: Driver) -> None:
    if len(ffs) < 24 or int.from_bytes(ffs[20:23], "little") != len(ffs):
        raise ValueError("invalid FFS size")
    if uuid.UUID(bytes_le=bytes(ffs[:16])) != driver.file_guid or ffs[18] != driver.ffs_type:
        raise ValueError("invalid FFS identity")
    if ffs[19] != FFS_ATTRIB_NONE or ffs[17] != FFS_FIXED_CHECKSUM:
        raise ValueError("FFS attributes/checksum do not match native X99 file convention")
    if sum(value for index, value in enumerate(ffs[:24]) if index not in (17, 23)) & 0xFF:
        raise ValueError("invalid FFS header checksum")

    seen_depex = False
    seen_guided = False
    outer_metadata = []
    inner_metadata = []
    last_outer_end = 0
    for section_offset, section_size, kind, payload in iter_sections(bytes(ffs[24:])):
        last_outer_end = section_offset + section_size
        if kind == (SECTION_DXE_DEPEX if driver.ffs_type == FFS_DRIVER else 0x1C):
            if seen_depex:
                raise ValueError("duplicate DXE DEPEX")
            if payload != depex_payload(driver):
                raise ValueError("DXE DEPEX does not match driver dependencies")
            seen_depex = True
        elif kind in (SECTION_UI, SECTION_VERSION):
            outer_metadata.append((kind, payload))
        elif kind == SECTION_GUID_DEFINED:
            if seen_guided or len(payload) < GUIDED_DATA_OFFSET - 4:
                raise ValueError("invalid/duplicate guided section")
            definition = uuid.UUID(bytes_le=payload[:16])
            data_offset = int.from_bytes(payload[16:18], "little")
            attributes = int.from_bytes(payload[18:20], "little")
            if definition != LZMA_GUID or data_offset != GUIDED_DATA_OFFSET or attributes != GUIDED_PROCESSING_REQUIRED:
                raise ValueError("guided section does not match native AMI LZMA convention")
            # payload begins after the common 4-byte section header, so DataOffset=24 -> payload offset 20.
            compressed = bytearray(payload[data_offset - 4:])
            declared_size = int.from_bytes(compressed[5:13], "little")
            compressed[5:13] = b"\xFF" * 8
            expanded = lzma.decompress(bytes(compressed), format=lzma.FORMAT_ALONE)
            if declared_size != len(expanded):
                raise ValueError("LZMA guided payload size does not match its exact-size header")
            seen_pe = False
            last_inner_end = 0
            for inner_offset, inner_size, inner_kind, inner_payload in iter_sections(expanded):
                last_inner_end = inner_offset + inner_size
                if inner_kind == SECTION_PE32:
                    if seen_pe or inner_payload != pe:
                        raise ValueError("PE32 section mismatch")
                    seen_pe = True
                elif inner_kind in (SECTION_UI, SECTION_VERSION):
                    inner_metadata.append((inner_kind, inner_payload))
            if not seen_pe:
                raise ValueError("PE32 section missing")
            if last_inner_end != len(expanded):
                raise ValueError("encapsulated section stream contains trailing bytes")
            seen_guided = True
    if (driver.dependencies and not seen_depex) or not seen_guided:
        raise ValueError("required DEPEX/guided section missing")
    expected = metadata_sections(driver)
    actual = (tuple(outer_metadata), tuple(inner_metadata))
    if actual != ((expected, ()) if driver.outer_metadata else ((), expected)):
        raise ValueError("UI/VERSION sections do not match driver metadata")
    if last_outer_end != len(ffs) - 24:
        raise ValueError("FFS file contains trailing bytes after its last section")


def validate_native_ami_pe(pe: bytes) -> None:
    if len(pe) < 0x100 or pe[:2] != b"MZ":
        raise ValueError("linked output is not PE/COFF")
    pe_offset = struct.unpack_from("<I", pe, 0x3C)[0]
    if pe_offset > len(pe) - 24 or pe[pe_offset:pe_offset + 4] != b"PE\0\0":
        raise ValueError("invalid PE signature")
    coff = pe_offset + 4
    machine, _, timestamp, _, _, optional_size, characteristics = struct.unpack_from("<HHIIIHH", pe, coff)
    optional = coff + 20
    if optional > len(pe) - optional_size or optional_size < 0xF0:
        raise ValueError("invalid PE optional header")
    if struct.unpack_from("<H", pe, optional)[0] != PE32_PLUS or machine != PE_MACHINE_X64:
        raise ValueError("driver must be x64 PE32+")
    image_base = struct.unpack_from("<Q", pe, optional + 24)[0]
    section_alignment = struct.unpack_from("<I", pe, optional + 32)[0]
    file_alignment = struct.unpack_from("<I", pe, optional + 36)[0]
    os_version = struct.unpack_from("<HH", pe, optional + 40)
    subsystem_version = struct.unpack_from("<HH", pe, optional + 48)
    subsystem = struct.unpack_from("<H", pe, optional + 68)[0]
    dll_characteristics = struct.unpack_from("<H", pe, optional + 70)[0]
    import_rva, import_size = struct.unpack_from("<II", pe, optional + 112 + 8)
    reloc_rva, reloc_size = struct.unpack_from("<II", pe, optional + 112 + 8 * 5)
    if timestamp != 0:
        raise ValueError("PE timestamp must be deterministic")
    if characteristics != PE_EXPECTED_CHARACTERISTICS:
        raise ValueError(f"unexpected PE characteristics 0x{characteristics:04X}")
    if image_base != 0 or section_alignment != PE_NATIVE_ALIGNMENT or file_alignment != PE_NATIVE_ALIGNMENT:
        raise ValueError("PE layout does not match native AMI X99 DXE convention")
    if os_version != (0, 0) or subsystem_version != (0, 0):
        raise ValueError("PE OS/subsystem version must be 0.0 for X99 AMI compatibility")
    if subsystem != PE_SUBSYSTEM_EFI_BOOT_SERVICE_DRIVER or dll_characteristics != 0:
        raise ValueError("unexpected EFI subsystem/DLL characteristics")
    if import_rva != 0 or import_size != 0:
        raise ValueError("freestanding DXE driver unexpectedly imports external symbols")
    if reloc_rva == 0 or reloc_size == 0:
        raise ValueError("DXE image has no base relocations")


def command(*args: str) -> None:
    subprocess.run(args, check=True)


def main() -> int:
    here = Path(__file__).resolve().parent
    parser = argparse.ArgumentParser()
    parser.add_argument("--clang", default=shutil.which("clang") or "clang")
    parser.add_argument("--lld-link", dest="lld", default=shutil.which("lld-link") or "lld-link")
    parser.add_argument("--driver", choices=DRIVERS, default="check")
    parser.add_argument("--output-dir", type=Path)
    parser.add_argument("--ffs-output", type=Path)
    args = parser.parse_args()

    driver = DRIVERS[args.driver]
    driver_dir = here.parent / driver.name
    out = (args.output_dir or driver_dir / "out").resolve()
    if args.ffs_output is None and driver.resource is None:
        parser.error(f"--ffs-output is required for the {args.driver} driver")
    ffs_output = args.ffs_output or here.parent.parent / "src" / "XeonV3Control.Core" / "Firmware" / driver.resource
    out.mkdir(parents=True, exist_ok=True)
    source = driver_dir / (driver.name + ".c")
    obj = out / (driver.name + ".obj")
    efi = out / (driver.name + ".efi")

    compile_flags = (
        args.clang,
        "--target=x86_64-pc-windows-msvc",
        "-ffreestanding",
        "-fshort-wchar",
        "-mno-red-zone",
        "-fno-stack-protector",
        "-fno-asynchronous-unwind-tables",
        "-Wall",
        "-Wextra",
        "-Werror",
        *driver.compiler_flags,
        "-I",
        str(out),
    )
    if args.driver == "unlock":
        command(sys.executable, str(driver_dir / "build_setup_form.py"), str(out / "SetupFormData.h"))

    command(
        *compile_flags,
        "-c",
        str(source),
        "-o",
        str(obj),
    )
    objects = [str(obj)]
    if args.driver == "unlock":
        qr_obj = out / "qrcodegen.obj"
        command(
            *compile_flags,
            "-DNDEBUG",
            "-mno-stack-arg-probe",
            "-Oz",
            "-ffunction-sections",
            "-fdata-sections",
            "-c",
            str(driver_dir / "qrcodegen" / "qrcodegen.c"),
            "-o",
            str(qr_obj),
        )
        objects.append(str(qr_obj))
    if args.driver in ("unlock", "raid0"):
        shim_obj = out / "RuntimeShims.obj"
        command(
            *compile_flags,
            "-fno-builtin",
            "-O1",
            "-c",
            str(here.parent / "TurboUnlockDxe" / "RuntimeShims.c"),
            "-o",
            str(shim_obj),
        )
        objects.append(str(shim_obj))
    command(
        args.lld,
        "/subsystem:efi_boot_service_driver,0.0",
        f"/entry:{driver.entry}",
        "/nodefaultlib",
        "/machine:x64",
        "/dll",
        "/driver",
        "/base:0",
        "/align:32",
        "/filealign:32",
        "/dynamicbase:no",
        "/nxcompat:no",
        "/highentropyva:no",
        "/timestamp:0",
        f"/out:{efi}",
        *objects,
    )

    pe = efi.read_bytes()
    if DRIVERS[args.driver].ffs_type == FFS_DRIVER:
        validate_native_ami_pe(pe)
    if args.driver == "unlock":
        setup_obj = out / "TurboUnlockSetup.obj"
        setup_efi = out / "TurboUnlockSetup.efi"
        command(*compile_flags, "-c", str(driver_dir / "TurboUnlockSetup.c"), "-o", str(setup_obj))
        command(args.lld, "/subsystem:efi_application,0.0", "/entry:TurboUnlockSetupEntry",
                "/nodefaultlib", "/machine:x64", "/timestamp:0", f"/out:{setup_efi}", str(setup_obj))
        print(f"UEFI settings: {setup_efi}")
    ffs = build_ffs(pe, driver)
    ffs_output.parent.mkdir(parents=True, exist_ok=True)
    ffs_output.write_bytes(ffs)

    print(f"EFI: {efi} ({len(pe)} bytes, SHA-256 {hashlib.sha256(pe).hexdigest().upper()})")
    print(f"FFS: {ffs_output} ({len(ffs)} bytes, SHA-256 {hashlib.sha256(ffs).hexdigest().upper()})")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
