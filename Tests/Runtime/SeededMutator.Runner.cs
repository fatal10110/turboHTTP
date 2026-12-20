using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;

namespace TurboHTTP.Tests
{
    // The NUnit side of SeededMutator: the Unity regression-test driver and the inline-seed helpers. Kept
    // out of SeededMutator.cs because the out-of-Unity harness (Tools~/fuzz) compiles that file and has no
    // NUnit (#886).
    internal sealed partial class SeededMutator
    {
        /// <summary>
        /// Feeds every seed unmutated, then <paramref name="iterations"/> mutations, to
        /// <paramref name="target"/>. The target swallows the failures its parser documents; any
        /// other exception fails the test with the seed, iteration and input bytes to reproduce it.
        /// </summary>
        public static async Task RunAsync(
            string name, ulong seed, int iterations, int maxLength, IReadOnlyList<byte[]> corpus, Func<byte[], Task> target)
        {
            var mutator = new SeededMutator(seed);
            for (int i = -corpus.Count; i < iterations; i++)
            {
                var input = i < 0 ? corpus[corpus.Count + i] : mutator.Mutate(corpus[mutator.Next(corpus.Count)], corpus, maxLength);
                try
                {
                    await target(input);
                }
                catch (Exception ex)
                {
                    Assert.Fail($"{name}: seed {seed}, iteration {i}: unexpected {ex.GetType().FullName}: {ex.Message}\n" +
                        $"input ({input.Length} bytes): {BitConverter.ToString(input).Replace("-", string.Empty)}\n{ex}");
                }
            }
        }

        public static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

        /// <summary>
        /// The input after <paramref name="offset"/> as ISO-8859-1 lines split at LF (a CR before it is kept),
        /// the line-based input format of the header-field targets in Tools~/fuzz/Targets.cs.
        /// </summary>
        public static List<string> Lines(byte[] data, int offset)
        {
            var lines = new List<string>();
            int start = offset;
            for (int i = offset; i <= data.Length; i++)
            {
                if (i == data.Length || data[i] == (byte)'\n')
                {
                    if (i > start || i < data.Length)
                    {
                        var chars = new char[i - start];
                        for (int k = 0; k < chars.Length; k++)
                            chars[k] = (char)data[start + k];
                        lines.Add(new string(chars));
                    }

                    start = i + 1;
                }
            }

            return lines;
        }

        public static byte[] Hex(string hex)
        {
            var bytes = new byte[hex.Length / 2];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            return bytes;
        }
    }
}
