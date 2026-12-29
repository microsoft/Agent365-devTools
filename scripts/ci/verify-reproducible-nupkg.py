# Copyright (c) Microsoft Corporation.
# Licensed under the MIT License.

"""Verify that two .nupkg archives have identical full-archive SHA-256 hashes and payloads."""

from __future__ import annotations

import hashlib
import sys
import zipfile

REQUIRED_ASSEMBLIES = (
    "tools/net10.0/any/Microsoft.Agents.A365.DevTools.Cli.dll",
    "tools/net10.0/any/Microsoft.Agents.A365.DevTools.MockToolingServer.dll",
)


def sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def sha256_file(path: str) -> str:
    digest = hashlib.sha256()
    with open(path, "rb") as handle:
        for chunk in iter(lambda: handle.read(65536), b""):
            digest.update(chunk)
    return digest.hexdigest()


def print_entry_diagnostics(
    zip_a: zipfile.ZipFile,
    zip_b: zipfile.ZipFile,
    pkg_a: str,
    pkg_b: str,
) -> None:
    entries_a = sorted(zip_a.namelist())
    entries_b = sorted(zip_b.namelist())
    if entries_a != entries_b:
        only_a = sorted(set(entries_a) - set(entries_b))
        only_b = sorted(set(entries_b) - set(entries_a))
        print("  Package entry lists differ:")
        if only_a:
            print(f"    Only in {pkg_a}: {only_a}")
        if only_b:
            print(f"    Only in {pkg_b}: {only_b}")
        return

    payload_diffs = 0
    metadata_diffs = 0
    for name in entries_a:
        info_a = zip_a.getinfo(name)
        info_b = zip_b.getinfo(name)
        hash_a = sha256_bytes(zip_a.read(name))
        hash_b = sha256_bytes(zip_b.read(name))
        if hash_a != hash_b:
            payload_diffs += 1
            print(f"  Payload diff {name}: build1={hash_a} build2={hash_b}")
        elif (info_a.date_time, info_a.compress_type, info_a.external_attr, info_a.extra) != (
            info_b.date_time,
            info_b.compress_type,
            info_b.external_attr,
            info_b.extra,
        ):
            metadata_diffs += 1
            print(
                f"  ZIP metadata diff {name}: "
                f"build1=({info_a.date_time}, attr={info_a.external_attr}) "
                f"build2=({info_b.date_time}, attr={info_b.external_attr})"
            )

    if payload_diffs == 0 and metadata_diffs == 0:
        print(
            "  Entry payloads and metadata match; "
            "difference is in ZIP entry order or container bytes."
        )


def verify_packages(package_a: str, package_b: str) -> int:
    archive_hash_a = sha256_file(package_a)
    archive_hash_b = sha256_file(package_b)

    with zipfile.ZipFile(package_a, "r") as zip_a, zipfile.ZipFile(package_b, "r") as zip_b:
        entries_a = sorted(zip_a.namelist())
        missing_required = [path for path in REQUIRED_ASSEMBLIES if path not in entries_a]
        if missing_required:
            print(f"Error: Expected compiled assemblies missing from package: {missing_required}")
            return 1

        if archive_hash_a != archive_hash_b:
            print("Error: Full .nupkg SHA-256 mismatch between builds:")
            print(f"  build1={archive_hash_a} ({package_a})")
            print(f"  build2={archive_hash_b} ({package_b})")
            print_entry_diagnostics(zip_a, zip_b, package_a, package_b)
            return 1

        print(
            "[OK] Reproducible build verified: "
            f"full .nupkg SHA-256 and all {len(entries_a)} entries match."
        )
        print(f"  SHA-256 .nupkg: {archive_hash_a}")
        for name in REQUIRED_ASSEMBLIES:
            print(f"  SHA-256 {name}: {sha256_bytes(zip_a.read(name))}")
        return 0


def main(argv: list[str]) -> int:
    if len(argv) != 3:
        print(f"Usage: {argv[0]} <package-a.nupkg> <package-b.nupkg>")
        return 2
    return verify_packages(argv[1], argv[2])


if __name__ == "__main__":
    raise SystemExit(main(sys.argv))
