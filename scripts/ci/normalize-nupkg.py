# Copyright (c) Microsoft Corporation.
# Licensed under the MIT License.

"""Canonicalize a .nupkg ZIP archive to produce bit-for-bit reproducible package hashes."""

from __future__ import annotations

import datetime
import hashlib
import os
import re
import sys
import zipfile

CANONICAL_PSMDCP = "package/services/metadata/core-properties/nuget.psmdcp"
PSMDCP_PATTERN = re.compile(r"^package/services/metadata/core-properties/[^/]+\.psmdcp$")
ZIP_MIN_EPOCH = int(datetime.datetime(1980, 1, 1, tzinfo=datetime.timezone.utc).timestamp())


def nuget_relationship_id(target_path: str) -> str:
    digest = hashlib.sha512(target_path.encode("utf-8")).hexdigest()[:16].upper()
    return f"R{digest}"


def to_zip_datetime(epoch_seconds: int) -> tuple[int, int, int, int, int, int]:
    clamped = max(epoch_seconds, ZIP_MIN_EPOCH)
    dt = datetime.datetime.fromtimestamp(clamped, tz=datetime.timezone.utc)
    return (dt.year, dt.month, dt.day, dt.hour, dt.minute, dt.second)


def normalize_nupkg(package_path: str, epoch_seconds: int) -> str:
    zip_dt = to_zip_datetime(epoch_seconds)
    entries: dict[str, bytes] = {}
    original_psmdcp: str | None = None

    with zipfile.ZipFile(package_path, "r") as src:
        for info in src.infolist():
            normalized_name = info.filename.replace("\\", "/")
            if normalized_name.startswith("./"):
                normalized_name = normalized_name[2:]
            if normalized_name.lstrip("/").lower() == ".signature.p7s":
                raise ValueError(
                    f"Refusing to normalize already-signed package '{package_path}' "
                    "(found .signature.p7s); normalize unsigned packages before signing."
                )
        for info in src.infolist():
            data = src.read(info.filename)
            name = info.filename
            if PSMDCP_PATTERN.match(name):
                original_psmdcp = name
                name = CANONICAL_PSMDCP
            entries[name] = data

    # On .NET 10, NuGet emits a random GUID .psmdcp filename and SHA-512 Id in _rels/.rels.
    if original_psmdcp and original_psmdcp != CANONICAL_PSMDCP and "_rels/.rels" in entries:
        rels_text = entries["_rels/.rels"].decode("utf-8")
        old_target = f"/{original_psmdcp}"
        new_target = f"/{CANONICAL_PSMDCP}"
        rels_text = rels_text.replace(f'Target="{old_target}"', f'Target="{new_target}"')
        old_id = nuget_relationship_id(old_target)
        new_id = nuget_relationship_id(new_target)
        rels_text = re.sub(
            rf'Id="{re.escape(old_id)}"',
            f'Id="{new_id}"',
            rels_text,
            flags=re.IGNORECASE,
        )
        entries["_rels/.rels"] = rels_text.encode("utf-8")

    tmp_path = f"{package_path}.normalized"
    try:
        with zipfile.ZipFile(
            tmp_path,
            mode="w",
            compression=zipfile.ZIP_DEFLATED,
            compresslevel=6,
        ) as dst:
            for name in sorted(entries):
                info = zipfile.ZipInfo(filename=name, date_time=zip_dt)
                info.compress_type = zipfile.ZIP_DEFLATED
                info.create_system = 3
                info.external_attr = 0o644 << 16
                info.extra = b""
                info.comment = b""
                dst.writestr(
                    info,
                    entries[name],
                    compress_type=zipfile.ZIP_DEFLATED,
                    compresslevel=6,
                )
        os.replace(tmp_path, package_path)
    finally:
        if os.path.exists(tmp_path):
            os.remove(tmp_path)

    with open(package_path, "rb") as handle:
        return hashlib.sha256(handle.read()).hexdigest()


def main(argv: list[str]) -> int:
    if len(argv) != 3:
        print(f"Usage: {argv[0]} <package.nupkg> <unix-epoch-seconds>")
        return 2
    try:
        digest = normalize_nupkg(argv[1], int(argv[2]))
    except ValueError as exc:
        print(f"Error: {exc}")
        return 1
    print(f"[OK] Normalized {argv[1]} (SHA-256: {digest})")
    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv))
