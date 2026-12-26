#!/usr/bin/env python3
"""Prints the dotnet test filter for the tests that use a real socket (run.sh --mobile-cleartext, #1917).

A file counts when it opens a socket itself, names a shared helper that does (a loopback server, or a wrapper of
one), derives from a fixture that does, or reaches the cleartext policy without a server (REACHES_POLICY). Every
test of its fixture is selected: the clause is the fixture name without its end, so it also covers TestFixture
arguments and nested fixtures. No list to maintain: a new test file is picked up from its text, like the selection
in TurboHTTP.UnitTests.csproj.

Usage: socket_tests.py [--files] [root ...]     (default roots: Tests/Runtime and Tools~/unit-tests)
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


def test_filter(files, selected):
    fixtures = {(files[p][1] + "." if files[p][1] else "") + t
                for p in selected if HAS_TESTS.search(files[p][0])
                for t in files[p][2]}
    return "|".join("FullyQualifiedName~" + f for f in sorted(fixtures))


def main(argv):
    files = load([a for a in argv if a != "--files"] or ROOTS)
    selected = select(files)
    clauses = test_filter(files, selected)
    if not clauses:
        sys.exit("socket_tests.py: no test uses a socket; the selection is broken")
    print("\n".join(sorted(os.path.relpath(p, ROOT) for p in selected)) if "--files" in argv else clauses)


if __name__ == "__main__":
    main(sys.argv[1:])
