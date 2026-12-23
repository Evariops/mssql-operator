using System.Text.Json;
using k8s;

namespace MsSqlOperator.Operator.Client;

/// <summary>
/// The JSON of the Kubernetes client, in UTF-8. <see cref="KubernetesJson"/> only offers strings: twice the
/// size of the document, on the large object heap for a list, to be encoded again to be sent or hashed.
/// </summary>
internal static class Utf8Json
{
    private static readonly JsonSerializerOptions Options = SharedOptions();

    /// <summary>The options every object of the API is read and written with; they are not changed.</summary>
    private static JsonSerializerOptions SharedOptions()
    {
        JsonSerializerOptions? shared = null;
        KubernetesJson.AddJsonOptions(options => shared = options);
        return shared!;
    }

    public static byte[] Serialize<T>(T value) where T : notnull
        => JsonSerializer.SerializeToUtf8Bytes(value, value.GetType(), Options);

    public static T Deserialize<T>(ReadOnlySpan<byte> json) => JsonSerializer.Deserialize<T>(json, Options)!;

    /// <summary>A copy that shares nothing with <paramref name="value"/>.</summary>
    public static T Clone<T>(T value) where T : notnull => Deserialize<T>(Serialize(value));
}
