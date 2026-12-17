using System.Text;
using System.Xml.Linq;

namespace RevaApim.Harness;

// API Management accepts policy expressions written raw inside attributes and
// element text ("@(...)" and "@{...}"), quotes and "&&" included, which plain
// XML does not. This turns that form into well-formed XML the same way: each
// expression is found by bracket matching (skipping C# string and char
// literals) and XML-escaped.
public static class PolicyText
{
    public static XElement Parse(string raw, IReadOnlyDictionary<string, string> namedValues)
    {
        var substituted = SubstituteNamedValues(raw, namedValues);
        return XElement.Parse(EscapeExpressions(substituted), LoadOptions.PreserveWhitespace);
    }

    public static string SubstituteNamedValues(string raw, IReadOnlyDictionary<string, string> namedValues)
    {
        var sb = new StringBuilder();
        int i = 0;
        while (i < raw.Length)
        {
            int open = raw.IndexOf("{{", i, StringComparison.Ordinal);
            if (open < 0) { sb.Append(raw, i, raw.Length - i); break; }
            int close = raw.IndexOf("}}", open + 2, StringComparison.Ordinal);
            if (close < 0) { throw new FormatException("unclosed {{ at " + open); }
            string name = raw.Substring(open + 2, close - open - 2);
            if (!namedValues.TryGetValue(name, out var value))
            {
                throw new KeyNotFoundException("named value '" + name + "' is not defined");
            }
            sb.Append(raw, i, open - i).Append(value);
            i = close + 2;
        }
        return sb.ToString();
    }

    public static string EscapeExpressions(string raw)
    {
        var sb = new StringBuilder();
        int i = 0;
        while (i < raw.Length)
        {
            if (raw[i] == '<' && string.CompareOrdinal(raw, i, "<!--", 0, 4) == 0)
            {
                int end = raw.IndexOf("-->", i, StringComparison.Ordinal);
                if (end < 0) { throw new FormatException("unclosed comment"); }
                sb.Append(raw, i, end + 3 - i);
                i = end + 3;
                continue;
            }
            if (raw[i] == '@' && i + 1 < raw.Length && (raw[i + 1] == '(' || raw[i + 1] == '{'))
            {
                int end = MatchExpression(raw, i + 1);
                string expr = raw.Substring(i, end - i + 1);
                sb.Append(System.Security.SecurityElement.Escape(expr));
                i = end + 1;
                continue;
            }
            sb.Append(raw[i]);
            i++;
        }
        return sb.ToString();
    }

    // Index of the bracket that closes the one at `start`.
    public static int MatchExpression(string s, int start)
    {
        var stack = new Stack<char>();
        int i = start;
        while (i < s.Length)
        {
            char c = s[i];
            if (c == '@' && i + 1 < s.Length && s[i + 1] == '"')
            {
                i += 2;
                while (i < s.Length)
                {
                    if (s[i] == '"' && i + 1 < s.Length && s[i + 1] == '"') { i += 2; continue; }
                    if (s[i] == '"') { break; }
                    i++;
                }
            }
            else if (c == '"' || c == '\'')
            {
                char q = c;
                i++;
                while (i < s.Length && s[i] != q)
                {
                    if (s[i] == '\\') { i++; }
                    i++;
                }
            }
            else if (c == '/' && i + 1 < s.Length && s[i + 1] == '*')
            {
                int end = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0) { throw new FormatException("unclosed comment at " + i); }
                i = end + 1;
            }
            else if (c == '/' && i + 1 < s.Length && s[i + 1] == '/')
            {
                while (i < s.Length && s[i] != '\n') { i++; }
            }
            else if (c == '(' || c == '{' || c == '[')
            {
                stack.Push(c);
            }
            else if (c == ')' || c == '}' || c == ']')
            {
                char o = stack.Pop();
                if ((c == ')' && o != '(') || (c == '}' && o != '{') || (c == ']' && o != '['))
                {
                    throw new FormatException("mismatched '" + c + "' at " + i);
                }
                if (stack.Count == 0) { return i; }
            }
            i++;
        }
        throw new FormatException("unclosed expression at " + start);
    }

    public static bool IsExpression(string value)
    {
        var t = value.Trim();
        return (t.StartsWith("@(") && t.EndsWith(")")) || (t.StartsWith("@{") && t.EndsWith("}"));
    }

    // Every expression in a policy document, in document order.
    public static IEnumerable<string> Expressions(XElement root)
    {
        foreach (var el in root.DescendantsAndSelf())
        {
            foreach (var a in el.Attributes())
            {
                if (IsExpression(a.Value)) { yield return a.Value.Trim(); }
            }
            if (!el.HasElements && IsExpression(el.Value)) { yield return el.Value.Trim(); }
        }
    }
}
