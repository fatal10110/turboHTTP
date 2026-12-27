#!/usr/bin/env python3
"""Names the inconclusive tests of a --suspend-cycles run (#2002), for run-device-tests.sh and run-ios-player.sh.

DeviceSuspendResumeTests ends inconclusive when no freeze started with a Ping outstanding. summarize_results.py lists
that as an explained skip, which passes its gate; under --suspend-cycles it means that the run proved nothing.

Usage: suspend_verdict.py <caller> <results.xml>
Exit: 0 no inconclusive test, 4 at least one (the skip gate's code), 2 bad arguments.
"""
import sys
import xml.etree.ElementTree as ET


def inconclusive_cases(root):
    """(fullname, reason) of every inconclusive test-case."""
    return [(case.get("fullname") or case.get("name") or "?",
             " ".join((case.findtext("reason/message") or case.findtext("failure/message") or "(no reason)").split()))
            for case in root.iter("test-case") if case.get("result") == "Inconclusive"]


def main(argv):
    if len(argv) != 3:
        print(__doc__, file=sys.stderr)
        return 2
    cases = inconclusive_cases(ET.parse(argv[2]).getroot())
    for name, reason in cases:
        print(f"{argv[1]}: suspend-cycles: INCONCLUSIVE {name}: {reason}; not a pass, run it again")
    return 4 if cases else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
