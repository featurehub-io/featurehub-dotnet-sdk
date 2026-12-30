using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;

namespace FeatureHubSDK
{
  /// <summary>
  /// A SemVer 2.0.0 version. A missing minor or patch is 0, and a leading v is allowed.
  /// </summary>
  internal sealed class SemVer : IComparable<SemVer>
  {
    private const int MaxLength = 256;
    private static readonly BigInteger MaxSafeInteger = new BigInteger(9007199254740991);

    private static readonly Regex Lenient = new Regex(
      @"\Av?(0|[1-9][0-9]*)(?:\.(0|[1-9][0-9]*)(?:\.(0|[1-9][0-9]*)(-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?(\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?)?)?\z",
      RegexOptions.CultureInvariant);

    public readonly BigInteger Major;
    public readonly BigInteger Minor;
    public readonly BigInteger Patch;
    private readonly string[] _prerelease;

    private SemVer(BigInteger major, BigInteger minor, BigInteger patch, string[] prerelease)
    {
      Major = major;
      Minor = minor;
      Patch = patch;
      _prerelease = prerelease;
    }

    public bool IsPrerelease => _prerelease.Length > 0;

    /// <summary>
    /// A version with all three parts, or null.
    /// </summary>
    public static SemVer Strict(string text)
    {
      if (text.Length > MaxLength) return null;
      var m = SemVerRange.Full.Match(text.Trim());
      if (!m.Success) return null;

      var parts = Enumerable.Range(1, 3)
        .Select(i => BigInteger.Parse(m.Groups[i].Value, CultureInfo.InvariantCulture)).ToArray();
      if (parts.Any(p => p > MaxSafeInteger)) return null;

      return new SemVer(parts[0], parts[1], parts[2],
        m.Groups[4].Success ? m.Groups[4].Value.Split('.') : Array.Empty<string>());
    }

    public static SemVer TryParse(string text)
    {
      if (text == null || text.Length > MaxLength) return null;
      var m = Lenient.Match(text);
      if (!m.Success) return null;

      string Part(int i) => m.Groups[i].Success ? m.Groups[i].Value : "0";
      return Strict($"{Part(1)}.{Part(2)}.{Part(3)}{m.Groups[4].Value}{m.Groups[5].Value}");
    }

    public int CompareTo(SemVer other)
    {
      var c = Major.CompareTo(other.Major);
      if (c == 0) c = Minor.CompareTo(other.Minor);
      if (c == 0) c = Patch.CompareTo(other.Patch);
      if (c != 0) return c;

      // a pre-release is lower than its release
      if (IsPrerelease != other.IsPrerelease) return IsPrerelease ? -1 : 1;

      for (var i = 0; i < Math.Min(_prerelease.Length, other._prerelease.Length); i++)
      {
        c = CompareIdentifiers(_prerelease[i], other._prerelease[i]);
        if (c != 0) return c;
      }

      return _prerelease.Length.CompareTo(other._prerelease.Length);
    }

    private static int CompareIdentifiers(string a, string b)
    {
      var aIsNumber = a.All(c => c >= '0' && c <= '9');
      var bIsNumber = b.All(c => c >= '0' && c <= '9');
      if (aIsNumber && bIsNumber)
      {
        return BigInteger.Parse(a, CultureInfo.InvariantCulture)
          .CompareTo(BigInteger.Parse(b, CultureInfo.InvariantCulture));
      }

      if (aIsNumber != bIsNumber) return aIsNumber ? -1 : 1;
      return string.CompareOrdinal(a, b);
    }

    public override string ToString() =>
      $"{Major}.{Minor}.{Patch}{(IsPrerelease ? "-" + string.Join(".", _prerelease) : "")}";
  }

  /// <summary>
  /// A node-semver 7 range with its default options. This follows node-semver's own regular expressions and rewriting
  /// steps, so that a range means here exactly what it means there.
  /// </summary>
  internal sealed class SemVerRange
  {
    private const string Num = "0|[1-9][0-9]*";
    private const string NonNum = "[0-9]*[a-zA-Z-][a-zA-Z0-9-]*";
    private const string Pre = "(?:-((?:" + NonNum + "|" + Num + ")(?:\\.(?:" + NonNum + "|" + Num + "))*))";
    private const string PreLoose = "(?:-?((?:" + NonNum + "|[0-9]+)(?:\\.(?:" + NonNum + "|[0-9]+))*))";
    private const string Build = "(?:\\+([a-zA-Z0-9-]+(?:\\.[a-zA-Z0-9-]+)*))";
    private const string FullPlain = "v?(" + Num + ")\\.(" + Num + ")\\.(" + Num + ")" + Pre + "?" + Build + "?";
    private const string LoosePlain = "[v=\\s]*([0-9]+)\\.([0-9]+)\\.([0-9]+)" + PreLoose + "?" + Build + "?";
    private const string GtLt = "((?:<|>)?=?)";
    private const string X = Num + "|x|X|\\*";
    private const string XPlain =
      "[v=\\s]*(" + X + ")(?:\\.(" + X + ")(?:\\.(" + X + ")(?:" + Pre + ")?" + Build + "?)?)?";

    internal static readonly Regex Full = Make("\\A" + FullPlain + "\\z");
    private static readonly Regex BuildRe = Make(Build);
    private static readonly Regex XRange = Make("\\A" + GtLt + "\\s*" + XPlain + "\\z");
    private static readonly Regex TildeTrim = Make("(\\s*)~>?\\s+");
    private static readonly Regex Tilde = Make("\\A~>?" + XPlain + "\\z");
    private static readonly Regex CaretTrim = Make("(\\s*)\\^\\s+");
    private static readonly Regex Caret = Make("\\A\\^" + XPlain + "\\z");
    private static readonly Regex ComparatorRe = Make("\\A" + GtLt + "\\s*(" + FullPlain + ")\\z|\\A\\z");
    private static readonly Regex ComparatorTrim = Make("(\\s*)" + GtLt + "\\s*(" + LoosePlain + "|" + XPlain + ")");
    private static readonly Regex Hyphen = Make("\\A\\s*(" + XPlain + ")\\s+-\\s+(" + XPlain + ")\\s*\\z");
    private static readonly Regex Star = Make("(<|>)?=?\\s*\\*");
    private static readonly Regex Gte0 = Make("\\A\\s*>=\\s*0\\.0\\.0\\s*\\z");
    private static readonly Regex Whitespace = Make("\\s+");

    private readonly List<List<Comparator>> _sets;

    private SemVerRange(List<List<Comparator>> sets)
    {
      _sets = sets;
    }

    private static Regex Make(string pattern) => new Regex(pattern, RegexOptions.CultureInvariant);

    /// <summary>
    /// The range, or null if it is not one.
    /// </summary>
    public static SemVerRange TryParse(string range)
    {
      var sets = new List<List<Comparator>>();
      foreach (var part in Whitespace.Replace(range.Trim(), " ").Split(new[] {"||"}, StringSplitOptions.None))
      {
        var set = ParseSet(part.Trim());
        if (set == null) return null;
        if (set.Count > 0) sets.Add(set);
      }

      // if one of them is any version then that is the whole range, and it has no pre-releases
      var any = sets.Find(set => set.All(c => c.Version == null));
      if (any != null) sets = new List<List<Comparator>> {any};

      return sets.Count == 0 ? null : new SemVerRange(sets);
    }

    public bool Includes(SemVer version) => _sets.Any(set => Matches(set, version));

    private static bool Matches(List<Comparator> set, SemVer version)
    {
      if (!set.All(c => c.Test(version))) return false;

      // a pre-release needs a comparator that names a pre-release of the same version
      return !version.IsPrerelease || set.Any(c =>
        c.Version != null && c.Version.IsPrerelease && c.Version.Major == version.Major &&
        c.Version.Minor == version.Minor && c.Version.Patch == version.Patch);
    }

    private static List<Comparator> ParseSet(string range)
    {
      range = Hyphen.Replace(range, HyphenReplace);
      range = ComparatorTrim.Replace(range, "$1$2$3");
      range = TildeTrim.Replace(range, "$1~");
      range = CaretTrim.Replace(range, "$1^");

      var comparators = new List<Comparator>();
      foreach (var text in Whitespace.Split(string.Join(" ", range.Split(' ').Select(ParseComparator))))
      {
        var comparator = Comparator.TryParse(Gte0.Replace(text.Trim(), ""));
        if (comparator == null) return null;
        comparators.Add(comparator);
      }

      return comparators;
    }

    private static string ParseComparator(string comp)
    {
      comp = BuildRe.Replace(comp, "", 1);
      comp = EachWord(comp.Trim(), ReplaceCaret);
      comp = EachWord(comp.Trim(), ReplaceTilde);
      comp = EachWord(comp, c => XRange.Replace(c.Trim(), ReplaceXRange));
      return Star.Replace(comp.Trim(), "", 1);
    }

    private static string EachWord(string comp, Func<string, string> replace) =>
      string.Join(" ", Whitespace.Split(comp).Select(replace));

    private static bool IsX(string id) => string.IsNullOrEmpty(id) || id == "x" || id == "X" || id == "*";

    private static string Inc(string n) =>
      (BigInteger.Parse(n, CultureInfo.InvariantCulture) + 1).ToString(CultureInfo.InvariantCulture);

    private static string ReplaceTilde(string comp) => Tilde.Replace(comp, m =>
    {
      string maj = m.Groups[1].Value, min = m.Groups[2].Value, pat = m.Groups[3].Value, pre = m.Groups[4].Value;
      if (IsX(maj)) return "";
      if (IsX(min)) return $">={maj}.0.0 <{Inc(maj)}.0.0-0";
      if (IsX(pat)) return $">={maj}.{min}.0 <{maj}.{Inc(min)}.0-0";
      return $">={maj}.{min}.{pat}{(pre == "" ? "" : "-" + pre)} <{maj}.{Inc(min)}.0-0";
    });

    private static string ReplaceCaret(string comp) => Caret.Replace(comp, m =>
    {
      string maj = m.Groups[1].Value, min = m.Groups[2].Value, pat = m.Groups[3].Value, pre = m.Groups[4].Value;
      if (IsX(maj)) return "";
      if (IsX(min)) return $">={maj}.0.0 <{Inc(maj)}.0.0-0";
      if (IsX(pat))
      {
        return maj == "0" ? $">={maj}.{min}.0 <{maj}.{Inc(min)}.0-0" : $">={maj}.{min}.0 <{Inc(maj)}.0.0-0";
      }

      var from = $">={maj}.{min}.{pat}{(pre == "" ? "" : "-" + pre)}";
      if (maj != "0") return $"{from} <{Inc(maj)}.0.0-0";
      return min == "0" ? $"{from} <{maj}.{min}.{Inc(pat)}-0" : $"{from} <{maj}.{Inc(min)}.0-0";
    });

    private static string ReplaceXRange(Match m)
    {
      string op = m.Groups[1].Value, maj = m.Groups[2].Value, min = m.Groups[3].Value, pat = m.Groups[4].Value;
      var anyMajor = IsX(maj);
      var anyMinor = anyMajor || IsX(min);
      var anyPatch = anyMinor || IsX(pat);

      if (op == "=" && anyPatch) op = "";
      if (anyMajor) return op == ">" || op == "<" ? "<0.0.0-0" : "*";

      if (op != "" && anyPatch)
      {
        if (anyMinor) min = "0";

        if (op == ">" || op == "<=")
        {
          // more than 1.x is 2.0.0 or more, and 1.x or less is less than 2.0.0
          op = op == ">" ? ">=" : "<";
          if (anyMinor) maj = Inc(maj);
          else min = Inc(min);
        }

        return $"{op}{maj}.{min}.0{(op == "<" ? "-0" : "")}";
      }

      if (anyMinor) return $">={maj}.0.0 <{Inc(maj)}.0.0-0";
      return anyPatch ? $">={maj}.{min}.0 <{maj}.{Inc(min)}.0-0" : m.Value;
    }

    private static string HyphenReplace(Match m)
    {
      string G(int i) => m.Groups[i].Value;

      // the groups of each side are the whole version, major, minor, patch, pre-release and build
      var from = IsX(G(2)) ? "" : IsX(G(3)) ? $">={G(2)}.0.0" : IsX(G(4)) ? $">={G(2)}.{G(3)}.0" : $">={G(1)}";
      var to = IsX(G(8)) ? ""
        : IsX(G(9)) ? $"<{Inc(G(8))}.0.0-0"
        : IsX(G(10)) ? $"<{G(8)}.{Inc(G(9))}.0-0"
        : G(11) != "" ? $"<={G(8)}.{G(9)}.{G(10)}-{G(11)}"
        : $"<={G(7)}";
      return $"{from} {to}".Trim();
    }

    private sealed class Comparator
    {
      private readonly string _operator;
      public readonly SemVer Version; // null: any version

      private Comparator(string op, SemVer version)
      {
        _operator = op;
        Version = version;
      }

      public static Comparator TryParse(string text)
      {
        var m = ComparatorRe.Match(text);
        if (!m.Success) return null;
        if (!m.Groups[2].Success) return new Comparator("", null);
        var version = SemVer.Strict(m.Groups[2].Value);
        return version == null ? null : new Comparator(m.Groups[1].Value, version);
      }

      public bool Test(SemVer version)
      {
        if (Version == null) return true;
        var c = version.CompareTo(Version);
        switch (_operator)
        {
          case ">": return c > 0;
          case ">=": return c >= 0;
          case "<": return c < 0;
          case "<=": return c <= 0;
          default: return c == 0;
        }
      }
    }
  }
}
