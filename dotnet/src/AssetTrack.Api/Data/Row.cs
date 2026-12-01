using System.Reflection;
using System.Text.RegularExpressions;

namespace AssetTrack.Api.Data;

/// <summary>row(obj) of the Python server: every column as snake_case, secrets left out, has_password flag. Developed by RYZ Systems</summary>
public static class Row
{
    static readonly Dictionary<Type, PropertyInfo[]> Cache = new();

    public static string Snake(string n) => Regex.Replace(n, "(?<=[a-z0-9])([A-Z])", "_$1").ToLowerInvariant();

    static PropertyInfo[] Cols(Type t)
    {
        lock (Cache)
            return Cache.TryGetValue(t, out var c) ? c : Cache[t] = t.GetProperties()
                .Where(p => p.CanWrite && (p.PropertyType.IsValueType || p.PropertyType == typeof(string))).ToArray();
    }

    public static Dictionary<string, object?> Of(object o)
    {
        var d = new Dictionary<string, object?>();
        foreach (var p in Cols(o.GetType()))
        {
            if (p.GetCustomAttribute<SecretAttribute>() != null)
            {
                if (p.Name == "GcsPassword") d["has_password"] = !string.IsNullOrEmpty(p.GetValue(o) as string);
                continue;
            }
            var v = p.GetValue(o);
            d[Snake(p.Name)] = v is DateTime dt ? dt.ToString("yyyy-MM-ddTHH:mm:ss.ffffff") : v;
        }
        return d;
    }
}
