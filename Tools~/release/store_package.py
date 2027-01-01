#!/usr/bin/env python3
"""Build the Asset Store copy of the package from a tag or commit (#101).

    python3 'Tools~/release/store_package.py' v1.1.1 --out <directory>

writes <directory>/TurboHTTP-v1.1.1-asset-store.zip and prints its path. Unzip it into the root of a
Unity project to get Assets/TurboHTTP. Used by .github/workflows/release.yml and by the release
checklist (Development~/docs/release-checklist.md). Nothing is uploaded here.

The copy is read from the commit's git objects, so the working tree has no say in it:

* kept: KEPT_TOP; left out: LEFT_OUT_TOP, dot files and folders, and the agent and contributor files.
  A top-level entry in neither list fails the build.
* `Samples~` and `Documentation~` lose their `~` (the store uploader does not export such folders);
  their .meta files are generated, with GUIDs derived from the path alone.
* Markdown links to left-out files point at GitHub at the tag (at the full commit id for a commit).
* The zip is stored uncompressed, in name order, with fixed times and modes, so two builds of one
  commit are byte-identical.

Before writing, the build checks its own result: no dangling link, no path over MAX_PATH, a .meta for
every asset, nothing internal inside. Any failure exits 1 and writes no zip.
"""
import argparse
import hashlib
import io
import json
import os
import posixpath
import re
import subprocess
import sys
import urllib.parse
import uuid
import zipfile

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
sys.path.insert(0, os.path.join(ROOT, "Tools~", "ci"))
import gen_meta  # noqa: E402
import unitask_pin  # noqa: E402

REPO_URL = "https://github.com/fatal10110/turboHTTP"
PREFIX = "Assets/TurboHTTP"
# The store's limit on a path inside the project (#101, store check of 2026-12-13).
MAX_PATH = 150

# Each name also covers its top-level .meta.
KEPT_TOP = ("Runtime", "Editor", "Plugins", "Samples~", "Documentation~", "package.json", "README.md",
            "CHANGELOG.md", "LICENSE.md", "Third-Party Notices.md")
LEFT_OUT_TOP = ("Tests", "Development~", "Tools~")
# Left out wherever they are, with their .meta.
AGENT_FILES = ("AGENTS.md", "CLAUDE.md", "CONTRIBUTING.md")
RENAMED = {"Samples~": "Samples", "Documentation~": "Documentation"}
# TurboHttpLinkerProcessor.FindPackageRoot needs package.json next to Runtime/.
REQUIRED = ("package.json", "README.md", "LICENSE.md", "Third-Party Notices.md")

ASMDEF_META = ("fileFormatVersion: 2\nguid: {guid}\nAssemblyDefinitionImporter:\n  externalObjects: {{}}\n"
               "  userData: \n  assetBundleName: \n  assetBundleVariant: \n")
META_TEMPLATES = {".cs": gen_meta.MONO, ".asmdef": ASMDEF_META, ".md": gen_meta.TEXT, ".json": gen_meta.TEXT,
                  ".txt": gen_meta.TEXT}

# The targets of inline links and images, of reference definitions, and of HTML href/src attributes.
LINK_RES = (re.compile(r"\]\(\s*(<[^<>]*>|[^()\s]+(?:\([^()\s]*\)[^()\s]*)*)"),
            re.compile(r"^ {0,3}\[(?!\^)[^\]]+\]:\s+(<[^<>]*>|\S+)"),
            re.compile(r"""\b(?:href|src)\s*=\s*["']([^"'<>]*)["']"""))
FENCE_RE = re.compile(r"^[\s>]*(`{3,}|~{3,})(.*)$")
CODE_SPAN_RE = re.compile(r"(?<!`)(`+)(?!`).*?(?<!`)\1(?!`)")
SCHEME_RE = re.compile(r"^(?:[A-Za-z][A-Za-z0-9+.-]*:|//)")


class StoreError(Exception):
    pass


def git(root, *args, data=None):
    proc = subprocess.run(["git"] + list(args), cwd=root, env=unitask_pin.clean_git_env(), input=data,
                          capture_output=True)
    if proc.returncode != 0:
        raise StoreError(f"git {' '.join(args)}: {proc.stderr.decode(errors='replace').strip()}")
    return proc.stdout


def resolve(root, ref):
    """(commit id, the ref GitHub links use): the tag name for a tag, else the full commit id."""
    if not ref or ref.startswith("-"):
        raise StoreError(f"{ref!r} is not a tag or commit")
    tag = ref[len("refs/tags/"):] if ref.startswith("refs/tags/") else ref
    try:
        # An exact ref lookup: rev-parse alone also takes `v1.2.3~1` or `v1.2.3^0`, which GitHub has no page for.
        git(root, "show-ref", "--verify", "--quiet", f"refs/tags/{tag}")
        ref, link_ref = f"refs/tags/{tag}", tag
    except StoreError:
        link_ref = None
    try:
        commit = git(root, "rev-parse", "--verify", "--quiet", f"{ref}^{{commit}}").decode().strip()
    except StoreError:
        raise StoreError(f"{ref!r} is not a tag or commit of {root}") from None
    return commit, link_ref or commit


def read_tree(root, commit):
    """{path: (mode, object id)} of every file of the commit."""
    tree = {}
    for record in git(root, "ls-tree", "-r", "-z", "--full-tree", commit).split(b"\0"):
        if record:
            info, path = record.split(b"\t", 1)
            mode, _, oid = info.split()
            tree[path.decode()] = (mode.decode(), oid.decode())
    return tree


def read_blobs(root, oids):
    """The contents of the objects, in order."""
    out = io.BytesIO(git(root, "cat-file", "--batch", data="".join(o + "\n" for o in oids).encode()))
    blobs = []
    for oid in oids:
        header = out.readline().split()
        if len(header) != 3 or header[1] != b"blob":
            raise StoreError(f"cannot read object {oid}")
        blobs.append(out.read(int(header[2])))
        out.read(1)
    return blobs


def without_meta(name):
    return name[:-len(".meta")] if name.endswith(".meta") else name


def is_kept(path):
    parts = path.split("/")
    if any(p.startswith(".") for p in parts) or without_meta(parts[-1]) in AGENT_FILES:
        return False
    top = without_meta(parts[0])
    if top in LEFT_OUT_TOP:
        return False
    if top in KEPT_TOP:
        return True
    raise StoreError(f"{path}: top-level entry {top!r} is neither kept nor left out; add it to KEPT_TOP or "
                     "LEFT_OUT_TOP in Tools~/release/store_package.py")


def store_path(path):
    """The entry name of a kept repository path."""
    top, sep, rest = path.partition("/")
    return f"{PREFIX}/{RENAMED.get(top, top)}{sep}{rest}"


def parents(path, stop=""):
    """The folders of a path below `stop`, nearest first."""
    while True:
        path = posixpath.dirname(path)
        if not path or path == stop:
            return
        yield path


def link_targets(text):
    """(start, end, target) of every link target outside fenced code blocks and code spans."""
    fence = None
    offset = 0
    for line in text.splitlines(keepends=True):
        m = FENCE_RE.match(line.rstrip("\r\n"))
        if fence:
            if m and m.group(1).startswith(fence) and not m.group(2).strip():
                fence = None
        elif m and not (m.group(1)[0] == "`" and "`" in m.group(2)):
            fence = m.group(1)
        else:
            masked = CODE_SPAN_RE.sub(lambda c: "x" * len(c.group(0)), line.rstrip("\r\n"))
            for pattern in LINK_RES:
                for link in pattern.finditer(masked):
                    start, end = link.span(1)
                    yield offset + start, offset + end, line[start:end]
        offset += len(line)


def split_target(target):
    """(decoded path, "?query#fragment") of a relative link, or None for an external or same-page one."""
    if target.startswith("<") and target.endswith(">"):
        target = target[1:-1]
    if not target or target[0] in "#?" or SCHEME_RE.match(target):
        return None
    cut = min((i for i in (target.find("#"), target.find("?")) if i >= 0), default=len(target))
    return urllib.parse.unquote(target[:cut]), target[cut:]


def rewrite_links(text, source, files, dirs, link_ref):
    """`text` of the kept markdown file `source` with its relative links valid in the store copy."""
    kept_dirs = {d for f in files if is_kept(f) for d in parents(f)}
    out, done = [], 0
    for start, end, target in sorted(link_targets(text)):
        split = split_target(target)
        if split is None or start < done:
            continue
        path, suffix = split
        base = "" if path.startswith("/") else posixpath.dirname(source)
        resolved = posixpath.normpath(posixpath.join(base, path.lstrip("/")))
        is_dir = resolved == "." or resolved in dirs
        if resolved == ".." or resolved.startswith("../") or not (is_dir or resolved in files):
            raise StoreError(f"{source}: dangling link {target!r}")
        slash = "/" if path.endswith("/") else ""
        if resolved == "." or resolved in kept_dirs or (resolved in files and is_kept(resolved)):
            here = posixpath.dirname(store_path(source))
            there = PREFIX if resolved == "." else store_path(resolved)
            moved = posixpath.relpath(there, here)
            if not path.startswith("/") and moved == posixpath.normpath(path):
                continue
            new = urllib.parse.quote(moved + slash) + suffix
        else:
            kind = "tree" if is_dir else "blob"
            new = f"{REPO_URL}/{kind}/{urllib.parse.quote(link_ref)}/{urllib.parse.quote(resolved)}{suffix}"
        out += [text[done:start], new]
        done = end
    return "".join(out) + text[done:]


def meta_for(name, is_folder):
    """A generated .meta whose GUID depends on the entry name only."""
    template = gen_meta.FOLDER if is_folder else META_TEMPLATES.get(posixpath.splitext(name)[1])
    if template is None:
        raise StoreError(f"{name}: no .meta template for this file type; add one to META_TEMPLATES")
    return template.format(guid=uuid.uuid5(uuid.NAMESPACE_URL, f"{REPO_URL}#asset-store/{name}").hex).encode()


def build_entries(root, ref):
    """{entry name: bytes} of the store copy of `ref`, not yet checked."""
    commit, link_ref = resolve(root, ref)
    tree = read_tree(root, commit)
    dirs = {d for f in tree for d in parents(f)}
    kept = sorted(f for f in tree if is_kept(f))
    for path in kept:
        if tree[path][0] not in ("100644", "100755"):
            raise StoreError(f"{path}: a symlink or submodule cannot go into the store copy")
    entries = {}
    for path, data in zip(kept, read_blobs(root, [tree[p][1] for p in kept])):
        if path.endswith(".md"):
            data = rewrite_links(data.decode("utf-8"), path, tree, dirs, link_ref).encode("utf-8")
        elif path == "package.json":
            data = data.replace(b'"Samples~/', b'"Samples/')
        entries[store_path(path)] = data

    # Unity ignores `~` folders, so the repository has no .meta for what is inside them.
    renamed = tuple(f"{PREFIX}/{new}/" for new in RENAMED.values())
    wanted = {PREFIX: True}
    for name in list(entries):
        if name.startswith(renamed) and not name.endswith(".meta"):
            wanted[name] = False
            wanted.update((folder, True) for folder in parents(name, stop=PREFIX))
    for name, is_folder in wanted.items():
        if name + ".meta" not in entries:
            entries[name + ".meta"] = meta_for(name, is_folder)
    return entries


def check(entries):
    """The problems of a store copy; an empty list when it can be shipped."""
    errors = [f"missing {PREFIX}/{name}" for name in REQUIRED if f"{PREFIX}/{name}" not in entries]
    if not any(name.startswith(f"{PREFIX}/Runtime/") for name in entries):
        errors.append(f"missing {PREFIX}/Runtime/")
    assets, metas = set(), {}
    for name in sorted(entries):
        if len(name) > MAX_PATH:
            errors.append(f"path of {len(name)} characters (limit {MAX_PATH}): {name}")
        parts = name.split("/")
        if not name.startswith((PREFIX + "/", PREFIX + ".meta")):
            errors.append(f"outside {PREFIX}: {name}")
        if any(p.startswith(".") or without_meta(p).endswith("~") or without_meta(p) in AGENT_FILES
               or without_meta(p) == "Tests" for p in parts):
            errors.append(f"internal file: {name}")
        if name.endswith(".meta"):
            metas[name[:-len(".meta")]] = entries[name]
        else:
            assets.add(name)
            assets.update(parents(name, stop="Assets"))
    errors += [f"missing {a}.meta" for a in sorted(assets - metas.keys())]
    guids = {}
    for asset, data in sorted(metas.items()):
        if asset not in assets:
            errors.append(f"orphan {asset}.meta")
        m = re.search(rb"^guid: ([0-9a-f]{32})\r?$", data, re.M)
        if not m:
            errors.append(f"no guid in {asset}.meta")
        elif m.group(1) in guids:
            errors.append(f"duplicate guid in {asset}.meta and {guids[m.group(1)]}.meta")
        else:
            guids[m.group(1)] = asset

    present = entries.keys() | assets
    for name, data in sorted(entries.items()):
        if not name.endswith(".md"):
            continue
        for _, _, target in link_targets(data.decode("utf-8")):
            split = split_target(target)
            if split is None:
                continue
            resolved = posixpath.normpath(posixpath.join(posixpath.dirname(name), split[0]))
            if split[0].startswith("/") or resolved not in present:
                errors.append(f"{name}: dangling link {target!r}")
    manifest = entries.get(f"{PREFIX}/package.json")
    if manifest is not None:
        for sample in json.loads(manifest).get("samples", []):
            if f"{PREFIX}/{sample['path']}" not in assets:
                errors.append(f"package.json: sample path {sample['path']!r} is not in the copy")
    return errors


def zip_bytes(entries):
    buffer = io.BytesIO()
    # Stored, not deflated: the bytes would otherwise depend on the machine's zlib.
    with zipfile.ZipFile(buffer, "w", zipfile.ZIP_STORED) as archive:
        for name in sorted(entries):
            info = zipfile.ZipInfo(name, date_time=(1980, 1, 1, 0, 0, 0))
            info.create_system = 3
            info.external_attr = 0o100644 << 16
            archive.writestr(info, entries[name])
    return buffer.getvalue()


def build(ref, out, root=ROOT):
    """Writes the zip of `ref` into the directory `out` and returns (path, entries)."""
    entries = build_entries(root, ref)
    errors = check(entries)
    if errors:
        raise StoreError("the store copy is not shippable:\n  " + "\n  ".join(errors))
    commit, link_ref = resolve(root, ref)
    label = commit[:12] if link_ref == commit else link_ref.replace("/", "-")
    path = os.path.join(out, f"TurboHTTP-{label}-asset-store.zip")
    os.makedirs(out, exist_ok=True)
    with open(path + ".tmp", "wb") as f:
        f.write(zip_bytes(entries))
    os.replace(path + ".tmp", path)
    return path, entries


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("ref", help="release tag (v1.1.1) or commit")
    parser.add_argument("--out", required=True, help="directory the zip is written into")
    parser.add_argument("--root", default=ROOT, help="repository to read (default: this one)")
    args = parser.parse_args(argv)
    try:
        path, entries = build(args.ref, args.out, args.root)
        with open(path, "rb") as f:
            digest = hashlib.sha256(f.read()).hexdigest()
    except (StoreError, OSError, ValueError) as e:
        print(f"store_package: {e}", file=sys.stderr)
        return 1
    print(f"store_package: {len(entries)} files, longest path {max(map(len, entries))}, sha256 {digest}",
          file=sys.stderr)
    print(path)
    return 0


if __name__ == "__main__":
    sys.exit(main())
