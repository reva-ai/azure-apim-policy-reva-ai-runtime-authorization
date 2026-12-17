using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using Apim;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace RevaApim.Harness;

// Compiles policy expressions as API Management does: C# 7, one method per
// expression with `context` in scope, and only the .NET types API Management
// allows. A type outside that list fails the build here, as it would fail to
// save in API Management.
public sealed class ExpressionCompiler
{
    // https://learn.microsoft.com/azure/api-management/api-management-policy-expressions#CLRTypes
    // (the subset that matters for this policy; anything else is refused).
    private static readonly HashSet<string> AllowedTypes = new(StringComparer.Ordinal)
    {
        "System.Object", "System.String", "System.Char", "System.Boolean", "System.Byte", "System.SByte",
        "System.Int16", "System.Int32", "System.Int64", "System.UInt16", "System.UInt32", "System.UInt64",
        "System.Single", "System.Double", "System.Decimal", "System.Math", "System.Convert", "System.Guid",
        "System.DateTime", "System.DateTimeOffset", "System.TimeSpan", "System.Uri", "System.UriKind",
        "System.StringComparison", "System.StringComparer", "System.StringSplitOptions", "System.Nullable`1",
        "System.Array", "System.Enum", "System.Exception", "System.Random", "System.BitConverter",
        "System.Collections.Generic.Dictionary`2", "System.Collections.Generic.HashSet`1",
        "System.Collections.Generic.ICollection`1", "System.Collections.Generic.IDictionary`2",
        "System.Collections.Generic.IEnumerable`1", "System.Collections.Generic.IEnumerator`1",
        "System.Collections.Generic.IList`1", "System.Collections.Generic.IReadOnlyCollection`1",
        "System.Collections.Generic.IReadOnlyDictionary`2", "System.Collections.Generic.ISet`1",
        "System.Collections.Generic.KeyValuePair`2", "System.Collections.Generic.List`1",
        "System.Collections.Generic.Queue`1", "System.Collections.Generic.Stack`1",
        "System.Collections.Generic.Dictionary`2+KeyCollection", "System.Collections.Generic.Dictionary`2+ValueCollection",
        "System.Linq.Enumerable",
        "System.Text.Encoding", "System.Text.StringBuilder",
        "System.Text.RegularExpressions.Regex", "System.Text.RegularExpressions.Match",
        "System.Text.RegularExpressions.Group", "System.Text.RegularExpressions.GroupCollection",
        "System.Text.RegularExpressions.Capture", "System.Text.RegularExpressions.MatchCollection",
        "System.Text.RegularExpressions.RegexOptions",
        "Newtonsoft.Json.Formatting", "Newtonsoft.Json.JsonConvert",
        "Newtonsoft.Json.Linq.Extensions", "Newtonsoft.Json.Linq.JArray", "Newtonsoft.Json.Linq.JConstructor",
        "Newtonsoft.Json.Linq.JContainer", "Newtonsoft.Json.Linq.JObject", "Newtonsoft.Json.Linq.JProperty",
        "Newtonsoft.Json.Linq.JRaw", "Newtonsoft.Json.Linq.JToken", "Newtonsoft.Json.Linq.JTokenType",
        "Newtonsoft.Json.Linq.JValue",
    };

    // API Management imports System.Xml and System.Xml.Linq too, so a bare name both
    // define (Formatting) is ambiguous there and must be here.
    private const string Usings =
        "using System;\nusing System.Collections.Generic;\nusing System.Linq;\nusing System.Text;\n" +
        "using System.Text.RegularExpressions;\nusing System.Xml;\nusing System.Xml.Linq;\n" +
        "using Newtonsoft.Json;\nusing Newtonsoft.Json.Linq;\nusing Apim;\n";

    private readonly Dictionary<string, Func<IProxyRequestContext, object>> _compiled = new(StringComparer.Ordinal);

    public Func<IProxyRequestContext, object> Get(string expression)
    {
        if (!_compiled.TryGetValue(expression, out var fn))
        {
            throw new InvalidOperationException("expression was not compiled: " + expression);
        }
        return fn;
    }

    public void Compile(IEnumerable<string> expressions)
    {
        var todo = expressions.Distinct().Where(e => !_compiled.ContainsKey(e)).ToList();
        if (todo.Count == 0) { return; }

        var source = new StringBuilder(Usings);
        source.Append("public static class PolicyExpressions {\n");
        for (int i = 0; i < todo.Count; i++)
        {
            string e = todo[i];
            string inner = e.Substring(2, e.Length - 3);
            source.Append("#line hidden\npublic static object E").Append(i).Append("(IProxyRequestContext context) {\n");
            if (e.StartsWith("@(")) { source.Append("return (").Append(inner).Append(");\n"); }
            else { source.Append(inner).Append("\n"); }
            source.Append("}\n");
        }
        source.Append("}\n");

        var parse = new CSharpParseOptions(LanguageVersion.CSharp7);
        var tree = CSharpSyntaxTree.ParseText(source.ToString(), parse);
        var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(Path.PathSeparator)
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .Append(MetadataReference.CreateFromFile(typeof(Newtonsoft.Json.Linq.JObject).Assembly.Location))
            .Append(MetadataReference.CreateFromFile(typeof(IProxyRequestContext).Assembly.Location));
        var compilation = CSharpCompilation.Create(
            "PolicyExpressions" + Guid.NewGuid().ToString("N"),
            new[] { tree },
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Disable));

        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (errors.Count > 0)
        {
            throw new InvalidOperationException("policy expressions do not compile:\n" + string.Join("\n", errors.Select(d => Describe(d, todo))));
        }

        var problems = CheckAllowedTypes(compilation, tree, todo);
        if (problems.Count > 0)
        {
            throw new InvalidOperationException("policy expressions use types API Management does not allow:\n" + string.Join("\n", problems));
        }

        using var ms = new MemoryStream();
        var emit = compilation.Emit(ms);
        if (!emit.Success) { throw new InvalidOperationException("emit failed"); }
        ms.Position = 0;
        var asm = AssemblyLoadContext.Default.LoadFromStream(ms);
        var type = asm.GetType("PolicyExpressions");
        for (int i = 0; i < todo.Count; i++)
        {
            var mi = type.GetMethod("E" + i, BindingFlags.Public | BindingFlags.Static);
            var del = (Func<IProxyRequestContext, object>)Delegate.CreateDelegate(typeof(Func<IProxyRequestContext, object>), mi);
            _compiled[todo[i]] = del;
        }
    }

    private static string Describe(Diagnostic d, List<string> todo)
    {
        var method = d.Location.SourceTree?.GetRoot().FindNode(d.Location.SourceSpan)
            .AncestorsAndSelf().OfType<MethodDeclarationSyntax>().FirstOrDefault();
        string where = "";
        if (method != null && int.TryParse(method.Identifier.Text.Substring(1), out int idx))
        {
            var e = todo[idx];
            where = " in expression starting: " + Shorten(e);
        }
        return d.GetMessage() + " [" + d.Id + "] at " + d.Location.GetLineSpan().StartLinePosition + where;
    }

    private static string Shorten(string e)
    {
        var one = string.Join(" ", e.Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
        return one.Length > 120 ? one.Substring(0, 120) + "..." : one;
    }

    private static List<string> CheckAllowedTypes(CSharpCompilation compilation, SyntaxTree tree, List<string> todo)
    {
        var model = compilation.GetSemanticModel(tree);
        var problems = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var node in tree.GetRoot().DescendantNodes())
        {
            if (node is LocalFunctionStatementSyntax)
            {
                problems.Add("local functions are not allowed");
                continue;
            }
            if (node is not (IdentifierNameSyntax or GenericNameSyntax or PredefinedTypeSyntax or ObjectCreationExpressionSyntax or ElementAccessExpressionSyntax or CastExpressionSyntax))
            {
                continue;
            }
            if (node.AncestorsAndSelf().OfType<MethodDeclarationSyntax>().FirstOrDefault() == null) { continue; }

            var info = model.GetSymbolInfo(node);
            var symbol = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
            var types = new List<ITypeSymbol>();
            switch (symbol)
            {
                case ITypeSymbol t: types.Add(t); break;
                case IMethodSymbol m:
                    types.Add((m.ReducedFrom ?? m).ContainingType);
                    break;
                case IPropertySymbol p: types.Add(p.ContainingType); break;
                case IFieldSymbol f: types.Add(f.ContainingType); break;
            }
            var typeInfo = model.GetTypeInfo(node).Type;
            if (typeInfo != null) { types.Add(typeInfo); }

            foreach (var t in types)
            {
                foreach (var name in TypeNames(t))
                {
                    if (!Allowed(name)) { problems.Add(name + " (used by '" + node.ToString() + "')"); }
                }
            }
        }
        return problems.ToList();
    }

    private static IEnumerable<string> TypeNames(ITypeSymbol t)
    {
        if (t is IArrayTypeSymbol arr)
        {
            foreach (var n in TypeNames(arr.ElementType)) { yield return n; }
            yield break;
        }
        if (t is INamedTypeSymbol named)
        {
            if (named.IsAnonymousType || named.TypeKind == TypeKind.Error) { yield break; }
            yield return MetadataName(named.OriginalDefinition);
            foreach (var arg in named.TypeArguments)
            {
                foreach (var n in TypeNames(arg)) { yield return n; }
            }
        }
    }

    private static string MetadataName(INamedTypeSymbol t)
    {
        if (t.ContainingType != null) { return MetadataName(t.ContainingType) + "+" + t.MetadataName; }
        var ns = t.ContainingNamespace?.ToDisplayString();
        return string.IsNullOrEmpty(ns) || ns == "<global namespace>" ? t.MetadataName : ns + "." + t.MetadataName;
    }

    private static bool Allowed(string name) =>
        AllowedTypes.Contains(name) || name.StartsWith("Apim.", StringComparison.Ordinal) || name == "PolicyExpressions";
}
