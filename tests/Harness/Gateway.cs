using System.Text;
using Newtonsoft.Json.Linq;

namespace RevaApim.Harness;

// One request through a scope that includes both fragments:
//   <inbound> [before] <include-fragment fragment-id="reva-authorize" /> </inbound>
//   <backend> forward-request </backend>
//   <outbound> <include-fragment fragment-id="reva-summarize" /> </outbound>
public sealed class Gateway
{
    public static readonly ExpressionCompiler Compiler = new();
    public static string PolicyDir;

    public Dictionary<string, string> NamedValues { get; } = new()
    {
        ["reva-auth-token"] = "gw-token",
    };

    public Context Ctx { get; } = new();
    public Dictionary<string, object> Settings { get; } = new();

    // Reva's answers, in order; the last one repeats.
    public List<Func<OutboundRequest, Response>> Rtg { get; } = new();
    public Func<Request, Response> Backend { get; set; } = _ => Reply(200, new JObject { ["ok"] = true });

    public PolicyEngine Engine { get; private set; }
    public ReturnedResponse Refused { get; private set; }
    public Request BackendRequest { get; private set; }
    public Response BackendResponse { get; private set; }

    public List<OutboundRequest> RtgCalls => Engine.Sent;
    public OutboundRequest RtgCall => Engine.Sent.Single();
    public JObject RtgBody => Engine.Sent.Single().Json;
    public JObject RtgA2a => (JObject)RtgBody["rtg/a2a"];
    public List<OutboundRequest> Summaries => Engine.SentOneWay;
    public List<TraceRecord> Traces => Engine.Traces;
    public JObject Plan => (JObject)Ctx.VariableStore["reva-plan"];

    public Gateway(string method, string url, object body = null, string contentType = "application/json")
    {
        Ctx.RequestStore.Method = method;
        Ctx.RequestStore.OriginalUrl = new Url(url);
        Ctx.RequestStore.Url = new Url(url);
        Ctx.ApiStore.ServiceUrl = new Url("https://backend.example.test");
        if (body != null)
        {
            string text = body is string s ? s : JToken.FromObject(body).ToString(Newtonsoft.Json.Formatting.None);
            Ctx.RequestStore.Body = new MessageBody(text);
            if (contentType != null) { Header("Content-Type", contentType); }
        }
    }

    public Gateway Header(string name, string value)
    {
        Ctx.RequestStore.HeaderStore[name] = new[] { value };
        return this;
    }

    public Gateway User(string oid = "user-1", JObject extraClaims = null, string header = "Authorization")
    {
        return Header(header, "Bearer " + Jwt(oid, extraClaims));
    }

    public Gateway Set(string name, object value)
    {
        Settings[name] = value;
        return this;
    }

    public Gateway Answer(int status, object body)
    {
        Rtg.Add(_ => Reply(status, body));
        return this;
    }

    public Gateway Allow(string token = "txn-minted") => Answer(200, new JObject { ["decision"] = true, ["token"] = token });

    public Gateway Deny(string reason = "not allowed") =>
        Answer(403, new JObject { ["decision"] = false, ["context"] = new JObject { ["reason"] = reason } });

    public Gateway Unreachable()
    {
        Rtg.Add(_ => throw new TransportFailure("connection refused"));
        return this;
    }

    public Gateway Run()
    {
        Engine = new PolicyEngine(PolicyDir, NamedValues, Compiler);
        int answer = 0;
        Engine.SendRequest = req =>
        {
            if (Rtg.Count == 0) { throw new InvalidOperationException("Reva was called but the test gave no answer"); }
            var f = Rtg[Math.Min(answer, Rtg.Count - 1)];
            answer++;
            return f(req);
        };
        foreach (var kv in Settings) { Ctx.VariableStore[kv.Key] = kv.Value; }

        Refused = Engine.Run(Engine.Fragment("reva-authorize"), Ctx, outbound: false);
        if (Refused != null) { return this; }

        BackendRequest = Ctx.RequestStore;
        if (Ctx.RequestStore.Body is MessageBody mb && mb.Peek() == "" && mb.Reads > 0)
        {
            throw new InvalidOperationException("the request body was consumed: the backend would get an empty body");
        }
        BackendResponse = Backend(Ctx.RequestStore);
        Ctx.ResponseStore = BackendResponse;
        var r = Engine.Run(Engine.Fragment("reva-summarize"), Ctx, outbound: true);
        if (r != null) { throw new InvalidOperationException("the outbound fragment must not return a response"); }
        return this;
    }

    public string BackendHeader(string name) => Apim.ContextExtensions.GetValueOrDefault(BackendRequest.Headers, name, (string)null);
    public string ResponseHeader(string name) => Apim.ContextExtensions.GetValueOrDefault(BackendResponse.Headers, name, (string)null);

    public static Response Reply(int status, object body, string contentType = "application/json")
    {
        var r = new Response { StatusCode = status };
        string text = body == null ? "" : body is string s ? s : JToken.FromObject(body).ToString(Newtonsoft.Json.Formatting.None);
        r.Body = new MessageBody(text);
        if (contentType != null) { r.HeaderStore["Content-Type"] = new[] { contentType }; }
        return r;
    }

    public static string Jwt(string oid, JObject extra = null)
    {
        var claims = new JObject { ["sub"] = "pairwise-" + oid, ["tid"] = "tenant-1" };
        if (oid != null) { claims["oid"] = oid; }
        if (extra != null) { foreach (var p in extra.Properties()) { claims[p.Name] = p.Value; } }
        string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return B64("{\"alg\":\"RS256\",\"typ\":\"JWT\"}") + "." + B64(claims.ToString(Newtonsoft.Json.Formatting.None)) + ".c2lnbmF0dXJl";
    }
}
