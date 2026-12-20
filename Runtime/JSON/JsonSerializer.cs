#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using TurboHTTP.JSON.Lite;

namespace TurboHTTP.JSON
{
    /// <summary>
    /// Static facade and registry for JSON serialization.
    /// The built-in default is <see cref="LiteJsonSerializer"/> (no engine dependency); TurboHTTP's
    /// startup bootstrap (TurboHTTP.Complete) replaces it with the <c>JsonUtility</c>-backed
    /// <c>JsonUtilitySerializer</c> unless a serializer was set first. Users can register their own.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Thread Safety:</b> Reading the current serializer is lock-free.
    /// Registration uses a lock but is expected to happen once at startup.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// // Use default LiteJson
    /// var json = JsonSerializer.Serialize(myObject);
    /// 
    /// // Register Newtonsoft at startup
    /// JsonSerializer.SetDefault(new NewtonsoftJsonSerializer());
    /// 
    /// // Now all serialization uses Newtonsoft
    /// var json = JsonSerializer.Serialize(myComplexObject);
    /// </code>
    /// </example>
    public static class JsonSerializer
    {
        private static readonly object _lock = new object();
        private static volatile IJsonSerializer _default = LiteJsonSerializer.Instance;

        // The serializer the startup bootstrap installed (TurboHTTP.Complete's JsonUtilitySerializer),
        // or null when it never ran. Written under _lock, read lock-free by HasCustomSerializer.
        private static volatile IJsonSerializer _startupDefault;

        /// <summary>
        /// Get or set the default JSON serializer.
        /// </summary>
        /// <remarks>
        /// The built-in value is <see cref="LiteJsonSerializer"/>; with TurboHTTP.Complete in the build
        /// it is <c>JsonUtilitySerializer</c> from startup on. Set this at application startup before
        /// any serialization occurs.
        /// </remarks>
        public static IJsonSerializer Default
        {
            get => _default;
            set
            {
                lock (_lock)
                {
                    _default = value ?? LiteJsonSerializer.Instance;
                }
            }
        }

        /// <summary>
        /// Set the default serializer. Convenience method equivalent to setting Default property.
        /// </summary>
        /// <param name="serializer">Serializer implementation to use</param>
        /// <exception cref="ArgumentNullException">Serializer is null</exception>
        public static void SetDefault(IJsonSerializer serializer)
        {
            Default = serializer ?? throw new ArgumentNullException(nameof(serializer));
        }

        /// <summary>
        /// Reset to the built-in LiteJsonSerializer (also replacing the startup
        /// <c>JsonUtilitySerializer</c>, which then stays unregistered until the next startup).
        /// </summary>
        public static void ResetToDefault()
        {
            Default = LiteJsonSerializer.Instance;
        }

        /// <summary>
        /// Serialize an object to JSON using the default serializer.
        /// </summary>
        /// <typeparam name="T">Type of object to serialize</typeparam>
        /// <param name="value">Object to serialize</param>
        /// <returns>JSON string</returns>
        /// <exception cref="JsonSerializationException">Serialization failed</exception>
        public static string Serialize<T>(T value)
        {
            return _default.Serialize(value);
        }

        /// <summary>
        /// Serialize an object to JSON using the default serializer (non-generic).
        /// </summary>
        /// <param name="value">Object to serialize</param>
        /// <param name="type">Type of the object</param>
        /// <returns>JSON string</returns>
        /// <exception cref="JsonSerializationException">Serialization failed</exception>
        public static string Serialize(object value, Type type)
        {
            return _default.Serialize(value, type);
        }

        /// <summary>
        /// Deserialize JSON to type T using the default serializer.
        /// </summary>
        /// <typeparam name="T">Target type</typeparam>
        /// <param name="json">JSON string to parse</param>
        /// <returns>Deserialized object</returns>
        /// <exception cref="JsonSerializationException">Deserialization failed</exception>
        public static T Deserialize<T>(string json)
        {
            return _default.Deserialize<T>(json);
        }

        /// <summary>
        /// Deserialize JSON to object using the default serializer (non-generic).
        /// </summary>
        /// <param name="json">JSON string to parse</param>
        /// <param name="type">Target type</param>
        /// <returns>Deserialized object</returns>
        /// <exception cref="JsonSerializationException">Deserialization failed</exception>
        public static object Deserialize(string json, Type type)
        {
            return _default.Deserialize(json, type);
        }

        /// <summary>
        /// Check whether the project registered its own serializer as the default.
        /// </summary>
        /// <returns>
        /// False while the default is the built-in <see cref="LiteJsonSerializer.Instance"/> or the
        /// <c>JsonUtilitySerializer</c> that TurboHTTP's startup bootstrap (TurboHTTP.Complete) installs;
        /// true for any other serializer set through <see cref="Default"/> or <see cref="SetDefault"/>.
        /// </returns>
        /// <remarks>
        /// Use it to decide whether to install your own serializer without replacing one another part of
        /// the project registered. Before #1042 it also returned true for the bootstrap's
        /// <c>JsonUtilitySerializer</c>; compare <see cref="Default"/> with
        /// <c>JsonUtilitySerializer.Instance</c> to detect that serializer.
        /// </remarks>
        public static bool HasCustomSerializer()
        {
            var current = _default;
            return current != LiteJsonSerializer.Instance && current != _startupDefault;
        }

        /// <summary>
        /// Installs <paramref name="serializer"/> as the default when the default is still the built-in
        /// <see cref="LiteJsonSerializer"/>, and records it as the startup default that
        /// <see cref="HasCustomSerializer"/> does not count as user-supplied. The check and the write
        /// happen under the registration lock, so a serializer set concurrently is never overwritten.
        /// Called by the startup bootstrap in TurboHTTP.Complete.
        /// </summary>
        /// <returns>True when <paramref name="serializer"/> was installed.</returns>
        internal static bool InstallStartupDefault(IJsonSerializer serializer)
        {
            if (serializer == null) throw new ArgumentNullException(nameof(serializer));
            lock (_lock)
            {
                if (_default != LiteJsonSerializer.Instance)
                    return false;
                _startupDefault = serializer;
                _default = serializer;
                return true;
            }
        }
    }
}
