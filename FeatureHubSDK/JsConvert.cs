using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace FeatureHubSDK
{
  /// <summary>
  /// The conversions every FeatureHub SDK shares, which are JavaScript's (rollout-strategies.yaml js_conversions).
  /// </summary>
  internal static class JsConvert
  {
    private static readonly Regex StrictNumberPattern =
      new Regex(@"\A[+-]?[0-9]+(\.[0-9]+)?\z", RegexOptions.CultureInvariant);

    private static readonly Regex IsoDateTimePattern = new Regex(
      @"\A([0-9]{4})-([0-9]{2})-([0-9]{2})(T([0-9]{2}):([0-9]{2})(:([0-9]{2})(\.[0-9]+)?)?(Z|[+-][0-9]{2}:?[0-9]{2})?)?\z",
      RegexOptions.CultureInvariant);

    public static bool IsNumber(object value) =>
      value is double || value is long || value is int || value is float || value is decimal || value is short ||
      value is byte || value is uint || value is ulong || value is ushort || value is sbyte ||
      value is System.Numerics.BigInteger;

    public static bool IsPrimitive(object value) =>
      value is string || value is bool || value is DateTime || value is DateTimeOffset || value is char ||
      value is Guid || value is Enum || IsNumber(value);

    /// <summary>
    /// A value as it is sent and compared: numbers as JavaScript writes them, date-times in UTC to the second.
    /// </summary>
    public static string ToWire(object value)
    {
      switch (value)
      {
        case null: return null;
        case string s: return s;
        case bool b: return b ? "true" : "false";
        case double d: return NumberToString(d);
        case float f: return NumberToString(double.Parse(f.ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture));
        case decimal m: return NumberToString((double) m);
        case DateTime dt: return DateTimeToString(ToUtc(dt));
        case DateTimeOffset dto: return DateTimeToString(dto.UtcDateTime);
        case IFormattable formattable: return formattable.ToString(null, CultureInfo.InvariantCulture);
        default: return value.ToString();
      }
    }

    /// <summary>
    /// JavaScript's String(n).
    /// </summary>
    public static string NumberToString(double d)
    {
      if (double.IsNaN(d)) return "NaN";
      if (double.IsInfinity(d)) return d > 0 ? "Infinity" : "-Infinity";
      if (d == 0) return "0";

      var text = Math.Abs(d).ToString("R", CultureInfo.InvariantCulture);
      var exponent = 0;
      var e = text.IndexOf('E');
      if (e >= 0)
      {
        exponent = int.Parse(text.Substring(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        text = text.Substring(0, e);
      }

      var dot = text.IndexOf('.');
      // the value is 0.<digits> * 10^point
      var point = (dot < 0 ? text.Length : dot) + exponent;
      var digits = dot < 0 ? text : text.Remove(dot, 1);
      var trimmed = digits.TrimStart('0');
      point -= digits.Length - trimmed.Length;
      digits = trimmed.TrimEnd('0');

      var result = new StringBuilder(d < 0 ? "-" : "");
      if (digits.Length <= point && point <= 21)
      {
        result.Append(digits).Append('0', point - digits.Length);
      }
      else if (0 < point && point <= 21)
      {
        result.Append(digits, 0, point).Append('.').Append(digits, point, digits.Length - point);
      }
      else if (-6 < point && point <= 0)
      {
        result.Append("0.").Append('0', -point).Append(digits);
      }
      else
      {
        result.Append(digits[0]);
        if (digits.Length > 1)
        {
          result.Append('.').Append(digits, 1, digits.Length - 1);
        }

        result.Append('e').Append(point > 0 ? "+" : "-").Append(Math.Abs(point - 1).ToString(CultureInfo.InvariantCulture));
      }

      return result.ToString();
    }

    /// <summary>
    /// A finite number, or a string that is exactly a decimal number; null for anything else.
    /// </summary>
    public static double? StrictNumber(object value)
    {
      double number;
      if (value is string s)
      {
        if (!StrictNumberPattern.IsMatch(s) ||
            !double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out number))
        {
          return null;
        }
      }
      else if (value is System.Numerics.BigInteger big)
      {
        number = (double) big;
      }
      else if (IsNumber(value))
      {
        number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
      }
      else
      {
        return null;
      }

      return double.IsNaN(number) || double.IsInfinity(number) ? (double?) null : number;
    }

    /// <summary>
    /// Parses an ISO-8601 date or date-time: one without an offset is UTC, never local time. Null if it is not one.
    /// </summary>
    public static DateTime? ParseIsoDateTime(string value)
    {
      if (value == null) return null;

      var match = IsoDateTimePattern.Match(value.Trim().ToUpperInvariant());
      if (!match.Success) return null;

      int Part(int group) => match.Groups[group].Success
        ? int.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture)
        : 0;

      try
      {
        var result = new DateTime(Part(1), Part(2), Part(3), Part(5), Part(6), Part(8), DateTimeKind.Utc);
        var offset = match.Groups[10].Value;
        if (offset.Length > 1)
        {
          var time = offset.Substring(1).Replace(":", "");
          var hours = int.Parse(time.Substring(0, 2), CultureInfo.InvariantCulture);
          var minutes = int.Parse(time.Substring(2), CultureInfo.InvariantCulture);
          if (hours > 23 || minutes > 59) return null;
          result = result.AddMinutes((offset[0] == '-' ? 1 : -1) * (hours * 60 + minutes));
        }

        return result;
      }
      catch (ArgumentOutOfRangeException)
      {
        return null; // the 13th month, for example
      }
    }

    public static string DateToString(DateTime utc) => utc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static string DateTimeToString(DateTime utc) =>
      utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>
    /// A date-time that does not say it is local is UTC.
    /// </summary>
    private static DateTime ToUtc(DateTime value) =>
      value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);

    public static bool? ToBool(object value)
    {
      if (value is bool b) return b;
      if (!(value is string s)) return null;
      if (string.Equals(s, "true", StringComparison.OrdinalIgnoreCase)) return true;
      return string.Equals(s, "false", StringComparison.OrdinalIgnoreCase) ? false : (bool?) null;
    }
  }

  /// <summary>
  /// JavaScript regular expressions, searched for anywhere in the text. The patterns come from FeatureHub, and mean
  /// what they mean in every other SDK, so the few constructs .NET reads differently (\d, \w, \b, ., $ and escapes
  /// JavaScript does not have) are rewritten.
  /// </summary>
  internal static class JsRegex
  {
    private const string Word = "[a-zA-Z0-9_]";
    // .NET's \s has \x85, and not \ufeff
    private const string Space = "\\t-\\r \\xa0\\u1680\\u2000-\\u200a\\u2028\\u2029\\u202f\\u205f\\u3000\\ufeff";
    private const string NotSpace = "\\x00-\\x08\\x0e-\\x1f!-\\x9f\\xa1-\\u167f\\u1681-\\u1fff\\u200b-\\u2027\\u202a-\\u202e\\u2030-\\u205e\\u2060-\\u2fff\\u3001-\\ufefe\\uff00-\\uffff";
    private const int MaxCached = 1000;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);
    private static readonly ConcurrentDictionary<string, Regex> Cache = new ConcurrentDictionary<string, Regex>();

    public static bool IsMatch(string text, string pattern)
    {
      if (!Cache.TryGetValue(pattern, out var regex))
      {
        try
        {
          regex = new Regex(Translate(pattern), RegexOptions.CultureInvariant, Timeout);
        }
        catch (ArgumentException)
        {
          regex = null; // an invalid pattern never matches
        }

        if (Cache.Count >= MaxCached) Cache.Clear();
        Cache[pattern] = regex;
      }

      try
      {
        return regex != null && regex.IsMatch(text);
      }
      catch (RegexMatchTimeoutException)
      {
        Log.Warn(typeof(JsRegex), "featurehub: a rollout strategy's pattern took too long, and is treated as not matching");
        return false;
      }
    }

    internal static string Translate(string pattern)
    {
      var result = new StringBuilder(pattern.Length + 16);
      var hasNames = HasNamedGroups(pattern);

      for (var i = 0; i < pattern.Length; i++)
      {
        var c = pattern[i];

        if (c == '\\' && i + 1 < pattern.Length)
        {
          var escaped = pattern[++i];
          if (escaped == 'x' && !HasHex(pattern, i + 1, 2) || escaped == 'u' && !HasHex(pattern, i + 1, 4)) result.Append(escaped);
          else if (escaped != 'k') Escape(result, escaped);
          else if (!hasNames) result.Append('k'); // it only means something where a group has a name
          else if (i + 2 < pattern.Length && pattern[i + 1] == '<' && IsNameStart(pattern[i + 2])) result.Append("\\k");
          else throw new ArgumentException("a reference to a group has no name");
        }
        else if (c == '[')
        {
          if (string.CompareOrdinal(pattern, i, "[]", 0, 2) == 0)
          {
            result.Append("(?!)");
            i++;
          }
          else if (string.CompareOrdinal(pattern, i, "[^]", 0, 3) == 0)
          {
            result.Append("[\\s\\S]");
            i += 2;
          }
          else
          {
            i = Class(result, pattern, i + 1);
          }
        }
        else if (c == '.')
        {
          result.Append("[^\\n\\r\\u2028\\u2029]");
        }
        else if (c == '$')
        {
          result.Append("\\z");
        }
        else if (c == '(' && i + 1 < pattern.Length && pattern[i + 1] == '?' && !IsJsGroup(pattern, i + 2))
        {
          throw new ArgumentException("not a JavaScript group");
        }
        else
        {
          result.Append(c);
        }
      }

      return result.ToString();
    }

    private static bool HasHex(string pattern, int at, int digits) =>
      at + digits <= pattern.Length && pattern.Skip(at).Take(digits).All(Uri.IsHexDigit);

    private static bool HasNamedGroups(string pattern)
    {
      var inClass = false;
      for (var i = 0; i < pattern.Length; i++)
      {
        var c = pattern[i];
        if (c == '\\') i++;
        else if (inClass) inClass = c != ']';
        else if (c == '[') inClass = true;
        else if (string.CompareOrdinal(pattern, i, "(?<", 0, 3) == 0 && i + 3 < pattern.Length && IsNameStart(pattern[i + 3])) return true;
      }

      return false;
    }

    private static bool IsNameStart(char c) => c == '_' || char.IsLetter(c);

    private static bool IsJsGroup(string pattern, int at)
    {
      if (at >= pattern.Length) return false;
      if (":=!".IndexOf(pattern[at]) >= 0) return true;
      // (?<=, (?<! and (?<name>, but not .NET's balancing groups or numbered names
      return pattern[at] == '<' && at + 1 < pattern.Length &&
             (pattern[at + 1] == '=' || pattern[at + 1] == '!' || IsNameStart(pattern[at + 1]));
    }

    /// <summary>
    /// Translates a class, such as [\w-.], from after its [. A hyphen next to an escape that is itself a class, such as
    /// \w, is only a hyphen.
    /// </summary>
    /// <returns>where its ] is</returns>
    private static int Class(StringBuilder result, string pattern, int at)
    {
      result.Append('[');
      if (at < pattern.Length && pattern[at] == '^')
      {
        result.Append('^');
        at++;
      }

      while (at < pattern.Length && pattern[at] != ']')
      {
        var first = ClassMember(pattern, ref at, out var firstIsClass);
        result.Append(first);
        if (at + 1 >= pattern.Length || pattern[at] != '-' || pattern[at + 1] == ']') continue;

        at++;
        var last = ClassMember(pattern, ref at, out var lastIsClass);
        result.Append(firstIsClass || lastIsClass ? Hyphen : "-").Append(last);
      }

      if (at >= pattern.Length) throw new ArgumentException("the class has no end");
      result.Append(']');
      return at;
    }

    /// <summary>
    /// Translates one character of a class, or an escape, and moves past it.
    /// </summary>
    private static string ClassMember(string pattern, ref int at, out bool isClass)
    {
      isClass = false;
      var c = pattern[at++];
      if (c != '\\') return Literal(c);
      if (at >= pattern.Length) throw new ArgumentException("the class has no end");

      c = pattern[at++];
      isClass = "dDwWsS".IndexOf(c) >= 0;
      switch (c)
      {
        case 'd':
          return "0-9";
        case 'w':
          return "a-zA-Z0-9_";
        case 'D':
          return "\\x00-/:-\\uffff";
        case 'W':
          return "\\x00-/:-@\\[-\\^`{-\\uffff";
        case 's':
          return Space;
        case 'S':
          return NotSpace;
        case 'b':
        case 'f':
        case 'n':
        case 'r':
        case 't':
        case 'v':
          return "\\" + c;
        case 'x':
        case 'u':
          var digits = c == 'x' ? 2 : 4;
          if (!HasHex(pattern, at, digits)) return Literal(c);
          at += digits;
          return "\\" + c + pattern.Substring(at - digits, digits);
        case 'c':
          if (at < pattern.Length && (pattern[at] < 128 && char.IsLetterOrDigit(pattern[at]) || pattern[at] == '_'))
          {
            return Literal((char) (pattern[at++] % 32));
          }

          at--;
          return Literal('\\');
      }

      if (c < '0' || c > '7') return Literal(c);

      // octal, up to \377
      var code = c - '0';
      for (var length = 1; length < 3 && at < pattern.Length && pattern[at] >= '0' && pattern[at] <= '7' && code < 32; length++)
      {
        code = code * 8 + pattern[at++] - '0';
      }

      return Literal((char) code);
    }

    // .NET would not start a range with \-
    private const string Hyphen = "\\x2d";

    private static string Literal(char c) => c == '-' ? Hyphen : "[]^\\".IndexOf(c) >= 0 ? "\\" + c : c.ToString();

    private static void Escape(StringBuilder result, char escaped)
    {
      switch (escaped)
      {
        case 'd':
          result.Append("[0-9]");
          break;
        case 'w':
          result.Append(Word);
          break;
        case 's':
          result.Append($"[{Space}]");
          break;
        case 'S':
          result.Append($"[^{Space}]");
          break;
        case 'D':
          result.Append("[^0-9]");
          break;
        case 'W':
          result.Append("[^a-zA-Z0-9_]");
          break;
        case 'b':
          result.Append($"(?:(?<={Word})(?!{Word})|(?<!{Word})(?={Word}))");
          break;
        case 'B':
          result.Append($"(?:(?<={Word})(?={Word})|(?<!{Word})(?!{Word}))");
          break;
        default:
          // a letter with no meaning in JavaScript is itself, where .NET gives some a meaning (\A, \z, \G) or fails, as
          // it does for _ and other languages' letters
          var literal = (escaped >= 'a' && escaped <= 'z' || escaped >= 'A' && escaped <= 'Z') &&
                        "bfnrtvxuc".IndexOf(escaped) < 0 || escaped == '_' || escaped > 127;
          if (!literal) result.Append('\\');
          result.Append(escaped);
          break;
      }
    }
  }
}
