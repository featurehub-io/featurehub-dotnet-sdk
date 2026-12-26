using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace FeatureHubSDK
{
  /// <summary>
  /// An IPv4 block, read as the netmask npm package 2.0.2 reads one: CIDR or dotted mask, with decimal, octal and hex
  /// parts. An address alone is a /32.
  /// </summary>
  internal sealed class Netmask
  {
    private static readonly Regex LeadingInt = new Regex(@"\A\s*([+-]?[0-9]+)", RegexOptions.CultureInvariant);

    private readonly uint _net;
    private readonly uint _mask;

    private Netmask(uint net, uint mask)
    {
      _net = net;
      _mask = mask;
    }

    /// <summary>
    /// The block, or null if it is not one (an IPv6 address, for example).
    /// </summary>
    public static Netmask TryParse(string text)
    {
      var parts = text.Split('/');
      var mask = uint.MaxValue;

      if (parts.Length > 1 && parts[1] != "")
      {
        if (parts[1].Contains("."))
        {
          if (!TryAddress(parts[1], out mask)) return null;
          // the ones must all come first
          var zeros = ~mask;
          if ((zeros & (zeros + 1)) != 0) return null;
        }
        else
        {
          var m = LeadingInt.Match(parts[1]);
          if (!m.Success ||
              !int.TryParse(m.Groups[1].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var bits) ||
              bits < 0 || bits > 32)
          {
            return null;
          }

          mask = bits == 0 ? 0 : uint.MaxValue << (32 - bits);
        }
      }

      return TryAddress(parts[0], out var net) ? new Netmask(net & mask, mask) : null;
    }

    /// <summary>
    /// Is all of the other block within this one?
    /// </summary>
    public bool Contains(Netmask other) => (other._net & _mask) == _net && ((other._net | ~other._mask) & _mask) == _net;

    private static bool TryAddress(string text, out uint address)
    {
      address = 0;
      var parts = new List<uint>();
      foreach (var part in text.Split('.'))
      {
        if (!TryPart(part, out var value)) return false;
        parts.Add(value);
      }

      if (parts.Count > 4) return false;

      // the last part fills the bytes that are left: 10.1 is 10.0.0.1
      for (var i = 0; i < parts.Count - 1; i++)
      {
        if (parts[i] > 0xff) return false;
        address |= parts[i] << (24 - 8 * i);
      }

      var last = parts[parts.Count - 1];
      if (last > uint.MaxValue >> (8 * (parts.Count - 1))) return false;
      address |= last;
      return true;
    }

    private static bool TryPart(string part, out uint value)
    {
      value = 0;
      var radix = 10;
      var start = 0;
      if (part.Length > 1 && part[0] == '0')
      {
        var hex = part[1] == 'x' || part[1] == 'X';
        radix = hex ? 16 : 8;
        start = hex ? 2 : 1;
      }

      if (start >= part.Length) return false;

      ulong total = 0;
      for (var i = start; i < part.Length; i++)
      {
        var c = part[i];
        var digit = c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : c >= 'A' && c <= 'F' ? c - 'A' + 10 : 99;
        if (digit >= radix) return false;
        total = total * (ulong) radix + (ulong) digit;
        if (total > uint.MaxValue) return false;
      }

      value = (uint) total;
      return true;
    }
  }
}
