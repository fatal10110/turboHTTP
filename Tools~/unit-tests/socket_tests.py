#!/usr/bin/env python3
"""Selects the tests that use a real socket, for the build of run.sh --mobile-cleartext (#1917).

A file counts when it opens a socket itself, names a shared helper that does (a loopback server, or a wrapper of
one), derives from a fixture that does, or reaches the cleartext policy without a server (REACHES_POLICY). Every
test of its fixture runs, so the other files of a partial fixture count too. No list to maintain: a new test file is
picked up from its text, like the selection in TurboHTTP.UnitTests.csproj.

The build compiles those files and the helpers they need: every file without tests (an extension method is not
found by name), and any file whose type a compiled file names. A test file compiled only for such a type does not
run: its fixtures are printed for run.sh to leave out. The selection is made at compile time because a filter with a
clause per fixture cost NUnit3TestAdapter a minute before the first test (#1981).

Usage: socket_tests.py [--files | --build LIST] [root ...]     (default roots: Tests/Runtime and Tools~/unit-tests)
  --files       prints the files whose tests run (the default)
  --build LIST  writes the files to compile to LIST and prints the fixtures among them that must not run
"""
import os
import re
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
ROOTS = [os.path.join(ROOT, "Tests", "Runtime"), os.path.join(ROOT, "Tools~", "unit-tests")]
OPENS_SOCKET = re.compile(r"\bTcpListener\b|\bTcpClient\b|\bnew Socket\(")
# A test without its own server still reaches the policy: a transport it creates, a literal loopback URL, or any
# ws:// URL (the WebSocket connection checks the policy before it calls the transport, a mock included).
REACHES_POLICY = re.compile(r"\bnew RawSocketTransport\(|\bhttp://(?:127\.0\.0\.1|localhost|\[::1\])|\bws://")
HAS_TESTS = re.compile(r"\[(?:Test|TestCase|TestCaseSource|TestFixture|Theory)\b")
BASE_TYPE = re.compile(r"\bclass\s+\w+\s*:\s*(?:\w+\.)*(\w+)")
COMMENT_LINE = re.compile(r"^\s*//.*$", re.M)
NAMESPACE = re.compile(r"^namespace\s+([\w.]+)", re.M)
# Top-level types only: at most one level of indentation (dotnet format keeps it so). A nested type is reached
# through the name of its outer type.
TYPE = re.compile(r"^(?: {4})?(?:(?:public|internal|static|abstract|sealed|partial)\s+)*(?:class|struct)\s+(\w+)", re.M)


def load(roots):
    """path -> (code without comment lines, namespace, top-level type names)."""
    files = {}
    for root in roots:
        for folder, _, names in os.walk(root):
            for name in names:
                if name.endswith(".cs"):
                    path = os.path.join(folder, name)
                    with open(path, encoding="utf-8-sig") as f:
                        code = COMMENT_LINE.sub("", f.read().replace("\r\n", "\n"))
                    space = NAMESPACE.search(code)
                    files[path] = (code, space.group(1) if space else "", TYPE.findall(code))
    return files


def select(files):
    """The paths of the files whose tests use a real socket."""
    words = {p: set(re.findall(r"\w+", code)) for p, (code, _, _) in files.items()}
    selected = {p for p, (code, _, _) in files.items() if OPENS_SOCKET.search(code)}
    while True:
        # A shared helper passes the property on to every file that names it; a fixture only to those derived from it
        # (another file may name a fixture for its test data alone).
        helpers = {t for p in selected if not HAS_TESTS.search(files[p][0]) for t in files[p][2]}
        fixtures = {t for p in selected if HAS_TESTS.search(files[p][0]) for t in files[p][2]}
        more = {p for p, (code, _, _) in files.items() if p not in selected and
                (not helpers.isdisjoint(words[p]) or not fixtures.isdisjoint(BASE_TYPE.findall(code)))}
        if not more:
            break
        selected |= more
    return selected | {p for p, (code, _, _) in files.items() if REACHES_POLICY.search(code)}


def declared(files, path):
    """The full names of the top-level types of a file."""
    _, space, types = files[path]
    return {(space + "." if space else "") + t for t in types}


def fixtures(files, paths):
    """The full names of the types of the files in paths that hold tests."""
    return {name for p in paths if HAS_TESTS.search(files[p][0]) for name in declared(files, p)}


def plan(files):
    """(the files whose tests run, the files to compile, the names run.sh leaves out with FullyQualifiedName!~)."""
    selected = select(files)
    wanted = fixtures(files, selected)
    run = selected | {p for p in files if declared(files, p) & wanted}  # the other parts of a partial fixture
    # Every helper file, except the helper parts of a fixture: those come with their fixture, when something names it.
    every_fixture = fixtures(files, files)
    compiled = run | {p for p, (code, _, _) in files.items()
                      if not HAS_TESTS.search(code) and not declared(files, p) & every_fixture}
    words = {p: set(re.findall(r"\w+", code)) for p, (code, _, _) in files.items()}
    while True:
        named = set().union(*(words[p] for p in compiled))
        more = {p for p, (_, _, types) in files.items() if p not in compiled and not named.isdisjoint(types)}
        if not more:
            break
        compiled |= more
    # !~ matches a part of the name: where a left-out name starts a wanted one (Foo, FooTests), end it with the dot.
    skipped = sorted(name + "." if any(w.startswith(name) for w in wanted) else name
                     for name in fixtures(files, compiled) - wanted)
    return run, compiled, skipped


def relative(paths):
    return "".join(sorted(os.path.relpath(p, ROOT).replace(os.sep, "/") + "\n" for p in paths))


def main(argv):
    build = None
    if argv[:1] == ["--build"] and len(argv) > 1:
        build, argv = argv[1], argv[2:]
    elif argv[:1] == ["--files"]:
        argv = argv[1:]
    run, compiled, skipped = plan(load(argv or ROOTS))
    if not run:
        sys.exit("socket_tests.py: no test uses a socket; the selection is broken")
    if build is None:
        sys.stdout.write(relative(run))
        return
    with open(build, "w", encoding="utf-8") as f:
        f.write(relative(compiled))
    print("\n".join(skipped))


if __name__ == "__main__":
    main(sys.argv[1:])
