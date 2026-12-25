#!/usr/bin/env python3
"""Tests of the cecilconst invariant in check_repo.py (#1898). The verdict for each shape was observed by reading a
portable PDB with the Unity.Cecil.dll of Unity 2022.3.62f3: the flagged locals throw NotImplementedException
(GenericInst or Array), the others are read."""
import os
import sys
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import check_repo  # noqa: E402


def hazards(body):
    return check_repo.cecil_const_hazards("class C {\n void M() {\n" + body + "\n }\n}\n")


class CecilConstCheckTests(unittest.TestCase):
    def test_generic_constants_are_flagged(self):
        # The first one is WebSocketBridgeHelperTests before #1898.
        for const_type in ("Action<WebSocketConnectionOptions>", "List<string>", "IDictionary<string, int>",
                           "System.Func<(int, int), string>", "Outer<int>.Inner"):
            with self.subTest(const_type):
                self.assertEqual([(3, const_type, "X")], hazards(f"const {const_type} X = null;"))

    def test_array_constants_are_flagged(self):
        for const_type in ("string[]", "List<int>[]", "int[,]"):
            with self.subTest(const_type):
                self.assertEqual([(3, const_type, "x")], hazards(f"const {const_type} x = null;"))

    def test_a_declaration_over_two_lines_is_flagged(self):
        self.assertEqual([(4, "Action<int>", "x")], hazards("Run();\nconst Action<int>\n    x = null;"))

    def test_other_constants_are_not_flagged(self):
        for declaration in ("const Action x = null;", "const Uri x = null;", "const object x = null;",
                            'const string x = "a<b>[0]";', "const int x = 1 << 2, y = 3;", "const decimal x = 1m;",
                            "const DayOfWeek x = DayOfWeek.Monday;", "const bool x = 1 < 2;"):
            with self.subTest(declaration):
                self.assertEqual([], hazards(declaration + " var a = new List<int>[1]; a[0] = null;"))

    def test_ordinary_locals_strings_and_comments_are_ignored(self):
        self.assertEqual([], hazards("Action<int> x = null; string[] y = null;\n"
                                     "// const Action<int> z = null;\n"
                                     'Log("const string[] z = null;");'))


if __name__ == "__main__":
    unittest.main()
