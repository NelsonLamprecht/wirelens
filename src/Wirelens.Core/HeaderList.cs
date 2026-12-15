using System.Collections;
using System.Text;

namespace Wirelens.Core;

/// <summary>
/// An ordered, case-insensitive list of HTTP headers that preserves duplicates and original casing.
/// </summary>
public sealed class HeaderList : IEnumerable<KeyValuePair<string, string>>
{
    private readonly List<KeyValuePair<string, string>> _items = new();

    public int Count => _items.Count;

    public void Add(string name, string value) => _items.Add(new(name, value));

    // Returns the first matching header only; use HasToken for comma-separated list headers.
    public string? Get(string name)
    {
        foreach (var item in _items)
        {
            if (string.Equals(item.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                return item.Value;
            }
        }
        return null;
    }

    public bool Contains(string name) => Get(name) is not null;

    public void Remove(string name) =>
        _items.RemoveAll(i => string.Equals(i.Key, name, StringComparison.OrdinalIgnoreCase));

    // Replace-or-add, keeping the header's original position and casing.
    public void Set(string name, string value)
    {
        int index = _items.FindIndex(i => string.Equals(i.Key, name, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            Add(name, value);
            return;
        }
        _items[index] = new(_items[index].Key, value);
        // Drop any later duplicates so the header has a single value.
        for (int i = _items.Count - 1; i > index; i--)
        {
            if (string.Equals(_items[i].Key, name, StringComparison.OrdinalIgnoreCase))
            {
                _items.RemoveAt(i);
            }
        }
    }

    /// <summary>True if any value of the header contains the comma-separated token (e.g. Connection: close).</summary>
    public bool HasToken(string name, string token)
    {
        foreach (var item in _items)
        {
            if (!string.Equals(item.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var part in item.Value.Split(','))
            {
                // Header values like "gzip;q=1.0" or "chunked" may carry parameters after ';'; compare only the token.
                var t = part.Trim();
                int semi = t.IndexOf(';');
                if (semi >= 0)
                {
                    t = t[..semi].Trim();
                }

                if (string.Equals(t, token, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        return false;
    }

    public HeaderList Clone()
    {
        var copy = new HeaderList();
        copy._items.AddRange(_items);
        return copy;
    }

    public void AppendTo(StringBuilder sb)
    {
        foreach (var item in _items)
        {
            sb.Append(item.Key).Append(": ").Append(item.Value).Append("\r\n");
        }
    }

    public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => _items.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
