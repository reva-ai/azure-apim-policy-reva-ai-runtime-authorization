# Reva AI Runtime Authorization — Azure API Management policy

Authorizes LLM, MCP and A2A traffic passing through Azure API Management by
evaluating every call against [Reva Trust Guardian](https://reva.ai), Reva's
policy decision point. A call reaches its backend only when policy allows it.

Like the Kong AI Gateway policy and the LiteLLM guardrail, it evaluates the
**delegation chain**: the hops of one agent turn are correlated on a shared
`traceparent` and the turns of one chat on a session id, so a policy can be
written against what an agent is doing across a conversation rather than one
request in isolation. All three speak the same contract, so one Reva tenant and
one set of policies serve every gateway.

Works with the classic and v2 tiers (Developer, Basic, Standard, Premium, Basic
v2, Standard v2, Premium v2) and the self-hosted gateway. It is not for the
Consumption tier (a 16 KiB policy limit, and no MCP or A2A APIs) or for the
separate Azure AI Gateway resource, which has no XML policies.

## What's in this repository

| Path | Contents |
|---|---|
| `policy/reva-authorize.xml` | Inbound fragment: classifies the call, asks Reva, allows or refuses |
| `policy/reva-summarize.xml` | Outbound fragment: tells Reva the turn is complete |
| `deploy/main.bicep` | Creates the `reva-auth-token` named value and the two fragments on an existing instance |
| `examples/` | Where the fragments go: All APIs scope, and a product of MCP servers and agents |
| `tests/Harness/` | Offline tests: runs the fragments' real C# expressions against a fake Reva |
| `tools/check-package.py` | Release gate |

API Management has no plugin runtime, so this is policy only: two fragments of
policy XML with C# policy expressions, and one named value.

## Install

**Bicep** (creates the named value and fragments; changes no policy):

```sh
az deployment group create -g <resource group> -f deploy/main.bicep \
  -p apimName=<instance> keyVaultSecretId=https://<vault>.vault.azure.net/secrets/reva-auth-token
```

Pass `revaAuthToken=<token>` instead of `keyVaultSecretId` to store the token as
a secret named value. With Key Vault, the instance's managed identity needs the
**Key Vault Secrets User** role on the secret.

**Portal.** Under **APIs > Named values**, add `reva-auth-token` (secret, or
Key Vault). Under **APIs > Policy fragments**, create
`reva-authorize` and `reva-summarize` and paste each file from `policy/`.

## Turn it on

Include the fragments at the scope that should be checked — All APIs, a product,
or one API:

```xml
<inbound>
    <!-- authenticate first: validate-jwt or validate-azure-ad-token -->
    <set-variable name="reva-monitor-mode" value="true" />   <!-- report only, to start -->
    <include-fragment fragment-id="reva-authorize" />
    <base />
</inbound>
<outbound>
    <base />
    <include-fragment fragment-id="reva-summarize" />
</outbound>
```

Start in monitor mode and check the decision log in Reva, then remove the
`reva-monitor-mode` line. See [`examples/`](examples/).

Include `reva-authorize` once per request: at one scope, not at both All APIs
and an API under it. Do not put it in the policy document of an MCP server that
Agent 365 manages, because Agent 365 writes its own policies there; use the
product or All APIs scope.

## What it evaluates

The request body decides what a call is. The path is used only for the A2A REST
binding, the Responses API and an Azure OpenAI deployment name.

| Request | Reva action | Resource | Prompt sent |
|---|---|---|---|
| JSON-RPC `tools/call` (MCP), POST | `invokeTool` | `Tool`, id `params.name`, endpoint = backend | the arguments as `name=value, …` |
| JSON-RPC `message/send`, `message/stream`, `SendMessage`, `SendStreamingMessage` (A2A), POST | `invokeAgent` | `Agent`, id and endpoint = backend | the message's text parts, and data parts as JSON (8 KiB each) |
| POST `…/message:send` or `…/message:stream` (A2A REST) | `invokeAgent` | as above | as above |
| A body with `messages` (chat completions, Anthropic Messages), or `input` on `…/responses` | `invokeModel` | `Model`, id = `model`, else the deployment in the path, else `unknown-model` | the newest user message with text |
| Anything else | — | not evaluated; refused instead when `reva-unclassified` is `deny` and it has a body | |

Other MCP and A2A methods (`initialize`, `tools/list`, `tasks/get`, …) are not
evaluated. A JSON-RPC batch that contains a call above is refused. The backend is
the API's service URL as `scheme://host[:port]`; set `reva-endpoint` when that is
not how Reva knows the server.

The subject of a first call is the user the JWT names, or the agent acting for
the user when the JWT names one, with the user as the principal (see
[Who the call is evaluated as](#who-the-call-is-evaluated-as)). That holds for a
model, an MCP and an A2A call alike. A later hop sends neither subject nor
principal: Reva takes both from the transaction token.

Name/value pairs from the body are sent as `context` so a policy can match them:
an MCP call's `arguments`, `_meta` and other `params`; an A2A request's, message's
and parts' `metadata`; a model call's `metadata` and call settings
(`temperature`, …). Reva accepts strings, true/false, whole numbers and lists of
one of those, up to 64 pairs and 512 bytes in name order. Credential-like names
and values and names Reva reserves are left out. If Reva still refuses the
context, the call is evaluated once more without it.

## What callers must send

| Header | When | |
|---|---|---|
| `Authorization: Bearer <user JWT>` | first call of a turn | Names the user: claim `reva-user-claim`, default `oid`. Names the agent acting for the user too, when it carries one: claim `reva-actor-claim`, default `act.sub` (see [Who the call is evaluated as](#who-the-call-is-evaluated-as)). **The policy decodes the JWT but does not verify it, or the agent it names** — validate it first with `validate-jwt` or `validate-azure-ad-token`. A first call without one is refused with `401`. |
| `Txn-Token: <token>` | every call after the first | The token that arrived on the request you are handling, exactly as received, on every call you make while handling it, however many calls that is (see [Which token to send](#which-token-to-send)). The legacy names `X-Transaction-Token` and `X-REVA-TOKEN` are read too, in that order, after `Txn-Token`. |
| `traceparent` | every call of a turn | W3C trace context; one trace per turn. Minted when missing or invalid. |
| `X-Reva-Session-Id: <chat id>` | first call of a turn | The chat thread, so Reva can attach earlier turns. Without it the trace id is used. |
| `X-Reva-Approval-Token` | retry after an approval | Sent to Reva, removed before the backend. |

On an allow the backend receives `Txn-Token` and `X-REVA-TOKEN` (a token Reva
issued for the backend) and `traceparent`. When `reva-summarize` is included, the
caller also gets `Txn-Token` and `X-REVA-TOKEN` on the response. That token is
issued for the service the call went to, not for the caller, so the caller does
not send it on its next call.

### Who the call is evaluated as

On a first call the user comes from the JWT (`reva-user-claim`). When the same
token names an agent acting for the user, the call is the agent's: the agent is
the subject and the user is the principal, and Reva records the call as the
agent's (`transmission.role` `agent`) rather than the user's. A token that names
no agent is evaluated as the user's own call: the user is both subject and
principal.

An OAuth token exchange token (RFC 8693) names both: the user in the claim
`reva-user-claim` reads, and the agent in `act`. `reva-actor-claim` (default
`act.sub`) reads the agent. For a token whose user claim is `cust-1001` and whose
`act` is `{ "sub": "billing-agent" }`, the call is evaluated as the agent
`billing-agent` acting for the user `cust-1001`, so a Reva policy can treat a
customer and that customer's agent differently. When `act` is nested, the dotted
path reads the outermost one: it is the current actor, and the ones inside it are
prior actors. If `act` is not an object, or has no `sub` that is a non-empty
string or a whole number, the token names no agent.

If your sign-in names the agent only by its OAuth client, set
`reva-actor-client-claim` to `azp` or `client_id`. Its value then names the agent
when the token has no `act`, unless it equals the user. Set it only on a route
whose callers are all agents: a person's own app has an OAuth client too, and
every call from it would be taken for an agent's.

The policy reads the agent from the JWT and nowhere else, so nothing in the
request body (an MCP call's arguments or `_meta`, an A2A message's metadata) can
name one. It does not verify who the agent is, any more than it verifies the
user: validate the token first with `validate-jwt` or `validate-azure-ad-token`,
so the claims are the ones your sign-in issued. Register the agent in Reva under
the id the token carries, so a Reva policy can match it. Only a first call is read
this way. A later hop carries `Txn-Token`, Reva takes the agent and the user from
it, and the policy sends neither, even when the call also carries a JWT with
`act`.

### Which token to send

An agent sends the `Txn-Token` that arrived on the request it is handling, and it
sends that same token on every call it makes while handling that request: a
model call, an MCP call, a call to another agent, in any order and in any number.
For example, agent A receives token A, then calls a model, an MCP server and
agent B:

```
agent A  ->  model        Txn-Token: <token A>    (from the request A received)
agent A  ->  MCP server   Txn-Token: <token A>    (the same token again)
agent A  ->  agent B      Txn-Token: <token A>    (the same token again)
agent B  ->  model        Txn-Token: <token B>    (from the request B received)
```

On each allow the backend receives a token issued for it, so agent B receives
token B and sends it on its own calls. Agent A never sends token B.

Don't read the token from a response and send it on the next call. Reva takes the
calling agent from the token, so a token issued for the model makes the next call
look as if the model made it: Reva records the model as the caller, and the
trace shows the hops as unconnected.

The token is short-lived, and Reva sets the lifetime for your deployment. One
token serves all of an agent's calls for a request, so the lifetime has to cover
the whole time the agent spends on it.

## Settings

One named value, created by `deploy/main.bicep`:

| Named value | |
|---|---|
| `reva-auth-token` | The Reva auth token, from the Reva console under Settings. Secret or Key Vault. Without it every evaluated call is refused. |

Everything else is optional: a `set-variable` before the include, at any scope,
so one API can differ from the rest.

| Variable | Default | |
|---|---|---|
| `reva-host` | `api.reva.ai` | Reva host or base URL, for a tenant elsewhere; `https://` is added when there is no scheme. |
| `reva-monitor-mode` | `false` | `true`: a call policy denies goes through and is logged. A call with no decision is still refused unless `reva-fail-open` is on. |
| `reva-fail-open` | `false` | `true`: a call goes through when Reva cannot decide (unreachable, timeout, `401`, `404`, `408`, `413`, `424`, `425`, `429`, `5xx`, an unreadable answer). |
| `reva-deny-status` | `403` | Status of a refusal (100–599). |
| `reva-deny-message` | `Blocked by Reva` | `message` of a refusal. |
| `reva-user-header` | `Authorization` | Header holding the user's JWT, when the caller's own credential uses `Authorization`. `Bearer ` is optional. |
| `reva-user-claim` | `oid` | Claim naming the user. An exact key first, then a dotted path (`realm_access.user`). Always sent to Reva as `X-Principal-Claim` (`oid` included) with the user's JWT, so Reva reads the same claim and stores that user in the transaction token that later hops carry. Reva reads the claim by its exact name, so use an exact claim name, not a dotted path. |
| `reva-actor-claim` | `act.sub` | Claim, in the same JWT, naming the agent acting for the user on a first call. An exact key first, then a dotted path; with the default, the outermost `act` of an OAuth token exchange token. A token with no value there names no agent. |
| `reva-actor-client-claim` | none | Claim holding the OAuth client (`azp`, `client_id`) that names the agent when the token has no value at `reva-actor-claim`, unless it equals the user. Set it only on a route whose callers are all agents. |
| `reva-groups-claim` | none | Claim with the user's groups, sent as `UserGroup` parents. |
| `reva-session-key` | `X-Reva-Session-Id` | Header, else body field or dotted path (`params.message.contextId`), holding the chat id. |
| `reva-prompt-key` | `content` | Key the prompt is sent under. |
| `reva-endpoint` | backend URL | Endpoint for `Tool` and `Agent` resources. |
| `reva-unclassified` | `skip` | `deny`: refuse a request with a body that is none of the calls above. |
| `reva-conditional-allow` | `false` | `true`: let a guardrail `conditional_allow` through. |
| `reva-forward-traceparent` | `true` | Send `traceparent` to the backend. |
| `reva-summarize` | `true` | Run `reva-summarize` for this scope. |
| `reva-timeout` | `5` | Seconds per call to Reva (1–60). |
| `reva-debug` | `false` | Trace the request sent to Reva, prompt included, at `verbose`. |

## Decisions

| Reva answers | Outcome |
|---|---|
| 2xx with `decision: true` | allow |
| 2xx with `decision: false`, or any other 2xx JSON without `decision: true` | deny |
| 403 with `decision` or `error_type` | deny |
| 401 with `error_type` `USER_NOT_FOUND` or `USER_DISABLED` | deny |
| 2xx with `guardrails.outcome: conditional_allow` | deny, unless `reva-conditional-allow` |
| a deny with an approvable obligation | deny with an approval token (below) |
| 400 after a request that carried context | evaluated again without context |
| other 4xx | refused, even with `reva-fail-open` |
| unreachable, timeout (retried twice), 401, 403 without a decision, 404, 408, 413, 424, 425, 429, 5xx, unreadable | no decision: refused unless `reva-fail-open` |

A refusal is `reva-deny-status` with `{"message": "...", "reason": "..."}`. For a
JSON-RPC request (MCP, A2A) it is a JSON-RPC error with the request's `id`, code
`-32003` and the reason in `error.data`. A first call with no usable user is
refused with `401` before Reva is asked, whatever the mode.

**Human approval.** When Reva denies with an approvable obligation, the refusal
carries `approval_required`, `approval_token`, `token_id`, `expires_at`,
`action`, `resource` and `ask_reason`, and the headers `X-Reva-Approval-Token`
and `X-Reva-Approval-Message`. Once a person approves, the caller sends the same
request again with `X-Reva-Approval-Token`.

Every evaluated call writes one `trace` record (source
`reva-ai-runtime-authorization`, severity `information`) with the outcome, the
action and resource and the trace id, never the prompt. It reaches Application
Insights when the API's diagnostic setting logs `information`.

## Summarize

`reva-summarize` posts `trace_id` and `thread_id` to
`/pdp/ai/access/ai/trace/summarize` after the first call of a turn that went
through, without waiting for an answer, so later turns of the thread see this
one. It sends the answer text only for a model call that did not ask to stream.
It never reads the response of an MCP, A2A or streamed call, because reading it
would make API Management buffer the response.

## Things to confirm on a live instance

The offline tests run every expression and every documented policy rule, but
these behaviours are not documented by Microsoft and need a live check before
general release:

- `set-header` with `exists-action="delete"` inside `send-request` leaves the
  header out of the request (used for the optional Reva headers).
- Multi-line `@{ }` expressions with `/* */` comments in an attribute are
  accepted when a fragment is saved with `format: rawxml`.
- A request body over the v2 tiers' 2 MiB buffer limit: what
  `Body.As<string>(preserveContent: true)` does.
- An MCP server exported from a REST API: that `context.Api.ServiceUrl` and the
  JSON-RPC body are what the fragment sees on `tools/call`.
- `send-one-way-request` in outbound on a self-hosted gateway that already has one.

## Building and testing

```sh
python3 tools/check-package.py --tests
```

runs the static checks and the offline tests (needs the .NET SDK). The tests
compile every policy expression the way API Management does — C# 7, only the
.NET types API Management allows — and run the fragments against stubbed
`context` objects, a fake Reva and a fake backend:

```sh
dotnet run --project tests/Harness            # all tests
dotnet run --project tests/Harness -- Mcp     # tests whose name contains "Mcp"
```
