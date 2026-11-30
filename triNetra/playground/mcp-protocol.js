// supabase/functions/_shared/mcp-protocol.js
//
// Protocol rules of MCP's Streamable HTTP transport that strict clients enforce. The gateway speaks
// two generations side by side:
//   - the handshake generation (initialize / notifications/initialized), used by Claude, and
//   - the stateless generation (spec 2026-07-28, SEP-2575), used by ChatGPT's connector: no
//     initialize, a server/discover that advertises supportedVersions, every result carrying
//     resultType, list results carrying ttlMs and cacheScope, and server identity in result _meta.
// Pure functions, unit tested (tests/mcp-protocol.test.js).

// Newest first. 2026-07-28 and 2025-11-25 are accepted on the MCP-Protocol-Version header.
export const SUPPORTED_PROTOCOL_VERSIONS = ['2026-07-28', '2025-11-25', '2025-06-18', '2025-03-26', '2024-11-05'];

// What a legacy `initialize` answers when the client asks for a version we do not know.
const LEGACY_DEFAULT_VERSION = '2025-06-18';

export const UNSUPPORTED_PROTOCOL_VERSION = -32022;

export function negotiateProtocolVersion(requested) {
  return SUPPORTED_PROTOCOL_VERSIONS.includes(requested) ? requested : LEGACY_DEFAULT_VERSION;
}

// A JSON-RPC notification expects no response body. The transport answers it with
// HTTP 202 Accepted and nothing else; replying 200 with {"id": null, "result": {}} is
// invalid JSON-RPC and fails strict clients.
export function isNotification(method) {
  return typeof method === 'string' && method.startsWith('notifications/');
}

// The MCP-Protocol-Version header is optional for the handshake generation and mandatory for the
// stateless one. A present but unknown version gets the spec's UnsupportedProtocolVersion error,
// so the client can pick one of `supported` and retry. Returns null when the request may proceed.
export function protocolHeaderProblem(headerValue) {
  if (!headerValue) return null;
  if (SUPPORTED_PROTOCOL_VERSIONS.includes(headerValue)) return null;
  return {
    code: UNSUPPORTED_PROTOCOL_VERSION,
    message: `Unsupported protocol version: ${headerValue}`,
    data: { supported: [...SUPPORTED_PROTOCOL_VERSIONS], requested: headerValue },
  };
}

// Every result carries resultType ("complete" unless it is an interim multi round-trip result, which
// this server never produces) and, as a SHOULD, the server's identity in _meta.
export function resultEnvelope(result, serverInfo) {
  const base = result && typeof result === 'object' && !Array.isArray(result) ? result : { value: result };
  return {
    resultType: 'complete',
    ...base,
    _meta: { ...(base._meta ?? {}), 'io.modelcontextprotocol/serverInfo': serverInfo },
  };
}

// Freshness hints for the tools/list surface. All users receive the same full tool list
// (access is enforced at tools/call time), so cacheScope is always 'public'.
export const LIST_CACHE_HINTS = { ttlMs: 60_000, cacheScope: 'public' };

// server/discover. supportedVersions, capabilities and instructions are the spec fields. serverInfo
// stays top-level as well as in _meta, and `tools` / `protocolVersion` are kept, so clients written
// against the earlier drafts of this method still read what they expect.
export function discoverResult({ capabilities, serverInfo, instructions, tools }) {
  return {
    supportedVersions: [...SUPPORTED_PROTOCOL_VERSIONS],
    protocolVersion: SUPPORTED_PROTOCOL_VERSIONS[0],
    capabilities,
    serverInfo,
    ...(instructions ? { instructions } : {}),
    tools,
  };
}
