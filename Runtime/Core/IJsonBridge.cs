using System;

namespace TurboHTTP.Core
{
    /// <summary>
    /// JSON entry points that the optional TurboHTTP.JSON module registers with
    /// <see cref="ProjectJsonBridge.Register"/>, so modules that reference only TurboHTTP.Core can
    /// serialize JSON without reflection. Internal since #77, like <see cref="ProjectJsonBridge"/>.
    /// </summary>
    internal interface IJsonBridge
    {
        /// <summary>Serializes <paramref name="value"/> declared as <paramref name="type"/> to JSON text.</summary>
        string Serialize(object value, Type type);

        /// <summary>
        /// Deserializes <paramref name="json"/> to <paramref name="type"/>. Value types are returned boxed.
        /// </summary>
        object Deserialize(string json, Type type);
    }

    /// <summary>
    /// Optional companion of <see cref="IJsonBridge"/> that tells a data-level failure of
    /// <see cref="IJsonBridge.Deserialize"/> (malformed JSON, a value that does not fit the target type)
    /// apart from a configuration error (unsupported target type, a serializer bug). Core-only modules
    /// cannot name the JSON module's exception type. A separate interface so an
    /// <see cref="IJsonBridge"/> without it keeps compiling; without it every failure counts as a
    /// configuration error.
    /// </summary>
    internal interface IJsonErrorClassifier
    {
        /// <summary>True when <paramref name="exception"/> reports bad or mismatched JSON data.</summary>
        bool IsDataError(Exception exception);
    }
}
