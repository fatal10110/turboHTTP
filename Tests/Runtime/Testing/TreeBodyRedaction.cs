using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Testing
{
    /// <summary>
    /// Body redaction as RecordReplayTransport did it up to #1791: a JSON body through a string, the LiteJson tree and
    /// a second string, a form body through a string and its split pairs. Recordings made that way hold match keys
    /// computed from its bytes, so it is the oracle for the byte-level redaction. Never optimize it. One rule is
    /// newer: a body whose only sensitive fields are in members that a repeated name replaces is written too (#1845).
    /// </summary>
    internal static class TreeBodyRedaction
    {
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        private static readonly Regex AnyString = new Regex("(\"(?:[^\"\\\\]|\\\\.)*\")(\\s*:)?", RegexOptions.CultureInvariant);

        internal static byte[] Json(byte[] body, RecordReplayRedactionPolicy policy)
        {
            var bridge = ProjectJsonBridge.GetRequiredDom("test");
            var text = Utf8.GetString(body);
            object tree;
            try
            {
                tree = bridge.ParseDom(text, body.Length);
            }
            catch (Exception)
            {
                return Utf8.GetBytes(policy.RedactedValue);
            }

            var changed = false;
            Redact(tree, policy, ref changed);
            // The tree has lost the replaced members: every name of the text, a string before a colon, is looked at.
            foreach (Match match in AnyString.Matches(text))
            {
                changed = changed || (match.Groups[2].Success &&
                                      policy.ShouldRedactJsonField((string)bridge.ParseDom(match.Groups[1].Value, body.Length)));
            }

            return changed ? Utf8.GetBytes(bridge.WriteDom(tree)) : body;
        }

        internal static byte[] Form(byte[] body, RecordReplayRedactionPolicy policy)
        {
            string text;
            try
            {
                text = StrictUtf8.GetString(body);
            }
            catch (Exception)
            {
                return Utf8.GetBytes(policy.RedactedValue);
            }

            var pairs = text.Split('&');
            var changed = false;
            for (int i = 0; i < pairs.Length; i++)
            {
                var pair = pairs[i];
                var equals = pair.IndexOf('=');
                var rawName = equals >= 0 ? pair.Substring(0, equals) : pair;
                var name = Uri.UnescapeDataString(rawName.Replace('+', ' '));
                if (equals < 0 || !policy.ShouldRedactFormField(name))
                    continue;

                pairs[i] = rawName + "=" + Uri.EscapeDataString(policy.RedactedValue);
                changed = true;
            }

            return changed ? Utf8.GetBytes(string.Join("&", pairs)) : body;
        }

        private static void Redact(object node, RecordReplayRedactionPolicy policy, ref bool changed)
        {
            if (node is Dictionary<string, object> members)
            {
                foreach (var key in members.Keys.ToArray())
                {
                    if (policy.ShouldRedactJsonField(key))
                    {
                        members[key] = policy.RedactedValue;
                        changed = true;
                    }
                    else
                    {
                        Redact(members[key], policy, ref changed);
                    }
                }
            }
            else if (node is List<object> items)
            {
                foreach (var item in items)
                    Redact(item, policy, ref changed);
            }
        }
    }
}
