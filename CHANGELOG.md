# Changelog

## 2.1.1

- Sends `X-Principal-Claim` to Reva on every call that carries the user's JWT.
  Its value is `reva-user-claim` (default `oid`), so Reva reads the user from the
  same claim the policy is set to and stores that user in the transaction token
  that later hops carry. Reva does not trust a principal in the request body, so
  before this a non-default claim never reached it. No header is sent when the
  call has no user JWT. Reva reads the claim by its exact name: a dotted path such
  as `realm_access.user` is not supported by Reva, and a call using one is
  denied.

## 2.1.0

- Names the agent acting for the user on the first call of a turn. When the
  user's JWT has a value at `reva-actor-claim` (default `act.sub`, the current
  actor of an OAuth token exchange token; with nested `act` it is the outermost),
  the policy sends that agent as the subject (type `Agent`) and the user as the
  principal, and records the call as the agent's (`transmission.role` `agent`)
  rather than the user's, as the Kong policy (2.4.0) does, so a Reva policy can
  treat a user and the user's agent differently. A token that names no agent is
  evaluated as before: the user is both subject and principal. A later hop is
  unchanged. It applies to model, MCP and A2A calls alike.
- Adds `reva-actor-client-claim` (unset by default). When set, for example to
  `azp` or `client_id`, its value names the agent when the token has no `act`,
  unless it equals the user. Set it only on a route whose callers are all agents.
- The agent is read from the user's JWT only, never from the request body.

## 2.0.0

- Sets the version to 2.0.0. The fragments behave as in 1.1.0; only the version
  in the fragment comments, the `User-Agent` sent to Reva and the Bicep
  descriptions changes.

## 1.1.0

- Uses the draft `Txn-Token` header for the transaction token, as the Kong
  policy (2.3.2), the LiteLLM guardrail and the AgentCore interceptor do. An
  inbound token is read from `Txn-Token`, then `X-Transaction-Token`, then
  `X-REVA-TOKEN`, the order Reva reads them in, and is sent to Reva as
  `Txn-Token`. On an allow the token Reva issued is set on the backend request
  as `Txn-Token` and `X-REVA-TOKEN`; `X-Transaction-Token` is no longer set.
- `reva-summarize` also returns that token to the caller as `Txn-Token` and
  `X-REVA-TOKEN` on the response, as the Kong policy does.

## 1.0.0

First release of Reva AI Runtime Authorization for Azure API Management (classic
and v2 tiers). Two policy fragments and one named value:

- `reva-authorize` (inbound) asks Reva whether an LLM call, an MCP `tools/call`
  or an A2A send-message request may go through, and refuses it when policy says
  no. Speaks the same contract as the Kong AI Gateway policy and the LiteLLM
  guardrail, so one Reva tenant and one set of policies serve all three.
- `reva-summarize` (outbound) tells Reva that a turn is complete.
- `deploy/main.bicep` creates the named value `reva-auth-token` (secret or from
  Key Vault) and both fragments. The Reva host is an optional setting,
  `reva-host`, defaulting to `api.reva.ai`.

Differences from the Kong policy:

- The user claim defaults to `oid`, the Entra object id Reva's Entra connector
  keys users by. Kong defaults to `sub`.
- A first call with no session id uses the trace id as its thread, so every
  first call names a thread.
- A JSON-RPC batch that carries a `tools/call` or A2A send-message is refused
  rather than passed unchecked.
- A request body is read whatever its `Content-Type` says.
- Human approval: a deny that carries an approvable obligation returns the
  approval token, and a retry with `X-Reva-Approval-Token` is forwarded to
  Reva, as in the AgentCore Gateway interceptor.
- Groups can be sent as `UserGroup` parents (`reva-groups-claim`).
- The model of an Azure OpenAI call comes from the deployment in the path
  when the body names none.
