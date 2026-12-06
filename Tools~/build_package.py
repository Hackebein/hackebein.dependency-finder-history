import argparse
import hashlib
import json
from pathlib import Path
from urllib.parse import urlsplit
import zipfile


def build(package, output, listing_url=None, archive_url=None, previous_listing=None):
    manifest = json.loads((package / "package.json").read_text(encoding="utf-8"))
    engine = package / "Tools~/win-x64/vrc-get.exe"
    expected_engine = "99cb2e23ab9903ca0d31f9bb6951b50fa855555f33d80679c5a656d6b52ec7ee"
    if hashlib.sha256(engine.read_bytes()).hexdigest() != expected_engine:
        raise ValueError("Unexpected vrc-get Windows x64 digest")
    files = [
        package / "package.json",
        package / "package.json.meta",
        package / "README.md",
        package / "README.md.meta",
        package / "Editor.meta",
        engine,
        package / "Tools~/win-x64/dependency-finder-install.exe",
        package / "Tools~/win-x64/vrc-get-LICENSE.txt",
    ]
    files.extend(path for path in (package / "Editor").rglob("*") if path.is_file())
    output.mkdir(parents=True, exist_ok=True)
    archive_path = output / f"{manifest['name']}-{manifest['version']}.zip"
    with zipfile.ZipFile(archive_path, "w", compression=zipfile.ZIP_DEFLATED) as archive:
        for file in sorted(files):
            entry = zipfile.ZipInfo(file.relative_to(package).as_posix(), (2020, 1, 1, 0, 0, 0))
            entry.compress_type = zipfile.ZIP_DEFLATED
            entry.external_attr = (0o755 if file.suffix == ".exe" else 0o644) << 16
            archive.writestr(entry, file.read_bytes())
    digest = hashlib.sha256(archive_path.read_bytes()).hexdigest()
    (output / (archive_path.name + ".sha256")).write_text(f"{digest}  {archive_path.name}\n", encoding="utf-8")
    if listing_url:
        write_listing(output / "index.json", manifest, digest, listing_url, archive_url, previous_listing)
    print(archive_path.name, digest)


def https_url(value):
    parsed = urlsplit(value)
    if parsed.scheme != "https" or not parsed.hostname or parsed.username or parsed.fragment:
        raise argparse.ArgumentTypeError("Expected an HTTPS URL without credentials or a fragment")
    return value


def write_listing(file, manifest, digest, listing_url, archive_url, previous_listing):
    package_id = manifest["name"]
    version = manifest["version"]
    versions = {}
    if previous_listing:
        previous = json.loads(previous_listing.read_text(encoding="utf-8"))
        if previous["id"] != package_id:
            raise ValueError("The previous VPM listing has a different ID")
        versions.update(previous["packages"][package_id]["versions"])
    release = dict(manifest, url=archive_url, zipSHA256=digest)
    if version in versions and versions[version] != release:
        raise ValueError("A VPM version is already listed with different metadata or archive bytes")
    versions[version] = release
    listing = {
        "name": manifest["displayName"],
        "id": package_id,
        "url": listing_url,
        "author": manifest["author"]["name"],
        "packages": {package_id: {"versions": versions}},
    }
    file.write_text(json.dumps(listing, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description="Build the Windows Dependency Finder VPM release")
    parser.add_argument("package", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--listing-url", type=https_url)
    parser.add_argument("--archive-url", type=https_url)
    parser.add_argument("--previous-listing", type=Path)
    args = parser.parse_args()
    if bool(args.listing_url) != bool(args.archive_url) or (args.previous_listing and not args.listing_url):
        parser.error("--listing-url and --archive-url are required together to generate a listing")
    build(args.package.resolve(), args.output.resolve(), args.listing_url, args.archive_url, args.previous_listing)
