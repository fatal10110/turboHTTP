using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using TurboHTTP.Core;

namespace TurboHTTP.Testing
{
    public sealed partial class RecordReplayTransport
    {
        // Body bytes encoded at a time: a multiple of 3, so only the last block of a body is padded.
        private const int Base64BlockBytes = 12 * 1024;
        private const int FileBufferChars = 16 * 1024;

        // Writes next to the recording and then takes its place, so no failure (a full disk, an entry that cannot be
        // serialized) leaves a partial recording or loses the previous one.
        private void ReplaceRecordingFile(RecordingFileDto file)
        {
            var tempPath = _recordingPath + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream, Utf8, FileBufferChars))
                {
                    WriteRecording(writer, file);
                    writer.Flush();
                    stream.Flush(flushToDisk: true);
                }

                if (File.Exists(_recordingPath))
                    File.Replace(tempPath, _recordingPath, null);
                else
                    File.Move(tempPath, _recordingPath);
            }
            catch
            {
                TryDeleteTempFile(tempPath);
                throw;
            }
        }

        private void TryDeleteTempFile(string tempPath)
        {
            try
            {
                File.Delete(tempPath);
            }
            catch (Exception ex)
            {
                // The save's own exception is the one to report.
                Log("RecordReplay: the temporary file '" + tempPath + "' could not be deleted: " + ex.Message);
            }
        }

        // The text one serialization of the whole document would give, without holding it: every value but the bodies
        // goes through the JSON bridge, a body is encoded block by block.
        private static void WriteRecording(TextWriter writer, RecordingFileDto file)
        {
            writer.Write('{');
            WriteMember(writer, "Version", file.Version, first: true);
            WriteMember(writer, "CreatedUtcTicks", file.CreatedUtcTicks);
            WriteMember(writer, "UpdatedUtcTicks", file.UpdatedUtcTicks);
            writer.Write(",\"Entries\":[");
            var base64Block = new char[Base64BlockBytes / 3 * 4];
            for (int i = 0; i < file.Entries.Count; i++)
            {
                if (i > 0)
                    writer.Write(',');
                WriteEntry(writer, file.Entries[i], base64Block);
            }

            writer.Write(']');
            if (!string.IsNullOrEmpty(file.KeySalt))
                WriteMember(writer, "KeySalt", file.KeySalt);
            writer.Write('}');
        }

        private static void WriteEntry(TextWriter writer, RecordingEntryDto entry, char[] base64Block)
        {
            writer.Write('{');
            WriteMember(writer, "Sequence", entry.Sequence, first: true);
            WriteMember(writer, "RequestKey", entry.RequestKey);
            WriteMember(writer, "Method", entry.Method);
            WriteMember(writer, "Url", entry.Url);
            WriteMember(writer, "RequestHeaders", ToSerializableDictionary(entry.RequestHeaders));
            WriteMember(writer, "RequestBodyHash", entry.RequestBodyHash);
            WriteBodyMember(writer, "RequestBodyBase64", entry.RequestBody, base64Block);
            WriteMember(writer, "StatusCode", entry.StatusCode);
            WriteMember(writer, "ResponseHeaders", ToSerializableDictionary(entry.ResponseHeaders));
            WriteBodyMember(writer, "ResponseBodyBase64", entry.ResponseBody, base64Block);
            WriteMember(writer, "Error", ToSerializableDictionary(entry.Error));
            WriteMember(writer, "ThrowsException", entry.ThrowsException);
            WriteMember(writer, "TimestampUtcTicks", entry.TimestampUtcTicks);
            writer.Write('}');
        }

        // Names are the constants above: none needs escaping.
        private static void WriteMember(TextWriter writer, string name, object value, bool first = false)
        {
            writer.Write(first ? "\"" : ",\"");
            writer.Write(name);
            writer.Write("\":");
            writer.Write(SerializeJson(value));
        }

        // An absent or empty body is null in the file. The base64 alphabet needs no JSON escaping.
        private static void WriteBodyMember(TextWriter writer, string name, byte[] body, char[] base64Block)
        {
            if (body == null || body.Length == 0)
            {
                WriteMember(writer, name, null);
                return;
            }

            writer.Write(",\"");
            writer.Write(name);
            writer.Write("\":\"");
            for (int offset = 0; offset < body.Length; offset += Base64BlockBytes)
            {
                var count = Math.Min(Base64BlockBytes, body.Length - offset);
                var chars = Convert.ToBase64CharArray(body, offset, count, base64Block, 0);
                writer.Write(base64Block, 0, chars);
            }

            writer.Write('"');
        }

        private static Dictionary<string, object> ToSerializableDictionary(Dictionary<string, List<string>> headers)
        {
            var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            if (headers == null)
                return result;

            foreach (var pair in headers)
            {
                var values = new List<object>();
                if (pair.Value != null)
                {
                    for (int i = 0; i < pair.Value.Count; i++)
                    {
                        values.Add(pair.Value[i] ?? string.Empty);
                    }
                }
                result[pair.Key] = values;
            }

            return result;
        }

        private static Dictionary<string, object> ToSerializableDictionary(RecordingErrorDto error)
        {
            if (error == null)
                return null;

            return new Dictionary<string, object>
            {
                ["Type"] = error.Type,
                ["Message"] = error.Message,
                ["StatusCode"] = error.StatusCode.HasValue ? (object)error.StatusCode.Value : null
            };
        }

        private static RecordingFileDto FromSerializableObject(object value)
        {
            if (value is not Dictionary<string, object> dict)
            {
                throw new InvalidOperationException(
                    "Recording payload must deserialize into Dictionary<string, object>.");
            }

            var file = new RecordingFileDto
            {
                Version = ReadInt(dict, "Version"),
                KeySalt = ReadString(dict, "KeySalt"),
                CreatedUtcTicks = ReadLong(dict, "CreatedUtcTicks"),
                UpdatedUtcTicks = ReadLong(dict, "UpdatedUtcTicks"),
                Entries = new List<RecordingEntryDto>()
            };

            var entriesObject = ReadValue(dict, "Entries");
            if (entriesObject is List<object> entries)
            {
                for (int i = 0; i < entries.Count; i++)
                {
                    file.Entries.Add(FromSerializableEntry(entries[i]));
                }
            }
            else if (entriesObject != null)
            {
                // Never load an unreadable recording as an empty one (#1034).
                throw new InvalidOperationException(
                    "Recording payload field 'Entries' must be a JSON array, but deserialized into " +
                    entriesObject.GetType().Name + ".");
            }

            return file;
        }

        private static RecordingEntryDto FromSerializableEntry(object value)
        {
            if (value is not Dictionary<string, object> dict)
            {
                throw new InvalidOperationException(
                    "Recording entry payload must be Dictionary<string, object>.");
            }

            return new RecordingEntryDto
            {
                Sequence = ReadLong(dict, "Sequence"),
                RequestKey = ReadString(dict, "RequestKey"),
                Method = ReadString(dict, "Method"),
                Url = ReadString(dict, "Url"),
                RequestHeaders = ParseHeaders(ReadValue(dict, "RequestHeaders")),
                RequestBodyHash = ReadString(dict, "RequestBodyHash"),
                StatusCode = ReadInt(dict, "StatusCode"),
                ResponseHeaders = ParseHeaders(ReadValue(dict, "ResponseHeaders")),
                ResponseBodyBase64 = ReadString(dict, "ResponseBodyBase64"),
                Error = FromSerializableError(ReadValue(dict, "Error")),
                ThrowsException = ReadBool(dict, "ThrowsException"),
                TimestampUtcTicks = ReadLong(dict, "TimestampUtcTicks")
            };
        }

        private static RecordingErrorDto FromSerializableError(object value)
        {
            if (value is not Dictionary<string, object> dict)
                return null;

            return new RecordingErrorDto
            {
                Type = ReadString(dict, "Type"),
                Message = ReadString(dict, "Message"),
                StatusCode = TryReadNullableInt(dict, "StatusCode")
            };
        }

        private static Dictionary<string, List<string>> ParseHeaders(object value)
        {
            var headers = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            if (value is not Dictionary<string, object> dict)
                return headers;

            foreach (var pair in dict)
            {
                if (pair.Value is List<object> objectList)
                {
                    var values = new List<string>(objectList.Count);
                    for (int i = 0; i < objectList.Count; i++)
                    {
                        values.Add(objectList[i]?.ToString() ?? string.Empty);
                    }
                    headers[pair.Key] = values;
                    continue;
                }

                if (pair.Value is IEnumerable enumerable && pair.Value is not string)
                {
                    var values = new List<string>();
                    foreach (var item in enumerable)
                    {
                        values.Add(item?.ToString() ?? string.Empty);
                    }
                    headers[pair.Key] = values;
                    continue;
                }

                headers[pair.Key] = new List<string> { pair.Value?.ToString() ?? string.Empty };
            }

            return headers;
        }

        private static object ReadValue(Dictionary<string, object> dict, string key)
        {
            return dict.TryGetValue(key, out var value) ? value : null;
        }

        private static string ReadString(Dictionary<string, object> dict, string key)
        {
            return ReadValue(dict, key)?.ToString();
        }

        private static bool ReadBool(Dictionary<string, object> dict, string key)
        {
            var value = ReadValue(dict, key);
            if (value == null)
                return false;
            if (value is bool b)
                return b;
            if (bool.TryParse(value.ToString(), out var parsed))
                return parsed;
            return false;
        }

        private static int ReadInt(Dictionary<string, object> dict, string key)
        {
            var value = ReadValue(dict, key);
            if (value == null)
                return 0;
            if (value is int i)
                return i;
            if (value is long l)
                return (int)l;
            if (value is ulong ul)
                return (int)ul;
            if (value is double d)
                return (int)d;
            if (int.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                return parsed;
            return 0;
        }

        private static int? TryReadNullableInt(Dictionary<string, object> dict, string key)
        {
            var value = ReadValue(dict, key);
            if (value == null)
                return null;
            return ReadInt(dict, key);
        }

        private static long ReadLong(Dictionary<string, object> dict, string key)
        {
            var value = ReadValue(dict, key);
            if (value == null)
                return 0L;
            if (value is long l)
                return l;
            if (value is int i)
                return i;
            if (value is ulong ul)
                return (long)ul;
            if (value is double d)
                return (long)d;
            if (long.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                return parsed;
            return 0L;
        }

        // Recording files and redacted bodies are walked as the LiteJson tree, so they go through the
        // bridge's document model, never through the replaceable JsonSerializer.Default (#1034).
        private static string SerializeJson(object value)
        {
            var bridge = ProjectJsonBridge.GetRequiredDom("RecordReplayTransport serialization");
            try
            {
                return bridge.WriteDom(value);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("RecordReplay serialization failed.", ex);
            }
        }

        // maxInputBytes raises the parser's 16 MiB cap to the size of input already held in memory (a
        // recording file, a body bounded by MaxRecordBytes) so whatever Record wrote, Replay loads (#1084).
        private static object DeserializeJson(string json, int maxInputBytes)
        {
            var bridge = ProjectJsonBridge.GetRequiredDom("RecordReplayTransport deserialization");
            try
            {
                return bridge.ParseDom(json, maxInputBytes);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("RecordReplay deserialization failed.", ex);
            }
        }
    }
}
