"""Stage unsigned Tauri bundles or check a signed GitHub updater manifest offline."""

import argparse
import base64
import binascii
import hashlib
import json
import plistlib
import re
import shutil
import subprocess
import tarfile
import tempfile
from datetime import datetime
from pathlib import Path, PurePosixPath


NUMBER = r"(?:0|[1-9][0-9]*)"
TAG = re.compile(rf"v({NUMBER}\.{NUMBER}\.{NUMBER})(-preview\.[1-9][0-9]*)?")
DOWNLOAD = "https://github.com/f-e-n-g-0531/DevWorkbench/releases/download"
TARGETS = {
    "windows-x86_64": ("x86_64-pc-windows-msvc", ("nsis", "msi")),
    "darwin-x86_64": ("x86_64-apple-darwin", ("dmg", "app")),
    "darwin-aarch64": ("aarch64-apple-darwin", ("dmg", "app")),
    "linux-x86_64": ("x86_64-unknown-linux-gnu", ("appimage", "deb")),
    "linux-aarch64": ("aarch64-unknown-linux-gnu", ("appimage", "deb")),
}
BUNDLES = {
    "nsis": ("nsis", "*.exe", "-nsis.exe"),
    "msi": ("msi", "*.msi", ".msi"),
    "dmg": ("dmg", "*.dmg", ".dmg"),
    "app": ("macos", "*.app", ".app.tar.gz"),
    "appimage": ("appimage", "*.AppImage", ".AppImage"),
    "deb": ("deb", "*.deb", ".deb"),
}
UPDATE_FORMATS = {"nsis", "msi", "app", "appimage"}
LICENSES = {"LICENSE", "THIRD-PARTY-NOTICES.md"}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def release_fields(tag):
    match = TAG.fullmatch(tag)
    require(match, "expected vX.Y.Z or vX.Y.Z-preview.N (N >= 1)")
    return tag[1:], "preview.json" if match[2] else "latest.json"


def checked_version(args):
    version, manifest = release_fields(args.tag)
    require(args.version == version, f"tag {args.tag} does not match app version {args.version}")
    return version, manifest


def build_config(args):
    version, _ = checked_version(args)
    numeric_version = version.split("-", 1)[0]
    json_write(args.output, {
        "version": version,
        "bundle": {
            "createUpdaterArtifacts": False,
            "windows": {"allowDowngrades": False, "wix": {"version": numeric_version}},
            "macOS": {"bundleVersion": numeric_version},
        },
    })


def assets(tag, selected=None):
    for platform, (_, formats) in TARGETS.items():
        if selected is None or selected == platform:
            for kind in formats:
                name = f"DevWorkbench-{tag}-{platform}{BUNDLES[kind][2]}"
                yield platform, kind, name


def json_write(path, value):
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def unique_fields(pairs):
    fields = dict(pairs)
    require(len(fields) == len(pairs), "duplicate JSON field")
    return fields


def file_path(folder, name):
    path = folder / name
    require(path.is_file() and not path.is_symlink(), f"missing or indirect file: {path}")
    return path


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def archive_app(path, platform):
    with tarfile.open(path, "r:gz") as archive:
        members = {}
        for member in archive:
            name = PurePosixPath(member.name)
            require(name.parts and name.parts[0].endswith(".app") and ".." not in name.parts
                    and "\\" not in member.name, f"invalid app archive path: {member.name}")
            require(name not in members and (member.isfile() or member.isdir() or member.issym()),
                    f"duplicate or unsupported app archive entry: {member.name}")
            if member.issym():
                link = PurePosixPath(member.linkname)
                depth = len(name.parts) - 1
                require(not link.is_absolute() and "\\" not in member.linkname,
                        f"invalid app archive link: {member.name}")
                for part in link.parts:
                    depth += -1 if part == ".." else 1
                    require(depth >= 1, f"escaping app archive link: {member.name}")
            members[name] = member
        roots = {entry.parts[0] for entry in members}
        require(len(roots) == 1, "archive must contain one macOS app")
        contents = PurePosixPath(roots.pop(), "Contents")
        info = members.get(contents / "Info.plist")
        require(info and info.isfile() and info.size <= 1024 * 1024, "missing or invalid app Info.plist")
        executable = plistlib.load(archive.extractfile(info)).get("CFBundleExecutable")
        require(isinstance(executable, str) and re.fullmatch(r"[A-Za-z0-9_. -]+", executable)
                and executable not in {".", ".."}, "invalid CFBundleExecutable")
        binary = members.get(contents / "MacOS" / executable)
        require(binary and binary.isfile(), "missing app executable")
        with archive.extractfile(binary) as stream:
            header = stream.read(8)
        cpu = 0x0100000C if platform.endswith("aarch64") else 0x01000007
        require(header == b"\xcf\xfa\xed\xfe" + cpu.to_bytes(4, "little"),
                f"unexpected Mach-O architecture: {platform}")
        resources = contents / "Resources"
        require(all((resources / name) in members and members[resources / name].isfile()
                    for name in LICENSES) and any(
                        entry.parent == resources / "licenses" and member.isfile()
                        for entry, member in members.items()), "missing macOS license resources")


def check_bundle(path, platform, kind):
    if kind == "app":
        archive_app(path, platform)
        return
    with path.open("rb") as stream:
        header = stream.read(64)
        if kind == "nsis":
            require(len(header) == 64 and header.startswith(b"MZ"), f"invalid PE: {path.name}")
            offset = int.from_bytes(header[60:64], "little")
            stream.seek(offset)
            stub = stream.read(6)
            # The NSIS launcher can be x86 even when its installed application is x64.
            require(stub in {b"PE\0\0\x4c\x01", b"PE\0\0\x64\x86"}, f"invalid NSIS PE: {path.name}")
        elif kind == "msi":
            require(header.startswith(bytes.fromhex("D0CF11E0A1B11AE1")), f"invalid MSI container: {path.name}")
        elif kind == "dmg":
            require(path.stat().st_size > 512, f"invalid DMG size: {path.name}")
            stream.seek(-512, 2)
            require(stream.read(4) == b"koly", f"invalid DMG trailer: {path.name}")
        elif kind == "appimage":
            machine = 183 if platform.endswith("aarch64") else 62
            require(header.startswith(b"\x7fELF\x02\x01\x01") and header[8:11] == b"AI\x02"
                    and int.from_bytes(header[18:20], "little") == machine,
                    f"invalid AppImage or unexpected ELF architecture: {path.name}")
        elif kind == "deb":
            require(header.startswith(b"!<arch>\ndebian-binary"), f"invalid deb container: {path.name}")


def tool_output(*args):
    return subprocess.check_output(args, text=True, encoding="utf-8", errors="replace")


def inspect_native(path, platform, kind):
    if kind == "nsis":
        listing = tool_output("7z", "l", "-slt", "-sccUTF-8", str(path))
        require("Type = Nsis" in listing, f"7-Zip did not recognize the NSIS archive: {path.name}")
    elif kind == "msi":
        inspector = Path(__file__).with_name("Inspect-Msi.ps1")
        listing = tool_output("pwsh", "-NoProfile", "-File", str(inspector), str(path))
    elif kind == "dmg":
        tool_output("hdiutil", "verify", str(path))
        return
    elif kind == "deb":
        expected = "arm64" if platform.endswith("aarch64") else "amd64"
        require(tool_output("dpkg-deb", "-f", str(path), "Architecture").strip() == expected,
                f"unexpected deb architecture: {path.name}")
        listing = tool_output("dpkg-deb", "-c", str(path))
    else:
        return
    for name in LICENSES:
        require(re.search(rf"(?:^|[\\/ ]){re.escape(name)}\s*$", listing, re.MULTILINE),
                f"missing {name} in {path.name}")


def stage(args):
    version, manifest = checked_version(args)
    sources = []
    for platform, kind, name in assets(args.tag, args.platform):
        directory, pattern, _ = BUNDLES[kind]
        matches = list((args.bundles / directory).glob(pattern))
        require(len(matches) == 1 and not matches[0].is_symlink(),
                f"expected one bundle matching {directory}/{pattern}, found {len(matches)}")
        sources.append((platform, kind, name, matches[0]))
    args.output.mkdir()
    try:
        inventory = {}
        for platform, kind, name, source in sources:
            destination = args.output / name
            if kind == "app":
                require(source.is_dir(), f"missing app bundle: {source}")
                with tarfile.open(destination, "w:gz") as archive:
                    archive.add(source, arcname=source.name)
            else:
                require(source.is_file(), f"missing package: {source}")
                shutil.copyfile(source, destination)
            check_bundle(destination, platform, kind)
            if args.inspect_native:
                inspect_native(destination, platform, kind)
            inventory[name] = {"format": kind, "sha256": digest(destination)}
        json_write(args.output / "candidate.json", {
            "status": "unsigned", "tag": args.tag, "version": version,
            "platform": args.platform, "target": TARGETS[args.platform][0],
            "updater_manifest": manifest, "assets": inventory,
        })
        write_hashes(args.output / "SHA256SUMS.txt", {name: item["sha256"] for name, item in inventory.items()})
    except BaseException:
        shutil.rmtree(args.output)
        raise


def hash_list(hashes):
    return "".join(f"{value}  {name}\n" for name, value in sorted(hashes.items()))


def write_hashes(path, hashes):
    path.write_text(hash_list(hashes), encoding="ascii", newline="\n")


def update_entries(tag):
    for platform, kind, name in assets(tag):
        if kind in UPDATE_FORMATS:
            yield f"{platform}-{kind}", f"{DOWNLOAD}/{tag}/{name}", name


def decode_text(value):
    require(isinstance(value, str) and len(value) <= 4096, "missing or invalid Tauri signature/key text")
    try:
        return base64.b64decode(value, validate=True).decode("ascii")
    except (ValueError, binascii.Error) as error:
        raise ValueError("invalid base64 Tauri signature/key text") from error


def verify_signature(path, signature, key, version, scratch):
    decoded_signature = decode_text(signature)
    lines = decoded_signature.splitlines()
    require(len(lines) == 4 and lines[0].startswith("untrusted comment: ")
            and lines[2].startswith("trusted comment: "), f"missing or invalid .sig: {path.name}")
    sig = scratch / "asset.minisig"
    sig.write_text(decoded_signature, encoding="ascii", newline="\n")
    subprocess.run(["minisign", "-V", "-q", "-m", str(path), "-p", str(key), "-x", str(sig)], check=True)
    versions = [field[8:] for field in lines[2].removeprefix("trusted comment: ").split("\t")
                if field.startswith("version:")]
    require(versions == [version], f"signed version does not match {version}: {path.name}")


def validate_update(args, manifest):
    version, _ = release_fields(args.tag)
    expected = list(update_entries(args.tag))
    require(isinstance(manifest, dict) and set(manifest) == {"version", "pub_date", "notes", "platforms"}
            and manifest["version"] == version and isinstance(manifest["notes"], str),
            "invalid manifest fields or version")
    date = manifest["pub_date"]
    require(isinstance(date, str) and re.fullmatch(r"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ", date),
            "expected UTC pub_date: YYYY-MM-DDTHH:MM:SSZ")
    datetime.fromisoformat(date)
    platforms = manifest["platforms"]
    require(isinstance(platforms, dict) and set(platforms) == {key for key, _, _ in expected},
            "manifest platform keys do not match the supported update packages")
    for key, url, _ in expected:
        entry = platforms[key]
        require(isinstance(entry, dict) and set(entry) == {"url", "signature"} and entry["url"] == url,
                f"unexpected asset URL or fields: {key}")
        require(isinstance(entry["signature"], str) and entry["signature"], f"missing signature: {key}")
    require(args.public_key.is_file(), "trusted updater public key is required")
    public_key = decode_text(args.public_key.read_text(encoding="ascii").strip())
    key_lines = public_key.splitlines()
    require(len(key_lines) == 2 and key_lines[0].startswith("untrusted comment: "), "invalid updater public key")
    with tempfile.TemporaryDirectory(prefix="devworkbench-updater-") as work:
        scratch = Path(work)
        key_file = scratch / "trusted.pub"
        key_file.write_text(public_key, encoding="ascii", newline="\n")
        for key, _, name in expected:
            verify_signature(file_path(args.assets, name), platforms[key]["signature"], key_file, version, scratch)
    hashes = {}
    for platform, kind, name in assets(args.tag):
        path = file_path(args.assets, name)
        check_bundle(path, platform, kind)
        hashes[name] = digest(path)
    return hashes


def emit_update(args):
    version, manifest_name = release_fields(args.tag)
    manifest = {"version": version, "pub_date": args.pub_date, "notes": args.notes, "platforms": {}}
    for key, url, name in update_entries(args.tag):
        signature = file_path(args.assets, f"{name}.sig").read_text(encoding="ascii").strip()
        manifest["platforms"][key] = {"url": url, "signature": signature}
    hashes = validate_update(args, manifest)
    args.output.mkdir()
    try:
        json_write(args.output / manifest_name, manifest)
        hashes[manifest_name] = digest(args.output / manifest_name)
        write_hashes(args.output / "SHA256SUMS.txt", hashes)
    except BaseException:
        shutil.rmtree(args.output)
        raise


def verify_update(args):
    _, manifest_name = release_fields(args.tag)
    path = file_path(args.assets, manifest_name)
    manifest = json.loads(path.read_text(encoding="utf-8"), object_pairs_hook=unique_fields)
    hashes = validate_update(args, manifest)
    hashes[manifest_name] = digest(path)
    require(file_path(args.assets, "SHA256SUMS.txt").read_text(encoding="ascii") == hash_list(hashes),
            "SHA256SUMS.txt differs from the local release files")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(required=True)
    configuration = commands.add_parser("build-config", help="write an unsigned Tauri configuration override")
    configuration.set_defaults(run=build_config)
    staging = commands.add_parser("stage", help="copy and inspect unsigned installer candidates")
    staging.set_defaults(run=stage)
    for cli in (configuration, staging):
        cli.add_argument("--tag", required=True)
        cli.add_argument("--version", required=True)
        cli.add_argument("--output", required=True, type=Path)
    staging.add_argument("--platform", required=True, choices=TARGETS)
    staging.add_argument("--bundles", required=True, type=Path)
    staging.add_argument("--inspect-native", action="store_true")
    for command, handler in (("emit-update", emit_update), ("verify-update", verify_update)):
        cli = commands.add_parser(command, help=f"{command} using only local assets and an explicit trusted key")
        cli.set_defaults(run=handler)
        cli.add_argument("--tag", required=True)
        cli.add_argument("--assets", required=True, type=Path)
        cli.add_argument("--public-key", required=True, type=Path)
        if handler == emit_update:
            cli.add_argument("--output", required=True, type=Path)
            cli.add_argument("--pub-date", required=True)
            cli.add_argument("--notes", default="")
    args = parser.parse_args()
    for attribute in ("bundles", "output", "assets", "public_key"):
        if hasattr(args, attribute):
            setattr(args, attribute, getattr(args, attribute).absolute())
    try:
        args.run(args)
    except (ValueError, OSError, tarfile.TarError, EOFError, plistlib.InvalidFileException,
            subprocess.CalledProcessError) as error:
        parser.exit(1, f"{args.run.__name__}: {error}\n")
    print(f"{args.run.__name__}: {args.tag} OK")


if __name__ == "__main__":
    main()
