---
title: "Issue #70 research: service destinations and provider-hosted web/MCP evidence"
description: Where the pinned Copilot SDK and runtime expose service endpoints and effective MCP and web policy without a model request.
ms.date: 2026-12-28
---

## Scope

Issue #70 needs three things. First, the exact Copilot service destinations
for an authenticated fixed-model Run through the app-owned proxy. Second,
verifiable evidence that runtime web, local/remote MCP and provider-hosted web
and MCP are unavailable. Third, all of this must be readable before any model
request. Pinned versions: `Microsoft.Copilot.SDK` 2.0.16, runtime 1.0.129
(protocol 4), archive SHA-256
`1024a7b2e52576173bb07773a19078d38500110f46d72ec6b167de18020f9e03`
(re-verified on the cached archive).

Sources: the SDK XML documentation and reflected types in the
`microsoft.copilot.sdk` 2.0.16 package, and strings in the pinned runtime
archive (`cli-main.js`, `prebuilds/linux-x64/runtime.node`,
`changelog.json`).

## Findings

### Service destinations

* `client.Rpc.Account.GetCurrentAuthAsync().AuthInfo.CopilotUser`
  (`CopilotUserResponse`) mirrors the `/copilot_internal/v2/token` user
  response. `Endpoints` gives `Api`, `Proxy`, `Telemetry`, `OriginTracker` and
  `Exp` URLs, and `CopilotPlan` gives the plan string (`individual`,
  `business`, `enterprise`). The runtime fetches it after authentication, so
  the GitHub API host must be reachable first.
* The [Copilot allowlist reference](https://docs.github.com/copilot/reference/copilot-allowlist-reference)
  documents per-plan hosts such as `api.enterprise.githubcopilot.com`.
  Wildcards such as `*.githubcopilot.com` are broader than needed.
* MXC sets `http_proxy` in the WSLc workload (#5 probe `proxy_env=set`) and
  refuses DNS there. The runtime therefore sends `CONNECT <hostname>:443`. The
  #49 proxy rejects every hostname (`hostname-not-supported`), so the service
  destinations have to be names, resolved on the host.
* Exact destinations are established empirically. A credentialed preflight
  runs with a deny-all service allowlist and records every attempted
  `CONNECT` host; the minimal working set is then compared with
  `CopilotUser.Endpoints` and the docs. Telemetry is disabled in the agent
  (`COPILOT_TELEMETRY_DISABLED=true`), so its endpoint is not required.

### MCP (local, remote and built-in GitHub MCP)

* `CopilotUserResponse.IsMcpEnabled` (`bool?`) is the account's effective
  MCP entitlement, readable after authentication without a model request.
* `session.Rpc.Mcp.GetThirdPartyPolicyAsync()` (`bool`) reports whether
  account policy permits third-party MCP servers for the session, without
  starting servers.
* `session.Rpc.Mcp.ListConfiguredAsync()` (used by #5) lists every configured
  server, enabled or disabled, including the built-in `github-mcp-server`.
  `session.Rpc.Mcp.ListAsync()` confirms that nothing was materialized.
* The built-in GitHub MCP server is remote (`ManagedMcpServerConfig.Url`,
  streamable HTTP) and is served from the Copilot API host family. Allowing
  the API host by name therefore can't block it at the proxy. Instead it is
  excluded by configuration, account policy and tool-set evidence.

### Web (runtime and provider-hosted)

* Runtime `web_fetch` and `web_search` are built-in tools. The session exposes
  only the six host-owned tools (`AvailableTools`, `OverridesBuiltInTool`),
  verified before and after initialization by #5. The agent proxy also denies
  every host outside the service allowlist, so a runtime fetch can't reach
  arbitrary sites.
* `github-mcp-server/web_search` is a GitHub MCP tool. It is unavailable when
  no MCP server is configured or materialized.
* The runtime also supports a provider-hosted `web_search` server tool on the
  `openai-responses` provider (`assistant.server_tool_progress`,
  `response.web_search_call.*`, `AssistantMessageData.ServerTools`). In
  `runtime.node` it is gated by the `NATIVE_WEB_SEARCH`
  (`copilot_cli_native_web_search`) feature flag, by a per-model capability
  (`/capabilities/supports/web_search`) and by inheritance from the GitHub
  MCP `web_search` tool (`native_web_search_inherited_mcp`). The typed SDK
  `ModelCapabilitiesSupports` has no web-search field.
* `session.Rpc.FeatureFlags.ReadAsync(flags: ["NATIVE_WEB_SEARCH"])` returns
  the session's effective value (`Flags`: `IDictionary<string,bool>`) without
  a model request. Unknown or unset values are absent; absent is treated as
  unreadable.
* Hosted web search runs inside the provider. Its use shows up only as
  `assistant.server_tool_progress` events or `serverTools` on
  `assistant.message`, so the Run can audit after the fact but can't prevent
  it at the network layer.

## Evidence standard adopted (decision D2: read effective policy)

Before any model request, preflight and Run block unless every item below
holds:

1. `CopilotUser.CopilotPlan == "enterprise"` and
   `CopilotUser.IsMcpEnabled == false`. Null or any other value counts as
   unverified.
2. `GetThirdPartyPolicyAsync()` returns `false`.
3. `ListConfiguredAsync` is empty and `ListAsync` shows zero materialized
   servers, before and after tool initialization (from #5).
4. `NATIVE_WEB_SEARCH` reads `false` for the session. Absent or `true`
   blocks.
5. Tools are exactly the six host-owned definitions before and after
   initialization, with no `web_fetch`, `web_search` or MCP tool (from #5).
6. The agent proxy allows only the pinned service hostnames, and denies
   unknown hostnames, IPv4 literals outside the Task allowlist, and direct
   egress.

During the Run, any `assistant.server_tool_progress` event or
`serverTools` entry fails the Run outcome, as does a non-host-owned tool
request.

Option-setting alone (for example, overriding `NATIVE_WEB_SEARCH`) does not
count as evidence. Only values read back from the runtime are recorded.

## Open risks

* If the account reports `IsMcpEnabled == true`, third-party MCP enabled, or
  `NATIVE_WEB_SEARCH` enabled or unreadable, the Run is blocked until an
  enterprise admin changes the policy (D3: the user has no policy control).
* The flag read reflects runtime gating, not provider enforcement. The
  post-Run event audit is the backstop and turns any hosted-tool use into a
  failed Run rather than a passing one.
