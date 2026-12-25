#!/usr/bin/env python3
"""Tests of the playerdata invariant in check_repo.py (#1514, #1906). The flagged shapes are the ones that failed in
IL2CPP players; the accepted NUL shapes are ones that passed there."""
import os
import sys
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import check_repo  # noqa: E402


def hazards(body):
    return check_repo.player_data_hazards("class C {\n" + body + "\n}\n")


class PlayerDataCheckTests(unittest.TestCase):
    def test_attribute_strings_ending_in_nul_are_flagged(self):
        for attribute in (r'[TestCase("password=x\0")]', r'[TestCase(null, "a\u0000")]', r'[TestCase("a\x00")]',
                          r'[Test, TestCase("a\0", TestName = "n")]', r'[TestCase(")\"]", "a\0")]',
                          r'[NUnit.Framework.TestCase("a\0")]'):
            with self.subTest(attribute):
                self.assertEqual([(2, "nul")], hazards(attribute + " void M(string s) {}"))
        self.assertEqual([(2, "nul")], hazards(r'void M([Values("ok", "a\0")] string s) {}'))

    def test_nul_that_the_player_keeps_is_not_flagged(self):
        for code in (r'[TestCase(" a\0b")] void M(string s) {}', r'[TestCase("\\0")] void M(string s) {}',
                     r'[TestCase(@"a\0")] void M(string s) {}', "[TestCase('\\0')] void M(char c) {}",
                     r'[TestCase("a")] void M() { var s = "a\0"; }', r'string[] Cases = { "a\0" };',
                     r'var data = new TestCaseData("a\0");', r'// [TestCase("a\0")]',
                     r'[TestCaseSource(nameof(Cases))] void M(string s) { Assert.AreEqual("a\0", s); }'):
            with self.subTest(code):
                self.assertEqual([], hazards(code))

    def test_lone_surrogate_literals_are_flagged(self):
        for literal in (r'"\uD800"', r'"a\uDC00b"', r'"\uD83Dx"', r'"\uD83D\n"', r'$"{x}\uD800"', r'"\xD800"',
                        r'"\U0000D800"', r'"\uDE00\uD83D"'):
            with self.subTest(literal):
                self.assertEqual([(2, "surrogate")], hazards("string s = " + literal + ";"))

    def test_pairs_char_literals_and_escaped_text_are_not_flagged(self):
        for code in (r'var s = "\uD83D\uDE00";', r'var s = "\U0001F600";', r"var c = '\uD800';",
                     r'var json = "\"\\uD83D\"";', "var s = new string((char)0xD800, 1);", r"// \uD800",
                     r'var s = "a" + (high ? ' + r"'\uD800' : '\uDC00') + " + r'"b";'):
            with self.subTest(code):
                self.assertEqual([], hazards(code))


if __name__ == "__main__":
    unittest.main()
