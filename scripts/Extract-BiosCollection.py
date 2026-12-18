#!/usr/bin/env python3
"""Extract raw BIOS images from the X99 collection packages with 7-Zip.

The collection directory is read-only input. Archive members are extracted to
a per-record staging directory, filtered by plausible BIOS size, hashed and
moved into a deduplicated images/ directory. Nested archives are followed up
to --depth levels. A manifest records where every unique image came from.
"""
import argparse
import csv
import hashlib
import json
import pathlib
import shutil
import subprocess
import sys

ARCHIVE_EXTENSIONS = {".zip", ".rar", ".7z", ".exe", ".uxz"}
# Binary payloads that are never a flashable BIOS image.
SKIP_EXTENSIONS = {".exe", ".msi", ".dll", ".sys", ".efi", ".pdf", ".txt", ".doc", ".docx", ".htm",
    ".html", ".xml", ".json", ".cmd", ".bat", ".sh", ".py", ".jar", ".cab", ".nsh", ".sig", ".pem",
    ".crt", ".cer", ".key", ".ini", ".inf", ".cat", ".map"}
MANIFEST = "images.csv"
STATE = "state.json"
FIELDS = ["sha256", "size", "record_id", "manufacturer", "model", "source_archive", "member"]
MIN_BYTES = 1024 * 1024
MAX_BYTES = 128 * 1024 * 1024


def list_entries(seven_zip: str, archive: pathlib.Path):
    result = subprocess.run([seven_zip, "l", "-slt", "-sccUTF-8", str(archive)],
        capture_output=True, text=True, encoding="utf-8", errors="replace")
    if result.returncode not in (0, 1):
        return []
    entries, current = [], None
    for line in result.stdout.splitlines():
        if line.startswith("Path = "):
            if current and current.get("path"):
                entries.append(current)
            current = {"path": line[7:], "size": 0, "directory": False}
        elif current is None:
            continue
        elif line.startswith("Size = "):
            try:
                current["size"] = int(line[7:] or 0)
            except ValueError:
                current["size"] = 0
        elif line.startswith("Attributes = "):
            current["directory"] = "D" in line[13:]
    if current and current.get("path"):
        entries.append(current)
    return [entry for entry in entries if not entry["directory"]]


def extract(seven_zip: str, archive: pathlib.Path, destination: pathlib.Path, member=None):
    destination.mkdir(parents=True, exist_ok=True)
    command = [seven_zip, "x", "-y", "-sccUTF-8", f"-o{destination}", str(archive)]
    if member is not None:
        command.append(member)
    result = subprocess.run(command, capture_output=True, text=True, encoding="utf-8", errors="replace")
    # Exit code 1 means "some entries had warnings", which happens with odd filenames.
    return result.returncode in (0, 1)


def hash_file(path: pathlib.Path):
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(block)
    return digest.hexdigest().upper()


DESCRIPTOR_SIGNATURE = b"\x5a\xa5\xf0\x0f"
NON_BIOS_MAGIC = (b"PK\x03\x04", b"MZ", b"\x1f\x8b", b"\x7fELF", b"Rar!", b"7z\xbc\xaf")


def has_valid_volume(data: bytes) -> bool:
    """A _FVH must belong to a plausibly sized UEFI volume with a valid header checksum."""
    index = data.find(b"_FVH")
    while index >= 0:
        start = index - 40
        if start >= 0 and start + 0x38 <= len(data):
            length = int.from_bytes(data[start + 0x20:start + 0x24], "little")
            header_length = int.from_bytes(data[start + 0x30:start + 0x32], "little")
            if (0 < length <= len(data) - start and 0 < header_length <= 0x100
                    and header_length % 2 == 0 and start + header_length <= len(data)):
                checksum = sum(int.from_bytes(data[start + i:start + i + 2], "little")
                               for i in range(0, header_length, 2)) & 0xFFFF
                if checksum == 0:
                    return True
        index = data.find(b"_FVH", index + 1)
    return False


def looks_like_bios(path: pathlib.Path) -> bool:
    """Keep only payloads that carry a valid UEFI volume or an Intel flash descriptor."""
    data = path.read_bytes()
    if len(data) < 64:
        return False
    if data[0x10:0x14] == DESCRIPTOR_SIGNATURE:
        return True
    if any(data.startswith(magic) for magic in NON_BIOS_MAGIC):
        return False
    return has_valid_volume(data)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--collection")
    parser.add_argument("--output", required=True)
    parser.add_argument("--clean", action="store_true", help="drop non-BIOS artifacts from an existing output")
    parser.add_argument("--unwrap-capsules", action="store_true",
        help="write the SPI image inside each UEFI capsule as a separate dataset entry")
    parser.add_argument("--seven-zip", default=r"C:\Program Files\7-Zip-Zstandard\7z.exe")
    parser.add_argument("--limit", type=int, default=0, help="stop after N records (0 = all)")
    parser.add_argument("--depth", type=int, default=3)
    parser.add_argument("--max-archive-mb", type=int, default=2048)
    args = parser.parse_args()

    output = pathlib.Path(args.output)
    if args.unwrap_capsules:
        manifest_path = output / MANIFEST
        if not manifest_path.exists():
            print(f"no manifest in {output}", file=sys.stderr)
            return 2
        with manifest_path.open(encoding="utf-8") as stream:
            reader = csv.DictReader(stream)
            fields = reader.fieldnames or FIELDS
            rows = list(reader)
        known = {row["sha256"] for row in rows}
        added = 0
        for row in list(rows):
            matches = list((output / "images").glob(row["sha256"] + "*")) if row.get("sha256") else []
            if not matches:
                continue
            data = matches[0].read_bytes()
            if len(data) < 0x1C or int.from_bytes(data[0x10:0x14], "little") < 0x1C:
                continue
            header = int.from_bytes(data[0x10:0x14], "little")
            image_size = int.from_bytes(data[0x18:0x1C], "little")
            if image_size != len(data) or header >= len(data):
                continue
            payload = data[header:]
            if len(payload) < 0x40 or (payload[0x10:0x14] != DESCRIPTOR_SIGNATURE and not has_valid_volume(payload)):
                continue
            sha = hashlib.sha256(payload).hexdigest().upper()
            if sha in known:
                continue
            known.add(sha)
            target = output / "images" / f"{sha}{matches[0].suffix}"
            target.write_bytes(payload)
            rows.append({**row, "sha256": sha, "size": str(len(payload)),
                "source_archive": row["source_archive"], "member": row["member"] + "!capsule"})
            added += 1
        with manifest_path.open("w", newline="", encoding="utf-8") as stream:
            writer = csv.DictWriter(stream, fieldnames=fields)
            writer.writeheader()
            writer.writerows(rows)
        print(f"capsules unwrapped: {added}, manifest rows: {len(rows)}")
        return 0
    if args.clean:
        manifest_path = output / MANIFEST
        if not manifest_path.exists():
            print(f"no manifest in {output}", file=sys.stderr)
            return 2
        with manifest_path.open(encoding="utf-8") as stream:
            reader = csv.DictReader(stream)
            fields = reader.fieldnames or FIELDS
            rows = list(reader)
        kept, removed = [], []
        images = output / "images"
        for row in rows:
            matches = list(images.glob(row["sha256"] + "*")) if row.get("sha256") else []
            if matches and not looks_like_bios(matches[0]):
                removed.append(matches[0].name)
                for path in matches:
                    path.chmod(0o666)  # archives can carry the read-only attribute
                    path.unlink()
            elif row.get("sha256") and not matches:
                removed.append(row["sha256"] + " (missing)")
            else:
                kept.append(row)
        with manifest_path.open("w", newline="", encoding="utf-8") as stream:
            writer = csv.DictWriter(stream, fieldnames=fields)
            writer.writeheader()
            writer.writerows(kept)
        print(f"kept {len(kept)}, removed {len(removed)} artifacts")
        for item in removed:
            print("  removed", item)
        return 0
    if not args.collection:
        parser.error("--collection is required unless --clean is used")
    collection = pathlib.Path(args.collection)
    images = output / "images"
    staging_root = output / "staging"
    images.mkdir(parents=True, exist_ok=True)
    staging_root.mkdir(parents=True, exist_ok=True)
    if not pathlib.Path(args.seven_zip).is_file():
        print(f"7-Zip not found: {args.seven_zip}", file=sys.stderr)
        return 2

    database = collection / "x99_bios_database.csv"
    records = [row for row in csv.DictReader(database.open(encoding="utf-8-sig", errors="replace"))
               if row.get("file_present") == "1"]

    manifest_path = output / MANIFEST
    state_path = output / STATE
    done, unique = set(), set()
    if manifest_path.exists():
        with manifest_path.open(encoding="utf-8") as stream:
            for row in csv.DictReader(stream):
                unique.add(row["sha256"])
    if state_path.exists():
        done = set(json.loads(state_path.read_text(encoding="utf-8")))
    new_file = not manifest_path.exists()

    processed = 0
    with manifest_path.open("a", newline="", encoding="utf-8") as manifest:
        writer = csv.DictWriter(manifest, fieldnames=FIELDS)
        if new_file:
            writer.writeheader()
        for record in records:
            if args.limit and processed >= args.limit:
                break
            record_id = record["record_id"]
            paths = [p for p in (record["file_paths"] or "").split(";") if p]
            pending = [p for p in paths if f"{record_id}|{p}" not in done]
            if not pending:
                continue
            processed += 1
            staging = staging_root / record_id
            shutil.rmtree(staging, ignore_errors=True)
            queue = []
            for relative in pending:
                source = collection / "BIOS" / relative
                if not source.is_file():
                    continue
                if source.suffix.lower() in ARCHIVE_EXTENSIONS:
                    queue.append((source, relative, 0))
                else:
                    target_dir = staging / "raw"
                    target_dir.mkdir(parents=True, exist_ok=True)
                    shutil.copy2(source, target_dir / source.name)
            while queue:
                archive, relative, depth = queue.pop(0)
                if archive.stat().st_size > args.max_archive_mb * 1024 * 1024:
                    continue
                destination = staging / f"d{depth}" / hashlib.sha256(str(archive).encode()).hexdigest()[:16]
                extract(args.seven_zip, archive, destination)
                for entry in list_entries(args.seven_zip, archive):
                    nested = pathlib.Path(entry["path"]).suffix.lower()
                    if (depth + 1 > args.depth or nested not in ARCHIVE_EXTENSIONS or
                            entry["size"] > args.max_archive_mb * 1024 * 1024):
                        continue
                    inner = staging / f"d{depth + 1}" / hashlib.sha256(
                        f"{archive}|{entry['path']}".encode()).hexdigest()[:16]
                    if extract(args.seven_zip, archive, inner, member=entry["path"]):
                        produced = [item for item in inner.rglob("*") if item.is_file()]
                        if len(produced) == 1:
                            queue.append((produced[0], f"{relative}!{entry['path']}", depth + 1))
            for item in staging.rglob("*"):
                if not item.is_file():
                    continue
                size = item.stat().st_size
                if size < MIN_BYTES or size > MAX_BYTES or item.suffix.lower() in SKIP_EXTENSIONS:
                    continue
                if not looks_like_bios(item):
                    continue
                sha = hash_file(item)
                if sha in unique:
                    continue
                unique.add(sha)
                target = images / f"{sha}{item.suffix.lower()}"
                shutil.move(str(item), target)
                writer.writerow({"sha256": sha, "size": size, "record_id": record_id,
                    "manufacturer": record["manufacturer"], "model": record["model"],
                    "source_archive": relative, "member": str(item.relative_to(staging))})
            manifest.flush()
            shutil.rmtree(staging, ignore_errors=True)
            done.update(f"{record_id}|{p}" for p in pending)
            state_path.write_text(json.dumps(sorted(done)), encoding="utf-8")
            print(f"{record_id} {record['manufacturer']} {record['model']}: {len(unique)} unique images", flush=True)
    print(f"unique images: {len(unique)}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
