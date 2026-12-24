using System;
using System.Collections.Generic;
using System.IO;
using TurboHTTP.JSON.Lite;

namespace TurboHTTP.Tests.Testing
{
    /// <summary>The response bodies of a recording file.</summary>
    internal static class StoredBodies
    {
        /// <summary>Stored response bodies by recorded URL; <c>null</c> for an entry without one.</summary>
        internal static Dictionary<string, byte[]> Read(string recordingPath)
        {
            var root = (Dictionary<string, object>)new JsonReader(File.ReadAllText(recordingPath), int.MaxValue).Parse();
            var bodies = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (Dictionary<string, object> entry in (List<object>)root["Entries"])
            {
                var base64 = entry["ResponseBodyBase64"] as string;
                bodies.Add((string)entry["Url"], base64 == null ? null : Convert.FromBase64String(base64));
            }

            return bodies;
        }
    }
}
