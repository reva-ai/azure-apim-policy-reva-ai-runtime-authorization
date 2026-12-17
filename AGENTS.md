# AGENTS.md

Guidance for AI coding agents. It covers two jobs: building an agent that calls
through Azure API Management with the Reva policy, and changing this repository.

## Building an agent that calls through API Management

The policy fragments in `policy/` evaluate every model, MCP and agent-to-agent
call that API Management serves. An agent you write has to send the right headers
on each call. The reference is
[`README.md`](README.md#what-callers-must-send).

1. **First call of a turn.** Send the end user's JWT unchanged, in
   `Authorization: Bearer <JWT>`. Also send a `traceparent` and the chat id
   (`X-Reva-Session-Id`). A token that names the acting agent at `act.sub` (an
   OAuth token exchange token) makes the call the agent's, with the user as the
   principal. The agent comes from the token, never from a message body, so
   putting an agent id in a request names no one.
2. **Every call after that.** Send the `Txn-Token` that arrived on the request you
   are handling. Send that same token on every call you make while handling the
   request: a model call, an MCP call, a call to another agent, in any order and in
   any number.
3. **Never use a token from a response.** When `reva-summarize` is included,
   the policy also returns `Txn-Token` and `X-REVA-TOKEN` on the response of an
   allowed call. That token is issued for the service the call went to (the model,
   the MCP server), not for you. Reva takes the calling agent from the token, so
   sending it on your next call records that service as the caller. Don't read it,
   don't store it, don't replace your token with it.
4. **Never put a token in a message body or create one.** When you call another
   agent, that agent's backend receives its own token on the request. It sends its
   own token on its own calls.
5. **`traceparent`.** Keep the turn's trace id on every call.

In code, the token is read once, from the inbound request, and never reassigned:

```python
class Turn:
    def __init__(self, txn_token: str) -> None:
        self.txn_token = txn_token  # from the inbound request's Txn-Token header

    def post(self, url: str, **kwargs):
        headers = {"Txn-Token": self.txn_token, **kwargs.pop("headers", {})}
        return httpx.post(url, headers=headers, **kwargs)
        # Do not assign self.txn_token from the response.
```

## Changing this repository

- **Wording.** Say "policy fragment" or "the policy", as the README does. Use
  American English.
- **Checks.** `python3 tools/check-package.py --tests` runs the static checks and
  the offline policy tests. It needs the .NET SDK. Without the SDK,
  `python3 tools/check-package.py` runs the static checks only.
- **Version.** One version appears everywhere (the fragment comments, the Bicep
  descriptions, the `User-Agent` sent to Reva). The check fails if they disagree.
- **Fragments.** No `//` comments inside an expression, ASCII only, and no
  section tags or `<base/>` in a fragment. The check enforces all three.
