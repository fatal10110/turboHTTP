#!/usr/bin/env python3
"""Tests of the swallowedassert (#893), delayassert (#895) and logassert (#1721) invariants in check_repo.py."""
import os
import sys
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import check_repo  # noqa: E402


def wrap(body):
    return "class C {\n void M() {\n" + body + "\n }\n}\n"


def swallowed(body):
    return check_repo.swallowed_assertions(wrap(body))


def delayed(body):
    return check_repo.delays_then_assert(wrap(body))


class SwallowedAssertTests(unittest.TestCase):
    def test_empty_catch_all_after_assert_is_flagged(self):
        # Http2ConnectionTests.SettingsAck_NonZeroPayload_FrameSizeError before #893.
        found = swallowed("try\n{\n await initTask;\n Assert.IsFalse(conn.IsAlive);\n}\ncatch (Exception)\n{\n}")
        self.assertEqual([8], [line for line, _ in found])
        self.assertEqual(1, len(swallowed('try { await t; Assert.Fail("x"); } catch (System.Exception e) { Log(); }')))
        self.assertEqual(1, len(swallowed("try { StringAssert.Contains(a, b); } catch { }")))
        self.assertEqual(1, len(swallowed("try { await TestHelpers.AssertThrowsAsync<X>(f); } catch (Exception) { }")))
        self.assertEqual(1, len(swallowed("try { recorder.AssertNone(); } catch { }")))

    def test_catch_that_rethrows_asserts_or_keeps_the_exception_passes(self):
        self.assertEqual([], swallowed("try { Assert.Fail(); } catch (Exception) { throw; }"))
        self.assertEqual([], swallowed("try { Assert.Fail(); } catch (Exception ex) { Assert.IsInstanceOf<IOException>(ex); }"))
        self.assertEqual([], swallowed("try { Assert.Fail(); } catch (Exception ex) { failure = ex; }"))

    def test_specific_or_filtered_catch_and_try_without_assert_pass(self):
        self.assertEqual([], swallowed("try { Assert.Fail(); } catch (UHttpException) { }"))
        self.assertEqual([], swallowed("try { Assert.Fail(); } catch (Exception) when (Expected()) { }"))
        self.assertEqual([], swallowed("try { server.Stop(); } catch (Exception) { }"))

    def test_assert_in_strings_and_comments_is_ignored(self):
        self.assertEqual([], swallowed('try { Log("Assert.Fail("); /* Assert.That( */ } catch (Exception) { }'))


class LogAssertTests(unittest.TestCase):
    def test_call_is_flagged_on_its_line(self):
        self.assertEqual([3], check_repo.heartbeat_log_asserts(wrap("LogAssert.NoUnexpectedReceived();")))

    def test_comment_string_and_expect_pass(self):
        self.assertEqual([], check_repo.heartbeat_log_asserts(wrap(
            '// LogAssert.NoUnexpectedReceived\nLog("NoUnexpectedReceived");\nLogAssert.Expect(t, m);')))


class DelayAssertTests(unittest.TestCase):
    def test_sleep_then_assert_is_flagged(self):
        self.assertEqual([4], delayed("var x = 1;\nawait Task.Delay(300);\nAssert.IsFalse(conn.IsAlive);"))
        self.assertEqual(1, len(delayed("await Task.Delay(50).ConfigureAwait(false);\nvar s = c.State;\nAssert.AreEqual(1, s);")))

    def test_marker_on_the_line_or_the_line_above_passes(self):
        self.assertEqual([], delayed("// delay-ok: measurement window\nawait Task.Delay(500);\nAssert.Less(n, 2);"))
        self.assertEqual([], delayed("await Task.Delay(500); // delay-ok: measurement window\nAssert.Less(n, 2);"))
        self.assertEqual(1, len(delayed("// delay-ok:\nawait Task.Delay(500);\nAssert.Less(n, 2);")))

    def test_poll_loops_timeouts_and_later_awaits_pass(self):
        self.assertEqual([], delayed("while (!done) await Task.Delay(5);\nAssert.IsTrue(done);"))
        self.assertEqual([], delayed("for (int i = 0; i < 100 && alive; i++)\n await Task.Delay(10, ct);\nAssert.IsFalse(alive);"))
        self.assertEqual([], delayed("while (!done)\n{\n await Task.Delay(5);\n}\nAssert.IsTrue(done);"))
        self.assertEqual([], delayed("var t = await Task.WhenAny(a, Task.Delay(200));\nAssert.AreSame(a, t);"))
        self.assertEqual([], delayed("await Task.Delay(10);\nawait server.WriteAsync(x);\nAssert.IsTrue(ok);"))


if __name__ == "__main__":
    unittest.main()
