using System.Reflection;
using Newtonsoft.Json.Linq;

namespace RevaApim.Harness;

[AttributeUsage(AttributeTargets.Method)]
public sealed class TestAttribute : Attribute { }

public sealed class AssertionFailed : Exception
{
    public AssertionFailed(string message) : base(message) { }
}

public static class Check
{
    public static void Equal(object expected, object actual, string what = "")
    {
        if (expected is JToken || actual is JToken)
        {
            var e = expected as JToken ?? (expected == null ? JValue.CreateNull() : JToken.FromObject(expected));
            var a = actual as JToken ?? (actual == null ? JValue.CreateNull() : JToken.FromObject(actual));
            if (!JToken.DeepEquals(e, a))
            {
                throw new AssertionFailed(what + ": expected " + e.ToString(Newtonsoft.Json.Formatting.None) + ", got " + a.ToString(Newtonsoft.Json.Formatting.None));
            }
            return;
        }
        if (!Equals(expected, actual))
        {
            throw new AssertionFailed(what + ": expected <" + (expected ?? "null") + ">, got <" + (actual ?? "null") + ">");
        }
    }

    public static void True(bool condition, string what)
    {
        if (!condition) { throw new AssertionFailed(what); }
    }

    public static void Null(object value, string what)
    {
        if (value != null && !(value is JValue v && v.Type == JTokenType.Null))
        {
            throw new AssertionFailed(what + ": expected nothing, got <" + value + ">");
        }
    }
}

public static class Program
{
    public static int Main(string[] args)
    {
        Gateway.PolicyDir = FindPolicyDir();
        string filter = args.Length > 0 ? args[0] : null;
        var tests = typeof(Tests).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.GetCustomAttribute<TestAttribute>() != null)
            .Where(m => filter == null || m.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .OrderBy(m => m.MetadataToken)
            .ToList();

        int failed = 0;
        foreach (var t in tests)
        {
            try
            {
                t.Invoke(null, null);
                Console.WriteLine("ok   " + t.Name);
            }
            catch (TargetInvocationException e)
            {
                failed++;
                var inner = e.InnerException;
                Console.WriteLine("FAIL " + t.Name + ": " + (inner is AssertionFailed ? inner.Message : inner.ToString()));
            }
        }
        Console.WriteLine();
        Console.WriteLine((tests.Count - failed) + " passed, " + failed + " failed");
        return failed == 0 && tests.Count > 0 ? 0 : 1;
    }

    private static string FindPolicyDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "policy", "reva-authorize.xml")))
        {
            dir = dir.Parent;
        }
        if (dir == null) { throw new DirectoryNotFoundException("policy/reva-authorize.xml not found above " + AppContext.BaseDirectory); }
        return Path.Combine(dir.FullName, "policy");
    }
}
