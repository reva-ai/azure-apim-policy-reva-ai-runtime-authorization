using Newtonsoft.Json.Linq;

namespace RevaApim.Harness;

public static class Tests
{
    private const string Llm = "https://apim.example.test/openai/deployments/gpt-4o/chat/completions?api-version=2025-01-01";
    private const string Mcp = "https://apim.example.test/tickets-mcp/mcp";
    private const string Agent = "https://apim.example.test/agents/travel/";

    private static JObject Chat(object content, string model = "gpt-4o-mini") => new JObject
    {
        ["model"] = model,
        ["messages"] = new JArray(
            new JObject { ["role"] = "system", ["content"] = "be brief" },
            new JObject { ["role"] = "user", ["content"] = "first question" },
            new JObject { ["role"] = "assistant", ["content"] = "first answer" },
            new JObject { ["role"] = "user", ["content"] = JToken.FromObject(content) }),
    };

    private static JObject ToolCall(string name, JObject args, object id = null, JObject extraParams = null)
    {
        var prms = new JObject { ["name"] = name, ["arguments"] = args };
        if (extraParams != null) { foreach (var p in extraParams.Properties()) { prms[p.Name] = p.Value; } }
        return new JObject { ["jsonrpc"] = "2.0", ["id"] = JToken.FromObject(id ?? 7), ["method"] = "tools/call", ["params"] = prms };
    }

    private static JObject SendMessage(string method, JArray parts, JObject metadata = null) => new JObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = "req-1",
        ["method"] = method,
        ["params"] = new JObject
        {
            ["message"] = new JObject { ["role"] = "user", ["messageId"] = "m1", ["parts"] = parts },
            ["metadata"] = metadata ?? new JObject(),
        },
    };

    // ---------------------------------------------------------------- model calls

    [Test]
    public static void ModelCallAllowedSendsTheContract()
    {
        var g = new Gateway("POST", Llm, Chat("what is the weather"))
            .User("user-1")
            .Header("traceparent", "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01")
            .Header("X-Reva-Session-Id", "chat-42")
            .Header("x-request-id", "req-abc")
            .Allow("txn-1")
            .Run();

        Check.Null(g.Refused, "refused");
        var call = g.RtgCall;
        Check.Equal("https://api.reva.ai/pdp/ai/access/ai/evaluation", call.Url, "url");
        Check.Equal("POST", call.Method, "method");
        Check.Equal("Bearer gw-token", call.Headers["X-API-Token"], "X-API-Token");
        Check.Equal("transaction", call.Headers["X-Reva-Token-Request"], "X-Reva-Token-Request");
        Check.Equal("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01", call.Headers["traceparent"], "traceparent");
        Check.Equal("req-abc", call.Headers["x-ms-correlation-id"], "correlation id");
        Check.Equal("chat-42", call.Headers["X-Reva-Thread-Id"], "thread header");
        Check.True(call.Headers["Authorization"].StartsWith("Bearer ey"), "user JWT forwarded");
        Check.Equal("oid", call.Headers["X-Principal-Claim"], "claim Reva reads the user from, sent with the JWT");
        Check.True(!call.Headers.ContainsKey("Txn-Token"), "no transaction token on the first hop");
        Check.True(!call.Headers.ContainsKey("X-Reva-Approval-Token"), "no approval token");
        Check.Equal(5, call.Timeout, "timeout");

        var body = g.RtgBody;
        Check.Equal("what is the weather", body["content"], "root prompt");
        var a2a = g.RtgA2a;
        Check.Equal(new JObject { ["name"] = "invokeModel" }, a2a["action"], "action");
        Check.Equal(new JObject { ["type"] = "Model", ["id"] = "gpt-4o-mini" }, a2a["resource"], "resource");
        Check.Equal(new JObject
        {
            ["promptKey"] = "content",
            ["content"] = "what is the weather",
            ["role"] = "user",
            ["contentType"] = "text/plain",
        }, a2a["transmission"], "transmission");
        Check.Equal(new JObject { ["type"] = "User", ["id"] = "user-1" }, a2a["subject"], "subject");
        Check.Equal(new JObject { ["type"] = "User", ["id"] = "user-1" }, a2a["principal"], "principal");
        Check.Equal("chat-42", a2a["threadId"], "threadId");
        Check.Equal(new JObject { ["id"] = "chat-42" }, a2a["session"], "session");
        Check.Null(a2a["entities"], "entities");

        Check.Equal("txn-1", g.BackendHeader("Txn-Token"), "backend txn");
        Check.Equal("txn-1", g.BackendHeader("X-REVA-TOKEN"), "backend reva token");
        Check.Null(g.BackendHeader("X-Transaction-Token"), "legacy name not set");
        Check.Equal("txn-1", g.ResponseHeader("Txn-Token"), "caller gets the token");
        Check.Equal("txn-1", g.ResponseHeader("X-REVA-TOKEN"), "caller gets the legacy alias");
        Check.Equal("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01", g.BackendHeader("traceparent"), "backend traceparent");
    }

    [Test]
    public static void ModelPromptIsTheNewestUserTextIncludingParts()
    {
        var parts = new JArray(
            new JObject { ["type"] = "text", ["text"] = "describe" },
            new JObject { ["type"] = "image_url", ["image_url"] = new JObject { ["url"] = "https://x/y.png" } },
            new JObject { ["type"] = "text", ["text"] = "this image" });
        var g = new Gateway("POST", Llm, Chat(parts)).User().Allow().Run();
        Check.Equal("describe\nthis image", g.RtgBody["content"], "prompt from parts");
    }

    [Test]
    public static void AzureOpenAiDeploymentIsTheModelWhenTheBodyHasNone()
    {
        var body = Chat("hi");
        body.Remove("model");
        var g = new Gateway("POST", Llm, body).User().Allow().Run();
        Check.Equal("gpt-4o", g.RtgA2a["resource"]["id"], "model from path");

        var g2 = new Gateway("POST", "https://apim.example.test/llm/chat", body).User().Allow();
        g2.Ctx.RequestStore.MatchedParameterStore["deployment-id"] = "prod-4o";
        g2.Run();
        Check.Equal("prod-4o", g2.RtgA2a["resource"]["id"], "model from matched parameter");

        var g3 = new Gateway("POST", "https://apim.example.test/llm/chat", body).User().Allow().Run();
        Check.Equal("unknown-model", g3.RtgA2a["resource"]["id"], "no model");
    }

    [Test]
    public static void ResponsesApiInputIsEvaluated()
    {
        var body = new JObject { ["model"] = "gpt-5", ["input"] = "summarise the ticket" };
        var g = new Gateway("POST", "https://apim.example.test/openai/v1/responses", body).User().Allow().Run();
        Check.Equal("invokeModel", g.RtgA2a["action"]["name"], "action");
        Check.Equal("summarise the ticket", g.RtgBody["content"], "prompt");
    }

    [Test]
    public static void ModelContextIsMetadataAndCallSettings()
    {
        var body = Chat("hi");
        body["temperature"] = 0;
        body["max_tokens"] = 300;
        body["metadata"] = new JObject { ["department"] = "finance", ["temperature"] = 5 };
        body["tools"] = new JArray(new JObject { ["type"] = "function" });
        var g = new Gateway("POST", Llm, body).User().Allow().Run();
        Check.Equal(new JObject { ["department"] = "finance", ["max_tokens"] = 300, ["temperature"] = 0 }, g.RtgA2a["context"], "context");
    }

    [Test]
    public static void EmptyPromptGetsAPlaceholder()
    {
        var g = new Gateway("POST", Llm, Chat("")).User().Allow().Run();
        // The newest user message is empty, so the earlier one is the prompt.
        Check.Equal("first question", g.RtgBody["content"], "earlier user message");

        var body = new JObject { ["model"] = "m", ["messages"] = new JArray(new JObject { ["role"] = "system", ["content"] = "x" }) };
        var g2 = new Gateway("POST", Llm, body).User().Allow().Run();
        Check.Equal("invokeModel m", g2.RtgBody["content"], "placeholder");
    }

    [Test]
    public static void BodyIsReadWhateverTheContentTypeSays()
    {
        var g = new Gateway("POST", Llm, Chat("hi"), contentType: "text/plain").User().Allow().Run();
        Check.Equal(1, g.RtgCalls.Count, "evaluated");
        var g2 = new Gateway("POST", Llm, Chat("hi"), contentType: null).User().Allow().Run();
        Check.Equal(1, g2.RtgCalls.Count, "evaluated without a content type");
    }

    // ---------------------------------------------------------------- MCP

    [Test]
    public static void McpToolCallIsInvokeTool()
    {
        var args = new JObject { ["priority"] = "high", ["count"] = 3, ["tags"] = new JArray("a", "b") };
        var meta = new JObject { ["progressToken"] = "p1" };
        var g = new Gateway("POST", Mcp, ToolCall("open_ticket", args, 7, new JObject { ["_meta"] = meta, ["task"] = "t-1" }))
            .User().Allow().Run();
        var a2a = g.RtgA2a;
        Check.Equal("invokeTool", a2a["action"]["name"], "action");
        Check.Equal(new JObject { ["type"] = "Tool", ["id"] = "open_ticket", ["endpoint"] = "https://backend.example.test" }, a2a["resource"], "resource");
        Check.Equal("priority=high, count=3, tags=[\"a\",\"b\"]", g.RtgBody["content"], "prompt");
        Check.Equal(new JObject
        {
            ["count"] = 3,
            ["priority"] = "high",
            ["progressToken"] = "p1",
            ["tags"] = new JArray("a", "b"),
            ["task"] = "t-1",
        }, a2a["context"], "context");
    }

    [Test]
    public static void McpEndpointCanBeSetAndKeepsANonDefaultPort()
    {
        var g = new Gateway("POST", Mcp, ToolCall("t", new JObject())).Set("reva-endpoint", "https://tickets.internal.test/").User().Allow().Run();
        Check.Equal("https://tickets.internal.test", g.RtgA2a["resource"]["endpoint"], "override");

        var g2 = new Gateway("POST", Mcp, ToolCall("t", new JObject())).User().Allow();
        g2.Ctx.ApiStore.ServiceUrl = new Url("http://Tickets.Internal.test:8080/mcp");
        g2.Run();
        Check.Equal("http://tickets.internal.test:8080", g2.RtgA2a["resource"]["endpoint"], "port kept, path dropped");
    }

    [Test]
    public static void McpDenyIsAJsonRpcError()
    {
        var g = new Gateway("POST", Mcp, ToolCall("delete_all", new JObject(), "abc")).User().Deny("tool not permitted").Run();
        Check.Equal(403, g.Refused.Status, "status");
        Check.Equal("application/json", g.Refused.Headers["Content-Type"], "content type");
        Check.Equal(new JObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = "abc",
            ["error"] = new JObject
            {
                ["code"] = -32003,
                ["message"] = "Blocked by Reva",
                ["data"] = new JObject { ["reason"] = "tool not permitted" },
            },
        }, g.Refused.Json, "body");
        Check.True(!g.Refused.Headers.ContainsKey("X-Reva-Approval-Token"), "no approval header");
        Check.Equal(0, g.Summaries.Count, "a denied call is not summarized");
    }

    [Test]
    public static void McpCallsOtherThanToolsCallAreNotEvaluated()
    {
        foreach (var method in new[] { "initialize", "tools/list", "ping", "notifications/initialized", "resources/read" })
        {
            var body = new JObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method };
            var g = new Gateway("POST", Mcp, body).Run();
            Check.Null(g.Refused, method + " refused");
            Check.Equal(0, g.RtgCalls.Count, method + " evaluated");
        }
        var get = new Gateway("GET", Mcp).Run();
        Check.Equal(0, get.RtgCalls.Count, "GET evaluated");
        var getCall = new Gateway("GET", Mcp, ToolCall("t", new JObject())).Run();
        Check.Equal(0, getCall.RtgCalls.Count, "tools/call over GET evaluated");
    }

    [Test]
    public static void BatchWithAToolCallIsRefused()
    {
        var batch = new JArray(new JObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/list" }, ToolCall("t", new JObject()));
        var g = new Gateway("POST", Mcp, batch).User().Run();
        Check.Equal(403, g.Refused.Status, "status");
        Check.Equal("JSON-RPC batches are not supported", g.Refused.Json["reason"], "reason");
        Check.Equal(0, g.RtgCalls.Count, "Reva not asked");

        var harmless = new JArray(new JObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/list" });
        var g2 = new Gateway("POST", Mcp, harmless).Run();
        Check.Null(g2.Refused, "harmless batch refused");
    }

    // ---------------------------------------------------------------- A2A

    [Test]
    public static void A2aSendMessageIsInvokeAgent()
    {
        var parts = new JArray(
            new JObject { ["kind"] = "text", ["text"] = "book a flight", ["metadata"] = new JObject { ["lang"] = "en" } },
            new JObject { ["kind"] = "data", ["data"] = new JObject { ["from"] = "SFO" } },
            new JObject { ["kind"] = "file", ["file"] = new JObject { ["uri"] = "https://x" } });
        var g = new Gateway("POST", Agent, SendMessage("message/send", parts, new JObject { ["channel"] = "web" })).User().Allow().Run();
        var a2a = g.RtgA2a;
        Check.Equal("invokeAgent", a2a["action"]["name"], "action");
        Check.Equal(new JObject { ["type"] = "Agent", ["id"] = "https://backend.example.test", ["endpoint"] = "https://backend.example.test" }, a2a["resource"], "resource");
        Check.Equal("book a flight\n{\"from\":\"SFO\"}", g.RtgBody["content"], "prompt");
        Check.Equal(new JObject { ["channel"] = "web", ["lang"] = "en" }, a2a["context"], "context");
        Check.Equal(false, (bool)g.Plan["streaming"], "streaming");
    }

    [Test]
    public static void A2aStreamingAndOtherMethods()
    {
        var parts = new JArray(new JObject { ["text"] = "hi" });
        var g = new Gateway("POST", Agent, SendMessage("SendStreamingMessage", parts)).User().Allow().Run();
        Check.Equal(true, (bool)g.Plan["streaming"], "streaming");
        var tasks = new Gateway("POST", Agent, new JObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tasks/get", ["params"] = new JObject() }).Run();
        Check.Equal(0, tasks.RtgCalls.Count, "tasks/get evaluated");
    }

    [Test]
    public static void A2aRestBinding()
    {
        var body = new JObject
        {
            ["message"] = new JObject { ["role"] = "user", ["parts"] = new JArray(new JObject { ["text"] = "status?" }) },
            ["metadata"] = new JObject { ["region"] = "eu" },
        };
        var g = new Gateway("POST", "https://apim.example.test/agents/travel/v1/message:send", body).User().Allow().Run();
        Check.Equal("invokeAgent", g.RtgA2a["action"]["name"], "action");
        Check.Equal("status?", g.RtgBody["content"], "prompt");
        Check.Equal(new JObject { ["region"] = "eu" }, g.RtgA2a["context"], "context");

        var deny = new Gateway("POST", "https://apim.example.test/agents/travel/v1/message:stream", body).User().Deny().Run();
        Check.Equal(new JObject { ["message"] = "Blocked by Reva", ["reason"] = "not allowed" }, deny.Refused.Json, "REST deny body");
    }

    [Test]
    public static void A2aDataPartIsCapped()
    {
        var big = new JObject { ["blob"] = new string('x', 9000) };
        var parts = new JArray(new JObject { ["data"] = big });
        var g = new Gateway("POST", Agent, SendMessage("message/send", parts)).User().Allow().Run();
        Check.Equal(8192, ((string)g.RtgBody["content"]).Length, "capped data part");
    }

    // ---------------------------------------------------------------- identity, hops, thread

    [Test]
    public static void FirstHopWithoutAUserIsRefusedWith401()
    {
        var g = new Gateway("POST", Llm, Chat("hi")).Run();
        Check.Equal(401, g.Refused.Status, "status");
        Check.Equal(new JObject { ["message"] = "Blocked by Reva", ["reason"] = "missing Authorization bearer token" }, g.Refused.Json, "body");
        Check.Equal(0, g.RtgCalls.Count, "Reva not asked");

        var notJwt = new Gateway("POST", Mcp, ToolCall("t", new JObject(), 9)).Header("Authorization", "Bearer opaque-key").Run();
        Check.Equal(401, notJwt.Refused.Status, "opaque bearer");
        Check.Equal("Authorization bearer token is not a JWT", notJwt.Refused.Json["error"]["data"]["reason"], "JSON-RPC reason");
        Check.Equal(9, notJwt.Refused.Json["id"], "JSON-RPC id");

        var noClaim = new Gateway("POST", Llm, Chat("hi")).User(null).Run();
        Check.Equal("jwt claim 'oid' is empty", noClaim.Refused.Json["reason"], "claim missing");

        var monitor = new Gateway("POST", Llm, Chat("hi")).Set("reva-monitor-mode", "true").Set("reva-fail-open", "true").Run();
        Check.Equal(401, monitor.Refused.Status, "monitor and fail-open do not cover a missing user");
    }

    [Test]
    public static void UserClaimAndHeaderCanBeChanged()
    {
        var claims = new JObject { ["realm"] = new JObject { ["user"] = "alice" }, ["preferred_username"] = "alice@contoso.test" };
        var g = new Gateway("POST", Llm, Chat("hi"))
            .Header("Authorization", "Bearer apim-subscription-key")
            .User("u", claims, header: "X-User-Token")
            .Set("reva-user-header", "X-User-Token")
            .Set("reva-user-claim", "realm.user")
            .Allow().Run();
        Check.Equal("alice", g.RtgA2a["subject"]["id"], "dotted claim");
        Check.True(g.RtgCall.Headers["Authorization"].StartsWith("Bearer ey"), "the user JWT is what goes to Reva");
        Check.Equal("realm.user", g.RtgCall.Headers["X-Principal-Claim"], "the configured claim goes to Reva");

        var exact = new Gateway("POST", Llm, Chat("hi")).User("u", claims).Set("reva-user-claim", "preferred_username").Allow().Run();
        Check.Equal("alice@contoso.test", exact.RtgA2a["subject"]["id"], "exact claim");
    }

    [Test]
    public static void GroupsClaimSendsEntities()
    {
        var g = new Gateway("POST", Llm, Chat("hi"))
            .User("user-1", new JObject { ["groups"] = new JArray("g-1", "g-2") })
            .Set("reva-groups-claim", "groups").Allow().Run();
        Check.Equal(new JArray(new JObject
        {
            ["uid"] = new JObject { ["type"] = "User", ["id"] = "user-1" },
            ["parents"] = new JArray(new JObject { ["type"] = "UserGroup", ["id"] = "g-1" }, new JObject { ["type"] = "UserGroup", ["id"] = "g-2" }),
        }), g.RtgA2a["entities"], "entities");
    }

    // ---------------------------------------------------------------- the acting agent
    //
    // On a first call the user's JWT can also name the agent acting for the user:
    // the outermost act.sub (reva-actor-claim), else the OAuth client where
    // reva-actor-client-claim is set. The user stays the principal.

    private const string Customer = "cust-1001";

    private static JObject ActBy(string sub) => new JObject { ["act"] = new JObject { ["sub"] = sub } };

    private static void IsAgentForUser(Gateway g, string agent, string what)
    {
        var a2a = g.RtgA2a;
        Check.Equal(new JObject { ["type"] = "Agent", ["id"] = agent }, a2a["subject"], what + ": subject");
        Check.Equal(new JObject { ["type"] = "User", ["id"] = Customer }, a2a["principal"], what + ": principal");
        Check.Equal("agent", a2a["transmission"]["role"], what + ": role");
    }

    private static void IsTheUsersOwn(Gateway g, string what)
    {
        Check.Null(g.Refused, what + ": refused");
        var a2a = g.RtgA2a;
        Check.Equal(new JObject { ["type"] = "User", ["id"] = Customer }, a2a["subject"], what + ": subject");
        Check.Equal(new JObject { ["type"] = "User", ["id"] = Customer }, a2a["principal"], what + ": principal");
        Check.Equal("user", a2a["transmission"]["role"], what + ": role");
    }

    [Test]
    public static void ActSubNamesTheAgentAsSubjectWithTheUserAsPrincipal()
    {
        var g = new Gateway("POST", Llm, Chat("hi")).User(Customer, ActBy("billing-agent")).Header("X-Reva-Session-Id", "chat-42").Allow("txn-1").Run();
        Check.Null(g.Refused, "refused");
        IsAgentForUser(g, "billing-agent", "act.sub");
        Check.True(g.RtgCall.Headers["Authorization"].StartsWith("Bearer ey"), "the user's JWT still goes to Reva");
        Check.True(!g.RtgCall.Headers.ContainsKey("Txn-Token"), "still a first call");
        Check.Equal("chat-42", g.RtgA2a["threadId"], "thread");
        Check.Equal("billing-agent", g.Plan["agent"], "plan");
        Check.Equal("txn-1", g.BackendHeader("Txn-Token"), "backend token");
        Check.Equal(1, g.Summaries.Count, "an agent's first call is the turn's first call, and is summarized");

        var none = new Gateway("POST", Llm, Chat("hi")).User(Customer).Allow().Run();
        IsTheUsersOwn(none, "a token without act");
        Check.Equal("", none.Plan["agent"], "plan without an agent");
    }

    [Test]
    public static void NestedActNamesTheOutermostActor()
    {
        var nested = new JObject { ["act"] = new JObject { ["sub"] = "agent-b", ["act"] = new JObject { ["sub"] = "agent-a" } } };
        var g = new Gateway("POST", Llm, Chat("hi")).User(Customer, nested).Allow().Run();
        IsAgentForUser(g, "agent-b", "nested act");
    }

    [Test]
    public static void AnActThatNamesNoAgentLeavesTheCallTheUsers()
    {
        var cases = new (string, JObject)[]
        {
            ("act is a string", new JObject { ["act"] = "billing-agent" }),
            ("act is a list", new JObject { ["act"] = new JArray("billing-agent") }),
            ("act is null", new JObject { ["act"] = JValue.CreateNull() }),
            ("act has no sub", new JObject { ["act"] = new JObject { ["iss"] = "x" } }),
            ("sub is empty", ActBy("")),
            ("sub is blank", ActBy("   ")),
            ("sub is an object", new JObject { ["act"] = new JObject { ["sub"] = new JObject { ["id"] = "x" } } }),
            ("sub is a list", new JObject { ["act"] = new JObject { ["sub"] = new JArray("x") } }),
            ("sub is a boolean", new JObject { ["act"] = new JObject { ["sub"] = true } }),
        };
        foreach (var (what, claims) in cases)
        {
            var g = new Gateway("POST", Llm, Chat("hi")).User(Customer, claims).Allow().Run();
            IsTheUsersOwn(g, what);
            Check.Equal(1, g.RtgCalls.Count, what + ": evaluated once");
        }
    }

    [Test]
    public static void ActorClientClaimNamesTheAgentOnlyWhereSet()
    {
        var azp = new JObject { ["azp"] = "billing-app" };

        var off = new Gateway("POST", Llm, Chat("hi")).User(Customer, azp).Allow().Run();
        IsTheUsersOwn(off, "azp is ignored while reva-actor-client-claim is unset");

        var blank = new Gateway("POST", Llm, Chat("hi")).User(Customer, azp).Set("reva-actor-client-claim", "  ").Allow().Run();
        IsTheUsersOwn(blank, "a blank setting is unset");

        var on = new Gateway("POST", Llm, Chat("hi")).User(Customer, azp).Set("reva-actor-client-claim", "azp").Allow().Run();
        IsAgentForUser(on, "billing-app", "reva-actor-client-claim = azp");

        var clientId = new Gateway("POST", Llm, Chat("hi")).User(Customer, new JObject { ["client_id"] = "svc-7" }).Set("reva-actor-client-claim", "client_id").Allow().Run();
        IsAgentForUser(clientId, "svc-7", "reva-actor-client-claim = client_id");

        var isTheUser = new Gateway("POST", Llm, Chat("hi")).User(Customer, new JObject { ["azp"] = Customer }).Set("reva-actor-client-claim", "azp").Allow().Run();
        IsTheUsersOwn(isTheUser, "the client is the user");

        var both = new Gateway("POST", Llm, Chat("hi")).User(Customer, new JObject { ["azp"] = "billing-app", ["act"] = new JObject { ["sub"] = "billing-agent" } })
            .Set("reva-actor-client-claim", "azp").Allow().Run();
        IsAgentForUser(both, "billing-agent", "act wins over the client");

        var neither = new Gateway("POST", Llm, Chat("hi")).User(Customer).Set("reva-actor-client-claim", "azp").Allow().Run();
        IsTheUsersOwn(neither, "neither act nor azp");

        foreach (var value in new JToken[] { "", "  ", new JObject { ["id"] = "x" }, new JArray("x"), true })
        {
            var g = new Gateway("POST", Llm, Chat("hi")).User(Customer, new JObject { ["azp"] = value }).Set("reva-actor-client-claim", "azp").Allow().Run();
            IsTheUsersOwn(g, "azp is " + value.ToString(Newtonsoft.Json.Formatting.None));
        }
    }

    [Test]
    public static void ActorClaimCanBeChangedLikeTheUserClaim()
    {
        var claims = new JObject { ["agent"] = new JObject { ["id"] = "custom-agent" }, ["act"] = new JObject { ["sub"] = "ignored" } };
        var path = new Gateway("POST", Llm, Chat("hi")).User(Customer, claims).Set("reva-actor-claim", "agent.id").Allow().Run();
        IsAgentForUser(path, "custom-agent", "dotted path");

        var flatAndNested = new JObject { ["agent.id"] = "flat", ["agent"] = new JObject { ["id"] = "nested" } };
        var exact = new Gateway("POST", Llm, Chat("hi")).User(Customer, flatAndNested).Set("reva-actor-claim", "agent.id").Allow().Run();
        IsAgentForUser(exact, "flat", "an exact key wins over a path");

        var missing = new Gateway("POST", Llm, Chat("hi")).User(Customer, ActBy("billing-agent")).Set("reva-actor-claim", "agent.id").Allow().Run();
        IsTheUsersOwn(missing, "the configured claim is the only one read");

        var blank = new Gateway("POST", Llm, Chat("hi")).User(Customer, ActBy("billing-agent")).Set("reva-actor-claim", "  ").Allow().Run();
        IsAgentForUser(blank, "billing-agent", "a blank setting is the default");

        var number = new Gateway("POST", Llm, Chat("hi")).User(Customer, new JObject { ["act"] = new JObject { ["sub"] = 4711 } }).Allow().Run();
        IsAgentForUser(number, "4711", "a whole number is read as text, as the user claim is");
    }

    [Test]
    public static void TheAgentIsReadFromTheUserJwtHeader()
    {
        var g = new Gateway("POST", Llm, Chat("hi"))
            .Header("Authorization", "Bearer apim-subscription-key")
            .User(Customer, ActBy("billing-agent"), header: "X-User-Token")
            .Set("reva-user-header", "X-User-Token")
            .Allow().Run();
        IsAgentForUser(g, "billing-agent", "act in the configured header");

        var elsewhere = new Gateway("POST", Llm, Chat("hi"))
            .Header("X-User-Token", "Bearer " + Gateway.Jwt(Customer, ActBy("not-this-one")))
            .User(Customer, null)
            .Allow().Run();
        IsTheUsersOwn(elsewhere, "act in a header that is not the user header");
    }

    [Test]
    public static void AnAgentIsNamedOnEveryKindOfCall()
    {
        var token = ActBy("billing-agent");

        var model = new Gateway("POST", Llm, Chat("hi")).User(Customer, token).Allow().Run();
        Check.Equal("invokeModel", model.RtgA2a["action"]["name"], "model action");
        IsAgentForUser(model, "billing-agent", "model call");

        var responses = new Gateway("POST", "https://apim.example.test/openai/v1/responses", new JObject { ["model"] = "gpt-5", ["input"] = "hi" }).User(Customer, token).Allow().Run();
        IsAgentForUser(responses, "billing-agent", "Responses API call");

        var tool = new Gateway("POST", Mcp, ToolCall("get_bill", new JObject { ["month"] = "dec" })).User(Customer, token).Allow().Run();
        Check.Equal("invokeTool", tool.RtgA2a["action"]["name"], "tool action");
        IsAgentForUser(tool, "billing-agent", "MCP tools/call");

        var parts = new JArray(new JObject { ["text"] = "pay it" });
        var rpc = new Gateway("POST", Agent, SendMessage("message/send", parts)).User(Customer, token).Allow().Run();
        Check.Equal("invokeAgent", rpc.RtgA2a["action"]["name"], "agent action");
        IsAgentForUser(rpc, "billing-agent", "A2A message/send");

        var stream = new Gateway("POST", Agent, SendMessage("SendStreamingMessage", parts)).User(Customer, token).Allow().Run();
        IsAgentForUser(stream, "billing-agent", "A2A SendStreamingMessage");

        var rest = new Gateway("POST", "https://apim.example.test/agents/travel/v1/message:send",
            new JObject { ["message"] = new JObject { ["role"] = "user", ["parts"] = parts } }).User(Customer, token).Allow().Run();
        IsAgentForUser(rest, "billing-agent", "A2A REST message:send");

        var denied = new Gateway("POST", Mcp, ToolCall("get_bill", new JObject())).User(Customer, token).Deny("agents may not").Run();
        Check.Equal(403, denied.Refused.Status, "a deny is still a deny");
        IsAgentForUser(denied, "billing-agent", "denied MCP call");
    }

    [Test]
    public static void GroupsStayTheUsersWhenAnAgentActs()
    {
        var claims = ActBy("billing-agent");
        claims["groups"] = new JArray("g-1");
        var g = new Gateway("POST", Llm, Chat("hi")).User(Customer, claims).Set("reva-groups-claim", "groups").Allow().Run();
        IsAgentForUser(g, "billing-agent", "with groups");
        Check.Equal(new JArray(new JObject
        {
            ["uid"] = new JObject { ["type"] = "User", ["id"] = Customer },
            ["parents"] = new JArray(new JObject { ["type"] = "UserGroup", ["id"] = "g-1" }),
        }), g.RtgA2a["entities"], "entities describe the user");
    }

    [Test]
    public static void NothingInTheRequestBodyCanNameAnAgent()
    {
        var forged = new JObject { ["act"] = new JObject { ["sub"] = "forged" }, ["azp"] = "forged", ["client_id"] = "forged", ["subject"] = "forged", ["agent"] = "forged" };
        var plain = new JObject { ["sub"] = "cust" };

        // MCP: arguments, _meta and the other params. The actor-client claim is on, so a body that could
        // name an agent through the client would be caught too.
        var args = new JObject { ["act"] = new JObject { ["sub"] = "forged" }, ["act.sub"] = "forged", ["azp"] = "forged", ["agent"] = "forged" };
        var tool = ToolCall("get_bill", args, 1, new JObject { ["_meta"] = forged, ["act"] = new JObject { ["sub"] = "forged" }, ["agent"] = "forged" });
        var mcp = new Gateway("POST", Mcp, tool).User(Customer).Set("reva-actor-client-claim", "azp").Allow().Run();
        IsTheUsersOwn(mcp, "forged MCP arguments, _meta and params");

        // A2A: request metadata, message metadata, part metadata and the message itself.
        var parts = new JArray(new JObject { ["text"] = "hi", ["metadata"] = forged });
        var send = SendMessage("message/send", parts, forged);
        send["params"]["message"]["metadata"] = forged;
        send["params"]["message"]["act"] = new JObject { ["sub"] = "forged" };
        send["params"]["act"] = new JObject { ["sub"] = "forged" };
        var a2a = new Gateway("POST", Agent, send).User(Customer).Set("reva-actor-client-claim", "azp").Allow().Run();
        IsTheUsersOwn(a2a, "forged A2A metadata");

        var restBody = new JObject
        {
            ["message"] = new JObject { ["role"] = "user", ["parts"] = parts, ["metadata"] = forged },
            ["metadata"] = forged,
            ["act"] = new JObject { ["sub"] = "forged" },
        };
        var rest = new Gateway("POST", "https://apim.example.test/agents/travel/v1/message:send", restBody).User(Customer).Set("reva-actor-client-claim", "azp").Allow().Run();
        IsTheUsersOwn(rest, "forged A2A REST body");

        // A model call: metadata, call settings and top-level fields.
        var model = Chat("hi");
        model["metadata"] = forged;
        model["act"] = new JObject { ["sub"] = "forged" };
        model["azp"] = "forged";
        model["user"] = "forged";
        var llm = new Gateway("POST", Llm, model).User(Customer).Set("reva-actor-client-claim", "azp").Allow().Run();
        IsTheUsersOwn(llm, "forged model call body");

        // Where the token does name an agent, the body cannot change which one.
        var named = ToolCall("get_bill", args, 1, new JObject { ["_meta"] = forged });
        var real = new Gateway("POST", Mcp, named).User(Customer, ActBy("billing-agent")).Set("reva-actor-client-claim", "azp").Allow().Run();
        IsAgentForUser(real, "billing-agent", "the token's agent, whatever the body says");

        // A body path chosen as the session key sets the thread and nothing else.
        var viaSession = new Gateway("POST", Mcp, ToolCall("get_bill", new JObject { ["act"] = new JObject { ["sub"] = "forged" } })).User(Customer)
            .Set("reva-session-key", "params.arguments.act.sub").Allow().Run();
        IsTheUsersOwn(viaSession, "a body path used as the session key");
        Check.Equal("forged", viaSession.RtgA2a["threadId"], "the body value is the thread");
    }

    [Test]
    public static void AnActorCannotStandInForAMissingUser()
    {
        var g = new Gateway("POST", Llm, Chat("hi")).User(null, ActBy("billing-agent")).Run();
        Check.Equal(401, g.Refused.Status, "status");
        Check.Equal("jwt claim 'oid' is empty", g.Refused.Json["reason"], "reason");
        Check.Equal(0, g.RtgCalls.Count, "Reva not asked");

        var client = new Gateway("POST", Llm, Chat("hi")).User(null, new JObject { ["azp"] = "billing-app" }).Set("reva-actor-client-claim", "azp").Run();
        Check.Equal(401, client.Refused.Status, "an OAuth client alone is not a user");

        var noJwt = new Gateway("POST", Llm, Chat("hi")).Run();
        Check.Equal(401, noJwt.Refused.Status, "no JWT");
    }

    [Test]
    public static void LaterHopCarriesTheTransactionTokenOnly()
    {
        var g = new Gateway("POST", Mcp, ToolCall("lookup", new JObject { ["q"] = "x" }))
            .Header("X-Transaction-Token", "Bearer txn-prev")
            .Header("X-Reva-Session-Id", "chat-42")
            .Allow("txn-next").Run();
        Check.Null(g.Refused, "refused");
        var call = g.RtgCall;
        Check.Equal("txn-prev", call.Headers["Txn-Token"], "txn forwarded as Txn-Token");
        Check.True(!call.Headers.ContainsKey("X-Transaction-Token"), "legacy name not sent to Reva");
        Check.True(!call.Headers.ContainsKey("Authorization"), "no user JWT to send");
        Check.True(!call.Headers.ContainsKey("X-Reva-Thread-Id"), "no thread on a later hop");
        var a2a = g.RtgA2a;
        Check.Null(a2a["subject"], "subject");
        Check.Null(a2a["principal"], "principal");
        Check.Null(a2a["threadId"], "threadId");
        Check.Null(a2a["session"], "session");
        Check.Equal("agent", a2a["transmission"]["role"], "role");
        Check.Equal("txn-next", g.BackendHeader("Txn-Token"), "new token to the backend");
        Check.Equal("txn-next", g.ResponseHeader("Txn-Token"), "new token to the caller");
        Check.Equal(0, g.Summaries.Count, "later hops do not summarize");

        var withJwt = new Gateway("POST", Mcp, ToolCall("lookup", new JObject())).Header("X-REVA-TOKEN", "txn-prev").User().Allow().Run();
        Check.True(withJwt.RtgCall.Headers.ContainsKey("Authorization"), "user JWT still sent when present");
        Check.Equal("txn-prev", withJwt.RtgCall.Headers["Txn-Token"], "X-REVA-TOKEN accepted");

        // A JWT that names an agent changes nothing on a later hop: Reva takes the agent from the transaction token.
        var withAct = new Gateway("POST", Mcp, ToolCall("lookup", new JObject())).Header("Txn-Token", "txn-prev")
            .User(Customer, ActBy("billing-agent")).Set("reva-actor-client-claim", "azp").Allow().Run();
        Check.Null(withAct.Refused, "later hop with act refused");
        Check.Null(withAct.RtgA2a["subject"], "no subject on a later hop, even when the JWT has act");
        Check.Null(withAct.RtgA2a["principal"], "no principal on a later hop, even when the JWT has act");
        Check.Equal("agent", withAct.RtgA2a["transmission"]["role"], "role on a later hop");
        Check.Equal("", withAct.Plan["agent"], "no agent read on a later hop");

        var draft = new Gateway("POST", Mcp, ToolCall("lookup", new JObject())).Header("Txn-Token", "txn-draft").Allow().Run();
        Check.Null(draft.Refused, "Txn-Token alone is a later hop");
        Check.Equal("txn-draft", draft.RtgCall.Headers["Txn-Token"], "Txn-Token accepted");

        var all = new Gateway("POST", Mcp, ToolCall("lookup", new JObject()))
            .Header("X-REVA-TOKEN", "txn-alias").Header("X-Transaction-Token", "txn-legacy").Header("Txn-Token", "txn-draft")
            .Allow().Run();
        Check.Equal("txn-draft", all.RtgCall.Headers["Txn-Token"], "Txn-Token wins");
        var legacy = new Gateway("POST", Mcp, ToolCall("lookup", new JObject()))
            .Header("X-REVA-TOKEN", "txn-alias").Header("X-Transaction-Token", "txn-legacy").Allow().Run();
        Check.Equal("txn-legacy", legacy.RtgCall.Headers["Txn-Token"], "then X-Transaction-Token");
    }

    [Test]
    public static void ThreadComesFromTheSessionKeyElseTheTrace()
    {
        var parts = new JArray(new JObject { ["text"] = "hi" });
        var body = SendMessage("message/send", parts);
        body["params"]["message"]["contextId"] = "ctx-9";
        var g = new Gateway("POST", Agent, body).User().Set("reva-session-key", "params.message.contextId").Allow().Run();
        Check.Equal("ctx-9", g.RtgA2a["threadId"], "thread from body path");

        var none = new Gateway("POST", Llm, Chat("hi"))
            .Header("traceparent", "00-11111111111111111111111111111111-2222222222222222-01")
            .User().Allow().Run();
        Check.Equal("11111111111111111111111111111111", none.RtgA2a["threadId"], "thread falls back to the trace id");

        var bad = new Gateway("POST", Llm, Chat("hi")).Header("X-Reva-Session-Id", "has space").User().Allow().Run();
        Check.Equal((string)bad.Plan["traceId"], bad.RtgA2a["threadId"], "unsafe session id replaced");
    }

    [Test]
    public static void TraceparentIsMintedWhenMissingOrInvalid()
    {
        foreach (var tp in new[] { null, "garbage", "00-00000000000000000000000000000000-2222222222222222-01", "ff-11111111111111111111111111111111-2222222222222222-01" })
        {
            var g = new Gateway("POST", Llm, Chat("hi")).User();
            if (tp != null) { g.Header("traceparent", tp); }
            g.Allow().Run();
            var sent = g.RtgCall.Headers["traceparent"];
            Check.True(System.Text.RegularExpressions.Regex.IsMatch(sent, "^00-[0-9a-f]{32}-[0-9a-f]{16}-01$"), "minted: " + sent);
            Check.True(sent != tp, "replaced " + tp);
            Check.Equal(sent, g.BackendHeader("traceparent"), "forwarded");
        }
        var off = new Gateway("POST", Llm, Chat("hi")).User().Set("reva-forward-traceparent", "false").Allow().Run();
        Check.Null(off.BackendHeader("traceparent"), "not forwarded when off");
    }

    // ---------------------------------------------------------------- decisions

    [Test]
    public static void DenyStatusAndMessageCanBeChanged()
    {
        var g = new Gateway("POST", Llm, Chat("hi")).User().Set("reva-deny-status", "451").Set("reva-deny-message", "Nope").Deny("policy P1").Run();
        Check.Equal(451, g.Refused.Status, "status");
        Check.Equal(new JObject { ["message"] = "Nope", ["reason"] = "policy P1" }, g.Refused.Json, "body");
    }

    [Test]
    public static void DecisionTable()
    {
        // (status, body, expected verdict, expected outcome)
        var cases = new List<(int, object, string, string)>
        {
            (200, new JObject { ["decision"] = true }, "pass", "allow"),
            (200, new JObject { ["decision"] = false }, "deny", "deny"),
            (200, new JObject { ["allowed"] = true }, "deny", "deny"),
            (200, "not json", "deny", "none"),
            (403, new JObject { ["decision"] = false }, "deny", "deny"),
            (403, new JObject { ["error_type"] = "POLICY_DENIED" }, "deny", "deny"),
            (403, "<html>WAF</html>", "deny", "none"),
            (401, new JObject { ["error_type"] = "USER_NOT_FOUND" }, "deny", "deny"),
            (401, new JObject { ["error"] = "bad token" }, "deny", "none"),
            (404, null, "deny", "none"),
            (429, null, "deny", "none"),
            (503, null, "deny", "none"),
            (422, new JObject { ["error"] = "bad" }, "deny", "rejected"),
        };
        foreach (var (status, body, verdict, outcome) in cases)
        {
            var g = new Gateway("POST", Llm, Chat("hi")).User().Answer(status, body).Run();
            var st = (JObject)g.Ctx.VariableStore["reva-rtg"];
            Check.Equal(outcome, (string)st["outcome"], status + " " + body + " outcome");
            Check.Equal(verdict, (string)st["verdict"], status + " " + body + " verdict");
            Check.Equal(1, g.RtgCalls.Count, status + " is not retried");
            if (outcome == "none") { Check.Equal("authorization service unavailable", g.Refused.Json["reason"], status + " reason"); }
            if (outcome == "rejected") { Check.Equal("authorization request rejected", g.Refused.Json["reason"], status + " reason"); }
        }
        var noReason = new Gateway("POST", Llm, Chat("hi")).User().Answer(403, new JObject { ["decision"] = false }).Run();
        Check.Equal("authorization denied by policy", noReason.Refused.Json["reason"], "default deny reason");
        var topReason = new Gateway("POST", Llm, Chat("hi")).User().Answer(403, new JObject { ["decision"] = false, ["reason"] = "top" }).Run();
        Check.Equal("top", topReason.Refused.Json["reason"], "top-level reason");
    }

    [Test]
    public static void MonitorModeLetsDeniesThroughButNotOutages()
    {
        var g = new Gateway("POST", Llm, Chat("hi")).User().Set("reva-monitor-mode", "true").Deny().Run();
        Check.Null(g.Refused, "monitor deny passes");
        Check.True(g.Traces.Any(t => t.Message.Contains("monitor mode: would deny")), "logged as would-deny");
        Check.Null(g.BackendHeader("Txn-Token"), "no token minted on a deny");

        var outage = new Gateway("POST", Llm, Chat("hi")).User().Set("reva-monitor-mode", "true").Answer(503, null).Run();
        Check.Equal(403, outage.Refused.Status, "outage still blocked");
    }

    [Test]
    public static void FailOpenCoversOutagesOnly()
    {
        var g = new Gateway("POST", Llm, Chat("hi")).User().Set("reva-fail-open", "true").Answer(503, null).Run();
        Check.Null(g.Refused, "outage passes");
        Check.Null(g.BackendHeader("Txn-Token"), "no token");
        Check.True(g.Traces.Any(t => t.Message.Contains("fail open")), "logged");

        var deny = new Gateway("POST", Llm, Chat("hi")).User().Set("reva-fail-open", "true").Deny().Run();
        Check.Equal(403, deny.Refused.Status, "policy deny still blocked");

        var rejected = new Gateway("POST", Llm, Chat("hi")).User().Set("reva-fail-open", "true").Answer(422, new JObject()).Run();
        Check.Equal(403, rejected.Refused.Status, "rejected request still blocked");
    }

    [Test]
    public static void TransportErrorsAreRetriedTwice()
    {
        var g = new Gateway("POST", Llm, Chat("hi")).User().Unreachable().Run();
        Check.Equal(3, g.RtgCalls.Count, "attempts");
        Check.Equal(403, g.Refused.Status, "blocked");
        Check.Equal("authorization service unavailable", g.Refused.Json["reason"], "reason");

        var recovers = new Gateway("POST", Llm, Chat("hi")).User().Unreachable().Allow("t").Run();
        Check.Equal(2, recovers.RtgCalls.Count, "attempts");
        Check.Null(recovers.Refused, "second attempt allowed");
        Check.Equal("t", recovers.BackendHeader("Txn-Token"), "token");
    }

    [Test]
    public static void A400IsRetriedOnceWithoutContext()
    {
        var body = Chat("hi");
        body["metadata"] = new JObject { ["team"] = "a" };
        var g = new Gateway("POST", Llm, body).User().Answer(400, new JObject { ["error"] = "bad context" }).Allow().Run();
        Check.Equal(2, g.RtgCalls.Count, "attempts");
        Check.Equal(new JObject { ["team"] = "a" }, g.RtgCalls[0].Json["rtg/a2a"]["context"], "first has context");
        Check.Null(g.RtgCalls[1].Json["rtg/a2a"]["context"], "second has none");
        Check.Null(g.Refused, "allowed");

        // Transport failures count across both bodies: the retry budget always ends in a verdict.
        var flaky = new Gateway("POST", Llm, body).User().Unreachable().Unreachable().Answer(400, new JObject()).Unreachable().Run();
        Check.Equal(4, flaky.RtgCalls.Count, "attempts");
        Check.Equal("none", (string)((JObject)flaky.Ctx.VariableStore["reva-rtg"])["outcome"], "no decision");
        Check.Equal(403, flaky.Refused.Status, "blocked");

        var noContext = new Gateway("POST", Llm, Chat("hi")).User().Answer(400, new JObject()).Run();
        Check.Equal(1, noContext.RtgCalls.Count, "no context: no retry");
        Check.Equal("rejected", (string)((JObject)noContext.Ctx.VariableStore["reva-rtg"])["outcome"], "outcome");
    }

    [Test]
    public static void ApprovalTokenIsSurfacedAndForwarded()
    {
        var answer = new JObject
        {
            ["decision"] = false,
            ["context"] = new JObject
            {
                ["reason"] = "needs a manager",
                ["obligations"] = new JArray(
                    new JObject { ["id"] = "o-0", ["approvable"] = false, ["hitl"] = new JObject { ["approval_token"] = "nope" } },
                    new JObject
                    {
                        ["id"] = "o-1",
                        ["approvable"] = true,
                        ["ask_details"] = new JObject { ["reason"] = "Refund over limit" },
                        ["hitl"] = new JObject { ["approval_token"] = "appr-1", ["token_id"] = "tid-1", ["expires_at"] = "2026-12-11T00:00:00Z" },
                    }),
            },
        };
        var g = new Gateway("POST", Mcp, ToolCall("refund", new JObject { ["amount"] = 900 }, 3)).User().Answer(403, answer).Run();
        Check.Equal(403, g.Refused.Status, "status");
        Check.Equal("appr-1", g.Refused.Headers["X-Reva-Approval-Token"], "token header");
        Check.Equal("Refund over limit", g.Refused.Headers["X-Reva-Approval-Message"], "message header");
        var data = (JObject)g.Refused.Json["error"]["data"];
        Check.Equal(true, (bool)data["approval_required"], "approval_required");
        Check.Equal("appr-1", data["approval_token"], "approval_token");
        Check.Equal("tid-1", data["token_id"], "token_id");
        Check.Equal("invokeTool", data["action"], "action");
        Check.Equal("Tool::refund", data["resource"], "resource");
        Check.Equal("Refund over limit", data["ask_reason"], "ask_reason");
        Check.Equal("needs a manager", data["reason"], "reason");

        var retry = new Gateway("POST", Mcp, ToolCall("refund", new JObject { ["amount"] = 900 }, 3)).User()
            .Header("X-Reva-Approval-Token", "appr-1").Allow().Run();
        Check.Equal("appr-1", retry.RtgCall.Headers["X-Reva-Approval-Token"], "forwarded to Reva");
        Check.Null(retry.BackendHeader("X-Reva-Approval-Token"), "stripped before the backend");
    }

    [Test]
    public static void ConditionalAllow()
    {
        var answer = new JObject { ["guardrails"] = new JObject { ["outcome"] = "conditional_allow", ["reason"] = "PII" }, ["token"] = "t" };
        var g = new Gateway("POST", Llm, Chat("hi")).User().Answer(200, answer).Run();
        Check.Equal(403, g.Refused.Status, "denied by default");
        Check.Equal("PII", g.Refused.Json["reason"], "reason");

        var allow = new Gateway("POST", Llm, Chat("hi")).User().Set("reva-conditional-allow", "true").Answer(200, answer).Run();
        Check.Null(allow.Refused, "allowed when set");
        Check.Equal("t", allow.BackendHeader("Txn-Token"), "token passed on");
    }

    [Test]
    public static void UnclassifiedTraffic()
    {
        var g = new Gateway("POST", "https://apim.example.test/orders", new JObject { ["sku"] = "x" }).Run();
        Check.Null(g.Refused, "skipped by default");
        Check.Equal(0, g.RtgCalls.Count, "not evaluated");

        var deny = new Gateway("POST", "https://apim.example.test/orders", new JObject { ["sku"] = "x" }).Set("reva-unclassified", "deny").Run();
        Check.Equal(403, deny.Refused.Status, "denied when set");
        Check.Equal("request is not a call Reva evaluates", deny.Refused.Json["reason"], "reason");

        var text = new Gateway("POST", "https://apim.example.test/orders", "sku=x", "application/x-www-form-urlencoded").Set("reva-unclassified", "deny").Run();
        Check.Equal(403, text.Refused.Status, "a body that is not JSON is unclassified too");

        foreach (var method in new[] { "GET", "DELETE" })
        {
            var bodyless = new Gateway(method, Mcp).Set("reva-unclassified", "deny").Run();
            Check.Null(bodyless.Refused, method + " without a body refused (the MCP stream and session end)");
            Check.Equal(0, bodyless.RtgCalls.Count, method + " evaluated");
        }
    }

    [Test]
    public static void MissingAuthTokenRefusesEverything()
    {
        var g = new Gateway("POST", Llm, Chat("hi")).User();
        g.NamedValues["reva-auth-token"] = " ";
        g.Run();
        Check.Equal(403, g.Refused.Status, "status");
        Check.Equal("Reva auth token is not configured", g.Refused.Json["reason"], "reason");
        Check.Equal(0, g.RtgCalls.Count, "Reva not asked");
    }

    [Test]
    public static void HostIsNormalised()
    {
        var g = new Gateway("POST", Llm, Chat("hi")).Set("reva-host", "https://tenant.reva.test/").User().Allow();
        g.NamedValues["reva-auth-token"] = "Bearer abc";
        g.Run();
        Check.Equal("https://tenant.reva.test/pdp/ai/access/ai/evaluation", g.RtgCall.Url, "url");
        Check.Equal("Bearer abc", g.RtgCall.Headers["X-API-Token"], "no double Bearer");

        var http = new Gateway("POST", Llm, Chat("hi")).Set("reva-host", "http://localhost:8080").User().Allow();
        http.Run();
        Check.Equal("http://localhost:8080/pdp/ai/access/ai/evaluation", http.RtgCall.Url, "scheme kept");

        var bare = new Gateway("POST", Llm, Chat("hi")).Set("reva-host", "rtg.example.test").User().Allow().Run();
        Check.Equal("https://rtg.example.test/pdp/ai/access/ai/evaluation", bare.RtgCall.Url, "https added");

        var blank = new Gateway("POST", Llm, Chat("hi")).Set("reva-host", " ").User().Allow().Run();
        Check.Equal("https://api.reva.ai/pdp/ai/access/ai/evaluation", blank.RtgCall.Url, "blank means the default");
    }

    [Test]
    public static void TimeoutCanBeChangedWithinLimits()
    {
        var g = new Gateway("POST", Llm, Chat("hi")).User().Set("reva-timeout", "2").Allow().Run();
        Check.Equal(2, g.RtgCall.Timeout, "set");
        var bad = new Gateway("POST", Llm, Chat("hi")).User().Set("reva-timeout", "900").Allow().Run();
        Check.Equal(5, bad.RtgCall.Timeout, "out of range falls back");
    }

    [Test]
    public static void DebugTraceOnlyWhenAsked()
    {
        var g = new Gateway("POST", Llm, Chat("secret prompt")).User().Allow().Run();
        Check.True(g.Traces.All(t => !t.Message.Contains("secret prompt")), "prompt not traced by default");
        Check.True(g.Traces.Any(t => t.Severity == "information" && t.Message.StartsWith("decision pass (allow")), "decision line");

        var d = new Gateway("POST", Llm, Chat("secret prompt")).User().Set("reva-debug", "true").Allow().Run();
        Check.True(d.Traces.Any(t => t.Severity == "verbose" && t.Message.Contains("secret prompt")), "prompt traced in debug");
    }

    // ---------------------------------------------------------------- context rules

    [Test]
    public static void ContextLeavesOutWhatRevaDoesNotAccept()
    {
        var jwt = Gateway.Jwt("x");
        var args = new JObject
        {
            ["ok_string"] = "fine",
            ["ok_bool"] = true,
            ["ok_whole_float"] = 3.0,
            ["decimal"] = 1.5,
            ["nothing"] = null,
            ["too_big"] = 123456789012345,
            ["api_key"] = "k",
            ["X-Api-Key"] = "k",
            ["nested"] = new JObject { ["password"] = "p", ["deep"] = new JObject { ["leaf"] = 1 } },
            ["principal"] = "spoof",
            ["thread_id"] = "spoof",
            ["bearer"] = "Bearer abc",
            ["jwt"] = jwt,
            ["mixed"] = new JArray(1, "a"),
            ["objects"] = new JArray(new JObject()),
            ["empty_list"] = new JArray(),
            ["empty_obj"] = new JObject(),
            ["version"] = "1.2.3",
            [" padded"] = "x",
        };
        var g = new Gateway("POST", Mcp, ToolCall("t", args)).User().Allow().Run();
        Check.Equal(new JObject
        {
            ["nested.deep.leaf"] = 1,
            ["ok_bool"] = true,
            ["ok_string"] = "fine",
            ["ok_whole_float"] = 3,
            ["version"] = "1.2.3",
        }, g.RtgA2a["context"], "context");
        var dropped = g.Plan["contextDropped"].Select(t => (string)t).ToList();
        foreach (var expected in new[] { "decimal (not a whole number)", "nothing (null)", "too_big (number too large)", "api_key (name looks like a credential)",
                     "nested.password (name looks like a credential)", "principal (name reserved)", "thread_id (name reserved)", "bearer (looks like a credential)",
                     "jwt (looks like a credential)", "mixed (mixed list)", "objects (list of objects or lists)", " padded (blank name)" })
        {
            Check.True(dropped.Contains(expected), "dropped " + expected + " in " + string.Join("; ", dropped));
        }
    }

    [Test]
    public static void ContextKeepsWhatFitsInNameOrder()
    {
        var args = new JObject();
        for (int i = 0; i < 80; i++) { args["k" + i.ToString("D2")] = i; }
        var g = new Gateway("POST", Mcp, ToolCall("t", args)).User().Allow().Run();
        var ctx = (JObject)g.RtgA2a["context"];
        Check.True(ctx.Count <= 64, "at most 64 pairs");
        Check.True(System.Text.Encoding.UTF8.GetByteCount(ctx.ToString(Newtonsoft.Json.Formatting.None)) <= 512, "at most 512 bytes");
        Check.Equal(0, (int)ctx["k00"], "first in name order kept");
        Check.True(ctx["k79"] == null, "last left out");

        var big = new JObject { ["a_long"] = new string('x', 500), ["b_small"] = 1 };
        var g2 = new Gateway("POST", Mcp, ToolCall("t", big)).User().Allow().Run();
        Check.Equal(new JObject { ["b_small"] = 1 }, g2.RtgA2a["context"], "a pair that does not fit is skipped, a later one still fits");
    }

    [Test]
    public static void ContextFlattensToEightLevels()
    {
        JObject nest = new JObject { ["leaf"] = "v" };
        for (int i = 0; i < 9; i++) { nest = new JObject { ["n"] = nest }; }
        var g = new Gateway("POST", Mcp, ToolCall("t", new JObject { ["root"] = nest, ["ok"] = new JObject { ["a"] = new JObject { ["b"] = "c" } } })).User().Allow().Run();
        Check.Equal(new JObject { ["ok.a.b"] = "c" }, g.RtgA2a["context"], "context");
        Check.True(g.Plan["contextDropped"].Any(t => ((string)t).EndsWith("(nested too deep)")), "too deep noted");
    }

    [Test]
    public static void DateLikeStringsStayStrings()
    {
        var g = new Gateway("POST", Mcp, ToolCall("t", new JObject { ["when"] = "2026-12-10T10:00:00Z" })).User().Allow().Run();
        // Newtonsoft turns an ISO date string into a Date token when it parses; what Reva receives must be the original text.
        Check.True(g.RtgCall.Body.Contains("\"context\":{\"when\":\"2026-12-10T10:00:00Z\"}"), "sent as the original string: " + g.RtgCall.Body);
        Check.True(g.RtgCall.Body.Contains("\"content\":\"when=2026-12-10T10:00:00Z\""), "prompt keeps the original text: " + g.RtgCall.Body);
    }

    // ---------------------------------------------------------------- the harness itself

    [Test]
    public static void HarnessRefusesWhatApiManagementRefuses()
    {
        var c = new ExpressionCompiler();
        void Refused(string expr, string expected)
        {
            try { c.Compile(new[] { expr }); }
            catch (InvalidOperationException e)
            {
                Check.True(e.Message.Contains(expected), "expected '" + expected + "' in: " + e.Message);
                return;
            }
            throw new AssertionFailed("compiled, but API Management would refuse: " + expr);
        }
        Refused("@(System.IO.File.Exists(\"/etc/passwd\"))", "System.IO.File");
        Refused("@(new System.Net.WebClient())", "System.Net.WebClient");
        Refused("@{ int F() { return 1; } return F(); }", "local functions");
        Refused("@{ object o = context; return o is not null; }", "CS8");
        Refused("@{ string s = null; s ??= \"x\"; return s; }", "CS8");
        c.Compile(new[] { "@(context.Request.Headers.GetValueOrDefault(\"a\", \"\").Length)" });
    }

    // ---------------------------------------------------------------- summarize

    [Test]
    public static void FirstHopModelCallIsSummarizedWithTheAnswer()
    {
        var g = new Gateway("POST", Llm, Chat("hi")).User().Header("X-Reva-Session-Id", "chat-1").Allow();
        g.Backend = _ => Gateway.Reply(200, new JObject
        {
            ["choices"] = new JArray(new JObject { ["message"] = new JObject { ["role"] = "assistant", ["content"] = "  Sunny.  " } }),
        });
        g.Run();
        var s = g.Summaries.Single();
        Check.Equal("https://api.reva.ai/pdp/ai/access/ai/trace/summarize", s.Url, "url");
        Check.Equal("POST", s.Method, "method");
        Check.Equal("Bearer gw-token", s.Headers["Authorization"], "auth");
        Check.Equal("AZURE-APIM", s.Headers["X-API-Origin-App"], "origin");
        Check.Equal("chat-1", s.Headers["X-Reva-Thread-Id"], "thread header");
        Check.Equal(new JObject { ["trace_id"] = (string)g.Plan["traceId"], ["thread_id"] = "chat-1", ["output"] = "Sunny." }, s.Json, "body");
    }

    [Test]
    public static void SummaryOutputShapes()
    {
        var shapes = new (object, string)[]
        {
            (new JObject { ["choices"] = new JArray(new JObject { ["text"] = "legacy" }) }, "legacy"),
            (new JObject { ["output_text"] = "responses" }, "responses"),
            (new JObject { ["output"] = new JArray(new JObject { ["content"] = new JArray(new JObject { ["type"] = "output_text", ["text"] = "r2" }) }) }, "r2"),
            (new JObject { ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = "claude" }) }, "claude"),
            (new JObject { ["weird"] = 1 }, "{\"weird\":1}"),
        };
        foreach (var (body, expected) in shapes)
        {
            var g = new Gateway("POST", Llm, Chat("hi")).User().Allow();
            g.Backend = _ => Gateway.Reply(200, body);
            g.Run();
            Check.Equal(expected, g.Summaries.Single().Json["output"], "output for " + body);
        }
        var big = new Gateway("POST", Llm, Chat("hi")).User().Allow();
        big.Backend = _ => Gateway.Reply(200, new JObject { ["output_text"] = new string('é', 10000) });
        big.Run();
        Check.True(System.Text.Encoding.UTF8.GetByteCount((string)big.Summaries.Single().Json["output"]) <= 16384, "capped at 16 KiB");
    }

    [Test]
    public static void SummaryNeverReadsStreamedMcpOrA2aBodies()
    {
        var stream = Chat("hi");
        stream["stream"] = true;
        var g = new Gateway("POST", Llm, stream).User().Allow();
        MessageBody respBody = null;
        g.Backend = _ => { var r = Gateway.Reply(200, "data: {}\n\n", "text/event-stream"); respBody = (MessageBody)r.Body; return r; };
        g.Run();
        Check.Equal(0, respBody.Reads, "streamed body not read");
        Check.Null(g.Summaries.Single().Json["output"], "no output");

        var mcp = new Gateway("POST", Mcp, ToolCall("t", new JObject())).User().Allow();
        MessageBody mcpBody = null;
        mcp.Backend = _ => { var r = Gateway.Reply(200, new JObject { ["jsonrpc"] = "2.0", ["result"] = new JObject() }); mcpBody = (MessageBody)r.Body; return r; };
        mcp.Run();
        Check.Equal(0, mcpBody.Reads, "MCP body not read");
        Check.Equal(1, mcp.Summaries.Count, "still summarized");
        Check.Null(mcp.Summaries.Single().Json["output"], "no output");
    }

    [Test]
    public static void SummaryIsSkippedWhenNotWanted()
    {
        var off = new Gateway("POST", Llm, Chat("hi")).User().Set("reva-summarize", "false").Allow().Run();
        Check.Equal(0, off.Summaries.Count, "switched off");
        var skipped = new Gateway("POST", "https://apim.example.test/orders", new JObject()).Run();
        Check.Equal(0, skipped.Summaries.Count, "not evaluated");
        var failOpen = new Gateway("POST", Llm, Chat("hi")).User().Set("reva-fail-open", "true").Answer(503, null).Run();
        Check.Equal(1, failOpen.Summaries.Count, "a call that went through on fail-open is still summarized");
        var error = new Gateway("POST", Llm, Chat("hi")).User().Allow();
        error.Backend = _ => Gateway.Reply(500, new JObject { ["error"] = "x" });
        error.Run();
        Check.Equal(1, error.Summaries.Count, "an upstream error is still summarized");
        Check.Null(error.Summaries.Single().Json["output"], "without output");
    }
}
