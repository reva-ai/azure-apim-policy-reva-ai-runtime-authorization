using System.Xml.Linq;
using Apim;
using Newtonsoft.Json.Linq;

namespace RevaApim.Harness;

public sealed class OutboundRequest
{
    public string Url { get; set; }
    public string Method { get; set; }
    public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string Body { get; set; }
    public int Timeout { get; set; }
    public JObject Json => string.IsNullOrEmpty(Body) ? null : JObject.Parse(Body);
}

public sealed class ReturnedResponse
{
    public int Status { get; set; }
    public string Reason { get; set; }
    public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string Body { get; set; }
    public JObject Json => string.IsNullOrEmpty(Body) ? null : JObject.Parse(Body);
}

public sealed class TraceRecord
{
    public string Source { get; set; }
    public string Severity { get; set; }
    public string Message { get; set; }
}

// Thrown by a send-request handler to stand for a transport error or timeout.
public sealed class TransportFailure : Exception
{
    public TransportFailure(string message) : base(message) { }
}

// Runs the subset of API Management policies this package uses, with the
// semantics documented for each. Anything else is refused, so a policy that
// starts using a new element fails here until the element is modelled.
public sealed class PolicyEngine
{
    private readonly string _policyDir;
    private readonly IReadOnlyDictionary<string, string> _namedValues;
    private readonly ExpressionCompiler _compiler;
    private readonly Dictionary<string, XElement> _fragments = new(StringComparer.Ordinal);

    public PolicyEngine(string policyDir, IReadOnlyDictionary<string, string> namedValues, ExpressionCompiler compiler)
    {
        _policyDir = policyDir;
        _namedValues = namedValues;
        _compiler = compiler;
    }

    public Func<OutboundRequest, Response> SendRequest { get; set; }
    public List<OutboundRequest> Sent { get; } = new();
    public List<OutboundRequest> SentOneWay { get; } = new();
    public List<TraceRecord> Traces { get; } = new();

    public XElement Fragment(string id)
    {
        if (!_fragments.TryGetValue(id, out var el))
        {
            var raw = File.ReadAllText(Path.Combine(_policyDir, id + ".xml"));
            el = PolicyText.Parse(raw, _namedValues);
            if (el.Name.LocalName != "fragment") { throw new InvalidOperationException(id + " is not a <fragment>"); }
            _compiler.Compile(PolicyText.Expressions(el));
            _fragments[id] = el;
        }
        return el;
    }

    // Runs a section. Returns the response a return-response produced, or null to carry on.
    public ReturnedResponse Run(XElement section, Context ctx, bool outbound)
    {
        foreach (var el in section.Elements())
        {
            var r = Exec(el, ctx, outbound);
            if (r != null) { return r; }
        }
        return null;
    }

    private ReturnedResponse Exec(XElement el, Context ctx, bool outbound)
    {
        switch (el.Name.LocalName)
        {
            case "include-fragment":
                return Run(Fragment(Attr(el, "fragment-id")), ctx, outbound);

            case "set-variable":
            {
                var value = Eval(Attr(el, "value"), ctx);
                CheckVariableType(Attr(el, "name"), value);
                ctx.VariableStore[Attr(el, "name")] = value;
                return null;
            }

            case "choose":
                foreach (var branch in el.Elements())
                {
                    if (branch.Name.LocalName == "when")
                    {
                        if (AsBool(Eval(Attr(branch, "condition"), ctx))) { return Run(branch, ctx, outbound); }
                    }
                    else if (branch.Name.LocalName == "otherwise")
                    {
                        return Run(branch, ctx, outbound);
                    }
                    else { throw new InvalidOperationException("unexpected <" + branch.Name.LocalName + "> in <choose>"); }
                }
                return null;

            case "retry":
            {
                int count = Convert.ToInt32(Eval(Attr(el, "count"), ctx));
                int interval = Convert.ToInt32(Eval(Attr(el, "interval"), ctx));
                if (count < 1 || count > 50) { throw new InvalidOperationException("retry count must be 1..50"); }
                if (interval < 1) { throw new InvalidOperationException("retry interval must be a positive number"); }
                var r = Run(el, ctx, outbound);
                if (r != null) { return r; }
                for (int i = 0; i < count && AsBool(Eval(Attr(el, "condition"), ctx)); i++)
                {
                    r = Run(el, ctx, outbound);
                    if (r != null) { return r; }
                }
                return null;
            }

            case "send-request":
            {
                var req = BuildRequest(el, ctx);
                req.Timeout = Convert.ToInt32(Eval(Attr(el, "timeout") ?? "60", ctx));
                bool ignoreError = string.Equals(el.Attribute("ignore-error")?.Value, "true", StringComparison.OrdinalIgnoreCase);
                if (el.Attribute("ignore-error")?.Value.StartsWith("@") == true) { throw new InvalidOperationException("ignore-error does not take an expression"); }
                Sent.Add(req);
                Response resp;
                try { resp = SendRequest(req); }
                catch (TransportFailure)
                {
                    if (!ignoreError) { throw; }
                    resp = null;
                }
                ctx.VariableStore[(string)Eval(Attr(el, "response-variable-name"), ctx)] = resp;
                return null;
            }

            case "send-one-way-request":
                SentOneWay.Add(BuildRequest(el, ctx));
                return null;

            case "return-response":
            {
                var rr = new ReturnedResponse { Status = 200, Reason = "OK" };
                foreach (var child in el.Elements())
                {
                    switch (child.Name.LocalName)
                    {
                        case "set-status":
                            rr.Status = Convert.ToInt32(Eval(Attr(child, "code"), ctx));
                            rr.Reason = child.Attribute("reason") != null ? Convert.ToString(Eval(Attr(child, "reason"), ctx)) : "";
                            break;
                        case "set-header":
                            ApplyHeader(child, ctx, rr.Headers);
                            break;
                        case "set-body":
                            rr.Body = Convert.ToString(Eval(child.Value, ctx));
                            break;
                        default:
                            throw new InvalidOperationException("unexpected <" + child.Name.LocalName + "> in <return-response>");
                    }
                }
                return rr;
            }

            case "set-header":
            {
                var store = outbound ? ctx.ResponseStore.HeaderStore : ctx.RequestStore.HeaderStore;
                var flat = store.ToDictionary(kv => kv.Key, kv => string.Join(",", kv.Value), StringComparer.OrdinalIgnoreCase);
                ApplyHeader(el, ctx, flat);
                store.Clear();
                foreach (var kv in flat) { store[kv.Key] = new[] { kv.Value }; }
                return null;
            }

            case "trace":
            {
                var source = Attr(el, "source");
                var severity = el.Attribute("severity")?.Value ?? "verbose";
                if (source.StartsWith("@") || severity.StartsWith("@")) { throw new InvalidOperationException("trace source/severity do not take expressions"); }
                var msg = el.Element("message") ?? throw new InvalidOperationException("<trace> needs <message>");
                Traces.Add(new TraceRecord { Source = source, Severity = severity, Message = Convert.ToString(Eval(msg.Value, ctx)) });
                return null;
            }

            default:
                throw new InvalidOperationException("policy <" + el.Name.LocalName + "> is not modelled by the harness");
        }
    }

    private OutboundRequest BuildRequest(XElement el, Context ctx)
    {
        var mode = el.Attribute("mode")?.Value ?? "new";
        if (mode != "new") { throw new InvalidOperationException("only mode=\"new\" is modelled"); }
        var req = new OutboundRequest { Method = "GET" };
        foreach (var child in el.Elements())
        {
            switch (child.Name.LocalName)
            {
                case "set-url": req.Url = Convert.ToString(Eval(child.Value, ctx)); break;
                case "set-method":
                    if (PolicyText.IsExpression(child.Value)) { throw new InvalidOperationException("set-method does not take an expression"); }
                    req.Method = child.Value.Trim();
                    break;
                case "set-header": ApplyHeader(child, ctx, req.Headers); break;
                case "set-body": req.Body = Convert.ToString(Eval(child.Value, ctx)); break;
                default: throw new InvalidOperationException("unexpected <" + child.Name.LocalName + "> in <" + el.Name.LocalName + ">");
            }
        }
        return req;
    }

    private void ApplyHeader(XElement el, Context ctx, Dictionary<string, string> headers)
    {
        string name = Convert.ToString(Eval(Attr(el, "name"), ctx));
        string action = el.Attribute("exists-action") != null ? Convert.ToString(Eval(Attr(el, "exists-action"), ctx)) : "override";
        var values = el.Elements("value").Select(v => Convert.ToString(Eval(v.Value, ctx))).ToList();
        switch (action)
        {
            case "delete":
                headers.Remove(name);
                return;
            case "skip":
                if (headers.ContainsKey(name)) { return; }
                break;
            case "override":
                break;
            case "append":
                if (headers.TryGetValue(name, out var existing)) { values.Insert(0, existing); }
                break;
            default:
                throw new InvalidOperationException("exists-action '" + action + "' is not valid");
        }
        if (values.Count == 0) { throw new InvalidOperationException("set-header " + name + " needs a <value>"); }
        if (values.Any(string.IsNullOrEmpty))
        {
            // Empty header values are not documented; the policy must never send one.
            throw new InvalidOperationException("set-header " + name + " would send an empty value");
        }
        headers[name] = string.Join(",", values);
    }

    private object Eval(string text, Context ctx)
    {
        if (text == null) { return null; }
        if (!PolicyText.IsExpression(text)) { return text; }
        return _compiler.Get(text.Trim())(ctx);
    }

    private static string Attr(XElement el, string name) => el.Attribute(name)?.Value;

    private static bool AsBool(object v) => v is bool b ? b : throw new InvalidOperationException("condition did not return a bool");

    // https://learn.microsoft.com/azure/api-management/set-variable-policy#allowed-types
    private static readonly HashSet<Type> VariableTypes = new()
    {
        typeof(JArray), typeof(JConstructor), typeof(JContainer), typeof(JProperty), typeof(JObject), typeof(JRaw),
        typeof(JToken), typeof(JValue), typeof(bool), typeof(sbyte), typeof(sbyte[]), typeof(byte), typeof(byte[]),
        typeof(ushort), typeof(uint), typeof(ulong), typeof(short), typeof(int), typeof(long), typeof(decimal),
        typeof(float), typeof(double), typeof(Guid), typeof(string), typeof(char), typeof(DateTime), typeof(TimeSpan),
    };

    private static void CheckVariableType(string name, object value)
    {
        if (value != null && !VariableTypes.Contains(value.GetType()))
        {
            throw new InvalidOperationException("set-variable " + name + " stores a " + value.GetType() + ", which API Management does not allow");
        }
    }
}
