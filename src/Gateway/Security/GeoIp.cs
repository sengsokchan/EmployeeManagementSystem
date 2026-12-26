using System.Net;
using System.Net.Sockets;
using System.Numerics;

namespace HrPlatform.Gateway.Security;

/// <summary>
/// Finds the country of an IP address in a local CSV file ("first address,last address,country code", the format of the
/// free DB-IP country database). Nothing is sent to an outside service. Without the file every country is "Unknown".
/// </summary>
public sealed class GeoIp
{
    public const string Unknown = "Unknown";
    public const string Private = "Private";

    private readonly Ranges<uint> _v4 = new();
    private readonly Ranges<UInt128> _v6 = new();

    public GeoIp(TextReader? csv)
    {
        while (csv?.ReadLine() is { } line)
        {
            var parts = line.Split(',');
            if (parts.Length < 3 || !IPAddress.TryParse(parts[0].Trim('"'), out var first) || !IPAddress.TryParse(parts[1].Trim('"'), out var last)) continue;
            var country = parts[2].Trim().Trim('"');
            if (country.Length != 2 || country == "ZZ" || first.AddressFamily != last.AddressFamily) continue;
            country = string.Intern(country);
            if (first.AddressFamily == AddressFamily.InterNetwork) _v4.Add((uint)Number(first), (uint)Number(last), country);
            else _v6.Add(Number(first), Number(last), country);
        }
        _v4.Sort();
        _v6.Sort();
    }

    public bool Loaded => _v4.Count + _v6.Count > 0;

    public static GeoIp Load(string? path, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            logger.LogWarning("No country file (Security:GeoFile): countries are shown as {Unknown}", Unknown);
            return new GeoIp(null);
        }
        using var reader = File.OpenText(path);
        var geo = new GeoIp(reader);
        logger.LogInformation("Country file loaded: {V4} IPv4 and {V6} IPv6 ranges", geo._v4.Count, geo._v6.Count);
        return geo;
    }

    public string Country(string address)
    {
        if (!IPAddress.TryParse(address, out var ip)) return Unknown;
        if (IsPrivate(ip)) return Private;
        return (ip.AddressFamily == AddressFamily.InterNetwork ? _v4.Find((uint)Number(ip)) : _v6.Find(Number(ip))) ?? Unknown;
    }

    /// <summary>One spelling per address, so ::ffff:1.2.3.4 and 1.2.3.4 are the same visitor.</summary>
    public static string Normalize(IPAddress? ip)
    {
        if (ip is null) return "unknown";
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        return ip.AddressFamily == AddressFamily.InterNetworkV6 ? new IPAddress(ip.GetAddressBytes()).ToString() : ip.ToString();
    }

    public static bool IsPrivate(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return true;
        var b = ip.GetAddressBytes();
        return ip.AddressFamily == AddressFamily.InterNetwork
            ? b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254)
            : ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal;
    }

    private static UInt128 Number(IPAddress ip)
    {
        UInt128 value = 0;
        foreach (var part in ip.GetAddressBytes()) value = (value << 8) | part;
        return value;
    }

    private sealed class Ranges<T> where T : struct, IBinaryInteger<T>
    {
        private readonly List<(T First, T Last, string Country)> _items = [];
        public int Count => _items.Count;
        public void Add(T first, T last, string country) => _items.Add((first, last, country));
        public void Sort() => _items.Sort((a, b) => a.First.CompareTo(b.First));

        public string? Find(T value)
        {
            int low = 0, high = _items.Count - 1;
            while (low <= high)
            {
                var middle = (low + high) / 2;
                if (value < _items[middle].First) high = middle - 1;
                else if (value > _items[middle].Last) low = middle + 1;
                else return _items[middle].Country;
            }
            return null;
        }
    }
}
