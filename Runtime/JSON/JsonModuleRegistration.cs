#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using TurboHTTP.Core;
using TurboHTTP.JSON.Lite;

namespace TurboHTTP.JSON
{
    /// <summary>
    /// Registers TurboHTTP.JSON as the <see cref="IJsonBridge"/> that Core-only modules (OAuth token
    /// parsing, mocks and record/replay, <c>GetJsonCoroutine&lt;T&gt;</c>, WebSocket JSON messages) use
    /// through <see cref="ProjectJsonBridge"/>.
    /// </summary>
    /// <remarks>
    /// TurboHTTP's startup bootstrap (TurboHTTP.Complete) calls <see cref="EnsureRegistered"/>, so no
    /// startup code is needed normally. Call it yourself when that assembly is excluded from the
    /// build (it is excluded on WebGL, where builds need the <c>TURBOHTTP_ALLOW_WEBGL_BUILD</c> opt-out). User payloads (mock JSON responses, <c>GetJsonCoroutine&lt;T&gt;</c>,
    /// WebSocket JSON messages) go through <see cref="JsonSerializer"/>, so a serializer set with
    /// <see cref="JsonSerializer.SetDefault"/> is honored; record/replay files and OAuth token responses are
    /// parsed with <see cref="Lite.LiteJsonSerializer"/> whatever the default is. This call does not
    /// change <see cref="JsonSerializer.Default"/>: without TurboHTTP.Complete it stays the built-in
    /// <see cref="Lite.LiteJsonSerializer"/>, so register a serializer for custom types yourself.
    /// </remarks>
    public static class JsonModuleRegistration
    {
        private static readonly IJsonBridge Bridge = new JsonSerializerBridge();

        /// <summary>
        /// Registers TurboHTTP.JSON with <see cref="ProjectJsonBridge"/>. Idempotent; replaces a bridge
        /// registered earlier.
        /// </summary>
        public static void EnsureRegistered()
        {
            ProjectJsonBridge.Register(Bridge);
        }

        // Typed pair: user payloads follow JsonSerializer.Default (SetDefault is honored).
        // Document-model pair: always LiteJson, so internal tree walkers (record/replay, OAuth token
        // responses) get Dictionary<string, object> / List<object> whatever the default is (#1034).
        private sealed class JsonSerializerBridge : IJsonBridge, IJsonDomBridge, IJsonErrorClassifier
        {
            // The IJsonSerializer contract reports bad or mismatched data as JsonSerializationException.
            // An unsupported target type is a configuration error, not a data error (#1072): LiteJson throws
            // NotSupportedException, JsonUtilitySerializer a JsonSerializationException wrapping one.
            public bool IsDataError(Exception exception) =>
                exception is JsonSerializationException && !(exception.InnerException is NotSupportedException);

            public string Serialize(object value, Type type) => JsonSerializer.Serialize(value, type);

            public object Deserialize(string json, Type type) => JsonSerializer.Deserialize(json, type);

            public object ParseDom(string json, int maxInputBytes)
            {
                // Input the caller already holds (a recording file, a recorded body) loads whole (#1084).
                // Every value takes at least one byte, so a node budget of maxInputBytes never rejects
                // such input while still bounding it (#1038); at or below the default budget the
                // shared instance already allows that many.
                var parser = maxInputBytes <= LiteJsonSerializer.DefaultMaxNodes
                    ? LiteJsonSerializer.Instance
                    : new LiteJsonSerializer(
                        Math.Max(maxInputBytes, LiteJsonSerializer.DefaultMaxInputBytes),
                        maxInputBytes);
                return parser.Deserialize(json, typeof(object));
            }

            public string WriteDom(object value) => LiteJsonSerializer.Instance.Serialize(value, typeof(object));
        }
    }
}
