using System.Text.Json;

namespace MsSqlOperator.Operator.Runtime;

/// <summary>
/// The items of a full list and the resourceVersion a watch starts from. The items are read in the
/// buffers of the responses, which go back to the pool on <see cref="Dispose"/>: a consumer copies what it
/// keeps.
/// </summary>
public sealed class ResourceList : IDisposable
{
    private readonly List<JsonDocument> _pages = [];
    private readonly List<JsonElement> _items = [];

    public string? ResourceVersion { get; private set; }

    public IReadOnlyList<JsonElement> Items => _items;

    /// <summary>A list from the text of one response.</summary>
    public static ResourceList Parse(string json)
    {
        var list = new ResourceList();
        list.Add(JsonDocument.Parse(json));
        return list;
    }

    /// <summary>Adds a page and returns the token of the next one, null after the last. Every page
    /// comes from the snapshot of the first: its resourceVersion is the one of the list.</summary>
    internal string? Add(JsonDocument page)
    {
        _pages.Add(page);
        var root = page.RootElement;
        if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            foreach (var item in items.EnumerateArray())
                _items.Add(item);

        if (!root.TryGetProperty("metadata", out var meta))
            return null;
        if (_pages.Count == 1 && meta.TryGetProperty("resourceVersion", out var rv))
            ResourceVersion = rv.GetString();
        return meta.TryGetProperty("continue", out var next) && next.GetString() is { Length: > 0 } token ? token : null;
    }

    public void Dispose()
    {
        foreach (var page in _pages)
            page.Dispose();
    }
}
