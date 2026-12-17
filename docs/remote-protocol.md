# Talking to a REMOTE Hermes gateway (from the Electron app's source)

How the official Hermes desktop app (Electron) registers, signs in to, dials and uses a **Remote gateway** (connection
kind `remote`: an `http(s)://` URL over LAN, Tailscale or the internet), so a C# client can implement it without
guessing. Complements, does not repeat: [gateway-protocol.md](gateway-protocol.md) (local ticket dial, frame format,
heartbeat, `client.capabilities`) and [chat-protocol.md](chat-protocol.md) (sessions, streaming, prompts).

Citation prefixes (all inside the `hermes-agent` repo, line numbers from the checkout this was read against; they will
drift): `E:` = `apps/desktop/electron/`, `R:` = `apps/desktop/src/`, `SH:` = `apps/shared/src/`, `PY:` = repo root
(Python server). Placeholders: `<gateway-url>` = the saved base URL, `<base>` = its optional path prefix,
`<hermes-home>` = the Hermes data directory.

Probed live (plain `GET` only, no credentials) against one real remote, marked **[probe]**: its public
`/api/status` answers `auth_required: true`, `auth_providers: ["session-token"]`, `auth_flows: ["cookie"]`,
`gateway_mode: "multiplex"`, and `GET /api/auth/providers` answers `{"providers": []}`. That shape matters: see §2.5.

---

## 0. The short version

* A remote has two usable credentials, picked by `authMode`: **`token`** (a static "session token" the user pastes) and
  **`oauth`** (a browser sign-in producing cookies or a native bearer). `/api/status.auth_required` only says the
  gate is on; it does **not** say which of the two applies (§2.1, §2.5).
* `token` mode: REST header `X-Hermes-Session-Token: <token>`, WebSocket `…/api/ws?token=<token>`. No ticket, no
  cookie, no expiry. On a gated server this works only when the server has the `session-token` auth provider
  (that is what **[probe]** shows).
* `oauth` mode: REST carries the session (cookie jar, or `Authorization: Bearer` for the native PKCE flow); the
  WebSocket needs a single-use `?ticket=` from `POST /api/auth/ws-ticket`, minted before every dial (30 s TTL).
* One WebSocket per remote gateway is enough: the socket is host-scoped, and profile is selected per JSON-RPC call
  (`profile` param). Electron adds `&profile=<name>` to the URL as well for a "shared remote" socket.
* REST per-profile scoping on a remote is `?profile=<name>` (reads) or `profile` in the JSON body (mutations); there
  are no per-profile credentials as there are locally.

---

## 1. Connection registry (what Electron stores)

### 1.1 Files

| What | Where | Source |
| --- | --- | --- |
| The saved-gateways list (v2 registry) | `<hermes-home>/gateway-connections.json`, mode `0600`, atomic temp+rename, cross-process lock dir `<file>.lock` (3 s wait, 10 s stale break) | `E:gateway-connections-store.ts:4-16,61,182-239` |
| OAuth sign-ins (native PKCE tokens) | `<hermes-home>/gateway-connection-tokens.json` `{version:1, revision, tokens:{<connection id>:BoundTokenSet}, unbound:{<base url>:…}, undecrypted:{…}}`; a set is handed out only while the entry still names the `baseUrl` that issued it | `E:gateway-connections-store.ts:23-31,62,115-124` |
| Legacy v1 file (single global remote) | Electron `userData/connection.json` `{mode, remote:{url, authMode, token?, headers?}, profiles}`; merged into the store **once** per userData dir, never re-read | `E:main.ts:1327`, `E:gateway-connections-store.ts:33-39` |
| Cookie jars for cookie sign-ins | Chromium partitions (not a file Mercury can reuse) | `E:main.ts:6633-6660`, `E:oauth-partition.ts` |

The same file is shared with the Python Webapp twin (`/api/gateway-connections`), so Mercury need not mirror the
format, but should know it exists (`E:gateway-connections-store.ts:4-6`).

### 1.2 Schema

`ConnectionRegistry` = `{version: 2, primary: <id>, launchMode: "last-used"|"primary", lastUsed: <id>,
connections: RegistryConnection[], quarantined?: [], disconnectedCloudMachines?: []}` (`E:connection-registry.ts:50,168-182`).

`RegistryConnection` for `kind: "remote"` (`E:connection-registry.ts:57-99`):

```json
{
  "id": "homelab",                // slug of the label, registry-unique, never "local"
  "kind": "remote",               // "local" | "remote" | "cloud" | "ssh"
  "label": "Homelab",             // required, unique (case-insensitive), <= 64 chars: the "device name"
  "url": "http://<gateway-host>:9119/<base>",   // normalized base URL (see 1.3)
  "authMode": "token",            // "token" | "oauth"
  "token": {"encoding": "plain", "value": "…"}, // only when kind=remote AND authMode=token
  "headers": {"CF-Access-Client-Id": {"encoding": "plain", "value": "…"}}   // "Extra gateway headers"
}
```

Registry-level rules:

* Exactly one `local` entry always exists (default label `This device`) and cannot be removed; it is the default
  `primary` (`E:connection-registry.ts:19-23`, `E:gateway-connections-store.ts:67`). `primary` owns the window
  backend; removing the primary retargets it to `local` (`:22-23`, `E:connection-registry-remove.ts:146`).
  "Make primary" = `setPrimaryConnection` (just sets `primary`) (`E:connection-registry.ts:1746`, `E:main.ts:13843`).
* `lastUsed` + `launchMode` choose which gateway Sessions opens on at launch (UI copy `R:i18n/en.ts:1376-1377`).
* UI strings: "Registered gateways" (`R:i18n/en.ts:1371`), kinds Local / Remote gateway / Hermes Cloud / SSH
  (`:1409-1412`), "Extra gateway headers" (`:1422`), Test / Reachable / "Connection test failed" (`:1391-1393`),
  Make primary (`:1390`).

### 1.3 Validation and uniqueness (enforced on every save)

`normalizeConnectionInput` (`E:connection-registry.ts:1103-1240`):

* **Label**: trimmed, non-empty, `<= 64`, unique by `trim().toLowerCase()` among *other* ids (`:186-193,1105-1119`).
  A duplicate gets the error "A connection named "X" already exists…". `uniqueLabel` (used by imports) suffixes
  ` 2`, ` 3`… (`:201-220`).
* **id**: caller-supplied, else `connectionIdForLabel(label, takenIds)` = kebab slug of the label made unique
  (`:223-232,1020`); `"local"` is rejected for non-local (`:1133-1135`).
* **URL** (`normalizeRemoteBaseUrl`, `E:connection-config.ts:65-100`): trim; if there is no `scheme://`, prepend
  `http://` (so a pasted `100.x.y.z:9119` works); scheme must be `http` or `https`; drop `#fragment` and `?query`;
  strip trailing `/`; keep any path prefix. Same function for ws URLs: `https`→`wss`, else `ws`.
* **URL duplicates**: remote and cloud entries collide on `url.trim().replace(/\/+$/,'').toLowerCase()` regardless of
  kind: "A connection to this gateway URL already exists (…)" (`:1185-1199`; same key in `E:gateway-connections-store.ts:316-332`).
* **authMode**: anything but the literal `"oauth"` is `"token"` (`E:connection-config.ts:353-355`). A cloud entry is
  always oauth and never stores a token (`E:connection-registry.ts:1099-1101,1202-1210`).
* **token** is kept only for `kind=remote` + `authMode=token`; switching to oauth drops the stale secret (`:1205-1211`).
* **headers**: names must match `^[!#$%&'*+.^_`|~0-9A-Za-z-]+$` and not be one of `authorization, connection,
  content-length, content-type, cookie, host, origin, referer, te, trailer, transfer-encoding, upgrade,
  x-hermes-session-token` (`E:connection-config.ts:357-373`); values lose CR/LF and are trimmed (`:386-391`); empty
  values are dropped; an empty result stores nothing (`:394-428`, `E:connection-registry.ts:1214-1223`). They apply
  to any remote/cloud entry whatever the auth mode (Cloudflare Access sits in front of both).

### 1.4 Secrets

Token and header values are `{encoding, value}` envelopes. `encoding: "plain"` is plaintext; `"safeStorage"` is an
OS-keychain blob only Electron can read. Encryption is an **opt-in** setting, default off ("When off, they are stored
as plain files readable only by your user account", `R:i18n/en.ts:1508`); the shared store rewrites everything as
`plain` on every write (`E:gateway-connections-store.ts:18-21,252-312`). Mercury should use the OS credential store
instead and never write the token to a world-readable file.

### 1.5 The "Test" button (per saved connection)

IPC `hermes:connections:test(id)` (`E:main.ts:13863-13946`), two legs, both must pass:

1. **HTTP**: for `token` mode a saved token is required (else "This connection has no saved session token. Edit the
   connection and paste one." `:13916-13920`). Then `GET <gateway-url>/api/status` with the connection's real
   credentials and extra headers, 8 s timeout (`fetchConnectionStatus`, `E:main.ts:9573-9577`). Any non-2xx, an HTML
   body or a 3xx is a failure (`E:main.ts:5100-5190`). The JSON's `version` and `install_id` are remembered
   (`:13925`; `install_id` identifies the backend so two registrations of one machine collapse, `E:main.ts:14116-14122`).
2. **WebSocket**: build the real dial URL (`token` → `?token=`; `oauth` → mint a ticket, `?ticket=`;
   `resolveTestWsUrl`, `E:connection-config.ts:293-325`), open it with the extra headers, and require that the
   upgrade is accepted and that a frame arrives or the socket is still open after a 750 ms grace; an early close
   means "accepted but the session was refused" (`E:gateway-ws-probe.ts:1-45,33-38`, call at `E:main.ts:13934-13944`).
   Failure text: "Reached the gateway over HTTP, but the live WebSocket (/api/ws) connection failed: …".

Result `{ok:true, baseUrl, version}` renders "Reachable"; any thrown error renders "Connection test failed" with the
message. **Why two legs:** `/api/status` and `/api/health` are *public*, so on a gated server a wrong token still
passes leg 1; only the upgrade (close code `4401`) or an authenticated route rejects it (`E:gateway-ws-probe.ts:1-25`).

---

## 2. Auth for a remote

### 2.1 Choosing the mode (probe)

`hermes:connection-config:probe(url)` (`E:global-remote-session-route.ts:110-161`) sends **no credentials**:

1. `GET <gateway-url>/api/status` (8 s). Failure → `reachable:false, authMode:"unknown"`.
2. `authMode = status.auth_required ? "oauth" : "token"` (`E:connection-config.ts:1214-1216`).
3. If `auth_required`, `GET /api/auth/providers` → `{providers:[{name, display_name, supports_password}]}`
   (`PY:hermes_cli/dashboard_auth/routes.py:283-298`). Public; lists only *interactive* providers.

The Settings UI shows an OAuth sign-in button when the probe says oauth, otherwise a "Session token" box
(`R:app/settings/gateway-settings.tsx:368-374`, copy `R:i18n/en.ts:1486-1496`). **The probe is a heuristic**: a gate
that is on but has only the non-interactive `session-token` provider is reported as `oauth` and offers no way to sign in
(§2.5). Mercury should decide from `auth_providers` / `/api/auth/providers`, not from `auth_required` alone.

`/api/status` fields used (public body): `version`, `auth_required`, `auth_providers: string[]`,
`auth_flows: string[]` (`"cookie"`, `"native_pkce"`), `gateway_mode`, `profiles: string[]`, `install_id`
(`PY:hermes_cli/web_routers/status.py:747-756`). When `auth_required` is true the host paths and `gateways[]` are
withheld (`:761-764`).

### 2.2 `authMode: "token"` (static session token)

* The user pastes the token (Settings → "Session token": "The dashboard session token used for REST and WebSocket
  access", `R:i18n/en.ts:1495-1496`). Stored in the connection's `token` envelope. Nothing else is asked.
* REST: header `X-Hermes-Session-Token: <token>` (`E:main.ts:5117`). WebSocket: `?token=<url-encoded token>`
  (`E:connection-config.ts:102-108`). No cookies, no ticket.
* Lifetime: none. On a loopback/`--insecure` server it is the process's random `_SESSION_TOKEN` (changes on server
  restart); on a gated server the `session-token` provider compares against the deployment secret
  `HERMES_DASHBOARD_SESSION_TOKEN`, "the credential itself never expires — rotation is replacing the env var"
  (`PY:plugins/dashboard_auth/session_token/__init__.py:21-23,34-37`).
* Expiry/reject: a 401/403 on any call, or a `4401` close on the upgrade. Electron then raises a "reauth required"
  boot state (`isReauthRequired`, `E:backend-health.ts:235-237`, latch `E:connection-config.ts:167-206`); a missing token
  at dial time throws "Remote Hermes gateway is selected, but no session token is saved…"
  (`E:main.ts:8516-8518`, `E:shell-wording.ts:57`). The fix is always "paste a new token".

### 2.3 `authMode: "oauth"`, embedded cookie sign-in (the "legacy" flow)

Used when the gateway has an interactive provider but no native PKCE (or all providers are password-based, or the
native login is forced off). `hermes:connection-config:oauth-login` (`E:main.ts:14364-14499`):

1. `GET /api/status` and `GET /api/auth/providers`; `resolveLoginStrategy` picks `native` only if
   `auth_flows` contains `native_pkce` **and** at least one non-password provider exists; otherwise `embedded`
   (`E:native-oauth.ts:77-118`, `E:native-auth-decisions.ts:145,223-231`; password providers are those named `basic`
   or with `supports_password: true`).
2. Embedded: open a 520×720 BrowserWindow in the connection's own cookie partition, loading
   `<gateway-url>/login` with the extra headers (`E:oauth-login-window.ts:135,204-206`, `E:main.ts:6891-6935`).
3. The user sees the **server-rendered** login page (`PY:hermes_cli/dashboard_auth/login_page.py`): provider buttons
   (OAuth redirect: `GET /auth/login?provider=<name>` → IdP → `GET /auth/callback`) and/or a username+password form
   that does `POST /auth/password-login {provider, username, password, next}` → `{ok:true,next}` and `Set-Cookie`
   (`PY:…/routes.py:302-331,569-612`; failures: 404 unknown provider, 401 bad credentials, 429 rate limited, 503).
4. The window polls the jar and closes itself when a session cookie appears (`E:oauth-login-window.ts:100-115,
   139-148`); closing it early rejects with "Login window closed before authentication completed."
5. Result `{ok, baseUrl, connected, connectionId}`; the renderer shows "Signed in" (`R:i18n/en.ts:1486-1490`).

What is stored: **only cookies**, HttpOnly, `SameSite=Lax`, in Electron's partition (plus an in-memory mirror
used to build an explicit `Cookie:` header, `E:main.ts:6960-7010`). Cookie names (`PY:hermes_cli/dashboard_auth/cookies.py:37-60`,
`E:connection-config.ts:46-60`): `hermes_session_at` (access token, `Max-Age` = token TTL, floor 60 s; ~15 min on Nous),
`hermes_session_rt` (refresh token, 30 days: `_RT_MAX_AGE`, `cookies.py:49`), `hermes_session_provider`. Names may carry a
prefix by deployment: `__Host-` (HTTPS at root), `__Secure-` (behind a path prefix), bare (HTTP), and may end in
`_<16 hex>` on a gateway's Webapp. `E:connection-config.ts:46-59` lists the variants Electron recognizes.

### 2.4 `authMode: "oauth"`, native PKCE (RFC 8252, system browser)

Picked when the gateway advertises `native_pkce` (`E:main.ts:14420-14472`). Tokens, not cookies:

1. Bind `127.0.0.1:<ephemeral port>` and wait on `http://127.0.0.1:<port>/callback` (5 min timeout;
   `E:native-oauth-login.ts:50-53,242-257`). Generate PKCE verifier (32 random bytes, base64url) + S256 challenge and a
   random `state` (`E:native-oauth.ts:61-75`).
2. Open the system browser at `<gateway-url>/auth/native/authorize?code_challenge=…&code_challenge_method=S256&
   redirect_uri=http://127.0.0.1:<port>/callback&state=…[&provider=…]` (`E:native-oauth.ts:120-140`; server validates the
   loopback redirect, `PY:…/routes.py:334-380`).
3. The browser lands on `/callback?code=…&state=…`; check `state`, then `POST <gateway-url>/auth/native/token
   {code, code_verifier}` → `{access_token, refresh_token, expires_at, provider, user_id}` (`E:native-oauth-login.ts`,
   `E:native-oauth.ts:233-250`, `PY:…/routes.py:709-727`).
4. Store `{accessToken, refreshToken, expiresAt, provider, userId}` per connection (encrypted if the keychain option
   is on). Refresh when `now >= expiresAt - 60 s` (or expiry unknown) via `POST /auth/native/refresh
   {refresh_token, provider}`; the refresh token **rotates** (store the new one; reuse is detected server-side) and a
   dead one answers `401 {"error":"session_expired"}` (`E:native-oauth.ts:282-292`, `PY:…/routes.py:730-766`). One
   refresh at a time per host (`E:native-access-token.ts`).
5. Use: `Authorization: Bearer <accessToken>` on REST and on `POST /api/auth/ws-ticket`; no cookie (`E:main.ts:5120-5123`,
   `E:native-auth-decisions.ts:74-80`). A 401 on a bearer that is still "unexpired" earns exactly one forced refresh
   before it counts as a rejection (`E:native-auth-decisions.ts:248-250`, `E:oauth-rest-request.ts:196-211`).

A native login that fails is reported, not retried in the embedded window (`E:main.ts:14461-14470`).

### 2.5 What the **[probe]** remote actually is (session-token provider)

`auth_providers: ["session-token"]` and `/api/auth/providers → {"providers": []}` means the gate is on and the only
provider is the non-interactive deployment-token provider: `supports_session` true, `interactive_login` false
(`PY:plugins/dashboard_auth/session_token/__init__.py:1-27`, `PY:…/routes.py:283-298`). Consequences, all from source:

* There is **no sign-in flow**: `/auth/login`, `/auth/native/authorize` and `/login` offer nothing. `authMode: "oauth"`
  cannot succeed against it (no cookie, no native bearer, no ws-ticket).
* The intended client is the **`token`** connection: the middleware says so in its own comments ("Hermes Desktop's
  'Session token' connection sends the deployment session token in its own header",
  `PY:…/middleware.py:202-224,356-362`). The gate verifies, in order: `Authorization: Bearer <t>` first
  (`middleware.py:342-344,179-199`), then, only if there is **no** session cookie, `X-Hermes-Session-Token: <t>`
  (`:355-362`). Either accepts the deployment token. Electron sends the header (§4).
* WebSocket: gated mode accepts `?token=<t>` verified through the same provider stack, and explicitly rejects the
  legacy in-process token (`PY:hermes_cli/web_server_chat.py:204-228,309-345`). So `?token=` with the deployment token
  works on a gated server.
* The Electron config for this remote on the probing machine had `authMode: "oauth"` (the probe heuristic of §2.1).
  Whether Electron then works is not determinable from source alone (Open question 1). Mercury should treat
  `auth_providers == ["session-token"]` as `token` mode.

### 2.6 How an expired/rejected login is detected and re-prompted

* REST 401 body from the gate: `{"error": "unauthenticated"|"session_expired", "detail": "Unauthorized", "reason":
  "no_cookie"|"invalid_or_expired_session"|"signed_out", "login_url": "<prefix>/login?next=…"}` (`PY:…/middleware.py:115-130,
  269-277`). `session_expired` = a credential was presented and failed; `unauthenticated` = none. A 503 means the
  IdP was unreachable: **keep the session** (`:384-386`, `PY:…/request_utils.py`). A 403 with detail "Cookie-authenticated
  writes must come from…" is the Origin/Fetch-Metadata guard (§7).
* Electron treats HTTP 401 **or** 403 (or `needsOauthLogin`) as an auth rejection and never retries it
  (`E:connection-config.ts:119-128,214-244`); transport errors retry 3× at 250/750 ms (`:214-221`).
  Transport vs auth are reported separately: timeouts/DNS/refused give "Could not reach the remote Hermes gateway…"
  (`:136-165`).
* Cookie sessions: the server **refreshes silently**. A missing AT with a live RT is the normal expiry case; the next
  authenticated request rotates and re-sets both cookies (`PY:…/middleware.py:252-266,370-389`). Only a failed refresh
  answers 401 and clears the cookies. Liveness is therefore "mint a ws-ticket", not "is the AT cookie present":
  `cookiesHaveLiveSession` = AT *or* RT present (`E:connection-config.ts:1271`, `E:main.ts:6783`).
* On a cookie-mode 401 with the gate's structured body, one **silent re-login and a single replay** is allowed, for
  `GET`/`HEAD` and for ticket minting only (`E:oauth-rest-request.ts:92-162`).
* Re-prompt: a confirmed rejection on ticket mint sets `needsOauthLogin` + `isReauthRequired`; the boot overlay /
  roster row shows **Sign in** (`E:connection-config.ts:167-206`, roster `E:main.ts:13966-13971`, retry loop stops:
  `R:store/gateway.ts:733-737`). Background polls never open a login window (`E:oauth-rest-request.ts:66-90`).

### 2.7 Sign-out

`hermes:connection-config:oauth-logout(url)` (`E:main.ts:14501-14525`): clear the native tokens for that base URL, delete
every cookie for the URL from the partition and the in-memory mirror (`E:main.ts:6847-6880`), then report
`connected` from the same liveness check. Server side `POST /auth/logout` revokes the RT/AT best-effort and clears the
cookies (`PY:…/routes.py:619-644`); Electron does not call it. Removing a connection also clears its jars and
sign-in (`E:main.ts:13821-13842`). `token` mode has nothing to sign out of: delete the saved token.

---

## 3. WebSocket to a remote

### 3.1 URL

`ws(s)://<host[:port]><base>/api/ws` where `<base>` is the saved URL's path with trailing `/` removed; scheme `wss` iff
the saved scheme is `https` (`E:connection-config.ts:102-116`). Credential in the **query string**:

| authMode | URL |
| --- | --- |
| token | `/api/ws?token=<urlencoded token>` |
| oauth | `/api/ws?ticket=<urlencoded ticket>` |

Electron does **not** send the `hermes-gateway-v1`/`hermes-gateway-ticket.<t>` subprotocols to a remote: that is only for
the private local dial (`R:api/canonical-protocol.ts:12-22`; the renderer's `new WebSocket(url)` otherwise). The server
nevertheless accepts a ws-ticket in that subprotocol form on gated servers and then echoes only `hermes-gateway-v1`
(`PY:hermes_cli/web_server_chat.py:381-421`, `PY:hermes_cli/web_server_boundary.py:224-247`); that keeps the ticket out
of URLs/logs and is a reasonable choice for Mercury's oauth path. `?token=` has no subprotocol form. If you send
`hermes-gateway-v1`, include no other subprotocol except exactly one ticket one.

For a registry "shared remote" the final URL also gets `&profile=<name>` (`'default'` if empty)
(`E:plugin-profile-routes.ts:324-335`, `E:remote-ws-headers.ts:253-273`). The server only reads `?profile=` on `/api/ws`
when its session relay is on (`PY:hermes_cli/web_server_session_relay.py:489-503`); otherwise it is ignored and the
JSON-RPC `profile` param does the routing (§5.3). Sending it is harmless.

### 3.2 `POST /api/auth/ws-ticket` (oauth mode)

* Request: `POST <gateway-url>/api/auth/ws-ticket`, JSON `{}` body not required, authenticated like any REST call
  (cookie, or `Authorization: Bearer` for native), plus the extra headers; 8 s timeout (`E:oauth-rest-request.ts:165-222`).
* Response: `{"ticket": "<43-char urlsafe>", "ttl_seconds": 30}`; missing/non-string `ticket` → error "Gateway did not
  return a WS ticket." (`PY:…/routes.py:686-705`, `E:oauth-rest-request.ts:175-183`).
* **Single use, 30 s TTL** (`PY:hermes_cli/dashboard_auth/ws_tickets.py:20-21,52-64`). Mint a fresh one for **every**
  dial including every redial; never cache. Electron mints right before each connect
  (`E:main.ts:7377-7404,14216-14230`) and retries transport failures 3× (250/750 ms), but never an auth rejection or a
  429 (`E:oauth-rest-request.ts:233-254`).
* The ticket is bound to the signed-in identity; the socket then carries that identity as its owner for sessions
  (`PY:hermes_cli/web_server_chat.py:395-420`).

### 3.3 Headers on the upgrade, and "Extra gateway headers"

* Electron attaches the connection's extra headers to every HTTP request **and** the WebSocket upgrade to that
  gateway, matched by scheme+host+port and base-path prefix (ws/wss count as http/https; longest base URL wins so a
  path-prefixed gateway is not shadowed by its sibling) (`E:remote-ws-headers.ts:52-105`, `E:connection-config.ts:430-448`).
  The renderer's own socket gets them through `webRequest.onBeforeSendHeaders`; headers set for one hop are stripped
  from an out-of-scope redirect hop (`E:remote-ws-headers.ts:115-138,176-231`). The main-process probe passes them as
  the WebSocket constructor's `{headers}` (`E:gateway-ws-probe.ts:60-80`). They are sent on the login window's first
  navigation too (`E:oauth-login-window.ts`, `E:remote-ws-headers.ts:107-113`).
* In C#: set them on `ClientWebSocketOptions.SetRequestHeader` and on every `HttpRequestMessage` to that origin+prefix; never
  to another origin (Electron enforces origin equality when joining API paths, `E:backend-api-url.ts:11-45`).
  The forbidden-name list (§1.3) stops a user header from overriding `Authorization`, `Cookie`, `Host`, `Origin`, etc.
* The server never sees an `Origin` from Electron's main process or `Host` other than the URL's authority.

### 3.4 After the upgrade, canonical vs legacy

Frame format, heartbeat (15 s ping, 45 s dead) and `client.capabilities {server_requests:true}` are as in
[gateway-protocol.md](gateway-protocol.md). Remote-specific points:

* **Wire negotiation is per `gateway.ready`.** `canonical = payload.session_authority === true`; a local ticket dial is
  canonical by provenance, a remote is whatever its first frame says (`R:api/client.ts:480-486,885-890`,
  `R:api/canonical-protocol.ts:1-4`: "Remote legacy servers keep their existing protocol; wire negotiation never changes
  the transport's auth credentials"). Server side: `session_authority: true` and `resumed_handshake: true` are present
  only when an authority connection exists for the socket (`PY:tui_gateway/ws.py:885-898`). A remote `hermes serve`
  running a gateway owner is canonical; an older/standalone one speaks the legacy surface (`methods`, 271) instead of
  `x-canonical-methods` (62). Mercury needs both surfaces if it wants old remotes; the canonical one is what
  [chat-protocol.md](chat-protocol.md) documents. The result is cached per connection id in `$connectionWires`
  (`R:store/connection-wire.ts:8-41`), one value per backend.
* `readiness` gates the first request: the socket reports "open" to the UI only after `gateway.ready` was seen
  (`R:api/client.ts:451-470`).
* `gateway.ready.heartbeat === true` starts the 15 s ping (`SH:json-rpc-gateway.ts:658-660`). Without it, do not ping.
* On a remote, Electron also sends `client.capabilities {client:{…}}` identity and a **user-device declaration** to
  gateways that are another machine (`R:api/client.ts:441-449`, `SH:user-device.ts`); `4403` is the refusal code
  (`SH:user-device.ts:87`). Both are optional for a minimal client.
* `gateway.ready` for a host-scoped socket also carries `skin_profile` and `profile_skins` (`PY:tui_gateway/ws.py:899-910`).

### 3.5 Close codes seen on a remote

| Code | Meaning (server) | Source |
| --- | --- | --- |
| `4401` | bad/missing credential (token mismatch, ticket invalid/used/expired, native-grant refused) | `PY:hermes_cli/web_routers/chat_ws.py:103-117` |
| `4403` | chat disabled, **Host/Origin mismatch**, or a Webapp ticket for another profile; also user-device refusal | `PY:…/web_server_boundary.py:330-366`, `chat_ws.py:103-117,718` |
| `1013` | profile-bound ticket but no gateway authority bound yet (retry) | `PY:…/chat_ws.py:711-717` |
| `4513` / `4514` | relay: upstream gateway unavailable / lost (redial) | `SH:json-rpc-gateway.ts:21-33` |

The `4401`/`4403` rejections are issued **before** the upgrade is accepted (`chat_ws.py:103-117`), so on the wire a
client usually sees a failed handshake or an abnormal close, and the numeric code may only be in the server log. Treat
"handshake failed / closed before `gateway.ready`" as "credential or Host/Origin refused" and use the Test-button
REST leg to tell them apart; Electron reports `WebSocket closed during handshake: code N` when a code does arrive
(`SH:json-rpc-gateway.ts:496-520`, Open question 10).

### 3.6 Reconnect / redial rules

* Every redial of a `oauth` remote re-runs `POST /api/auth/ws-ticket` first; a `token` remote reuses its URL
  (`E:main.ts:7391-7403`).
* Backoff (full jitter): delay = `random(0, min(15 s, 300 ms · 2^attempt))` (`SH:reconnect-backoff.ts:27,40,51-58`);
  the ladder resets only after a socket stayed open **≥ 5 s** (`:33-38`), so an accept-then-close server escalates.
* Per-attempt budget 20 s (`R:lib/with-timeout.ts:20`); connect timeout 15 s ([chat-protocol.md](chat-protocol.md) §0).
* A refused credential stops the ladder and shows "sign in" (`R:store/gateway.ts:733-737`); a deleted connection
  or missing profile stops it for good (`:739-755`); three stalled dials park the socket (the keeper then retries slowly,
  `R:store/gateway-dial-failures.ts:41`); sockets of one connection back off together because each dial mints a
  ticket (`:153-170`).
* A cached remote descriptor that fails 3 liveness probes within 60 s is dropped and rebuilt (re-probe `/api/health`,
  10 s timeout) (`E:remote-liveness.ts:3,24,28`). Boot readiness polls `GET /api/health` every 500 ms for up to
  180 s, falling back to `/api/status` only if the route is missing; a 401/403 from a *credentialed* probe fails fast into
  re-auth (`E:backend-health.ts:15,246-318`, `SH:desktop-wait-budgets.ts:15`).

---

## 4. REST to a remote

### 4.1 Authentication

`createBackendJsonFetcher` (`E:backend-json-fetch.ts:53-121`):

| authMode | How a request authenticates |
| --- | --- |
| `token` | header `X-Hermes-Session-Token: <token>` (`E:main.ts:5117`); `Authorization: Bearer <token>` is also accepted by a gated server (§2.5) |
| `oauth` (native) | `Authorization: Bearer <access token>` (`E:main.ts:5123`) |
| `oauth` (cookie) | Chromium cookie jar of the connection's partition (+ explicit `Cookie:` from a mirror), `redirect: follow` (`E:main.ts:6960-7010`) |

oauth order: native bearer first, cookie second; a failed native refresh falls back to the cookie and reports the
native error if the cookie also fails (`E:oauth-rest-request.ts:17-58`). All requests also carry the extra headers
(§3.3). Always `Content-Type: application/json`; multipart uploads work in token and native-bearer modes only
(`E:backend-json-fetch.ts:94-102`).

Request hygiene Electron applies: the API path must start with a single `/`, and the joined URL must keep the
**same origin** as the base (credentials never leave it) (`E:backend-api-url.ts:11-45`). `http.request` never follows
redirects, so any 3xx or an HTML 2xx body is an error ("fell through to the SPA index.html")
(`E:main.ts:5130-5160`); default timeout 30 s (`E:hardening.ts:19`). Retries: idempotent verbs retry twice on
transient transport errors (200 ms/400 ms, cap 2 s); non-idempotent verbs retry only if provably unsent
(`ECONNREFUSED`, `ENOTFOUND`, …) (`E:api-transport.ts:100-185`).

### 4.2 Public paths (no credential)

`/api/status`, `/api/health`, `/api/auth/providers`, `/api/config/defaults`, `/api/config/schema`, `/api/model/info`,
`/api/dashboard/themes`, `/api/dashboard/plugins`, `/login`, `/auth/*` bootstrap (`PY:hermes_cli/dashboard_auth/public_paths.py`,
`middleware.py:44-65`). Everything else under `/api` needs a credential. `GET /api/auth/me` returns the verified session
(`{user_id, email, display_name, org_id, provider, expires_at}`) or 401: the cheapest authenticated check of a token
(`PY:…/routes.py:654-683`).

### 4.3 Which profile a request targets (no per-profile credentials on a remote)

Locally each profile has its own native ticket. A remote has **one credential for the whole host**; profile is a
request parameter:

* Reads: `?profile=<name>` added by `pathWithProfileScope` for "shared remote" / local-host descriptors; an explicit
  `?profile=` already on the path wins, and an empty profile is a no-op (`E:connection-config.ts:1105-1135,1152-1154`;
  the descriptor is built with `sharedRemote: true` at `E:main.ts:10135-10165`).
* Mutations: `profile` in the JSON body (e.g. `PATCH /api/sessions/{id}` carries `{profile, request_id,
  expected_revision, …}`) (`PY:hermes_cli/web_models.py:338-349`, `R:sdk/index.ts:1370-1390`).
* The sidebar batches use `recents_profile=<name|all>` instead of `profile` (`E:connection-config.ts:1043-1045`).
* On the wire the server resolves the name with `_profile_targets`; an unknown name yields no rows. When the server was
  started as `serve --isolated -p <name>`, `/api/profiles*` are narrowed to that one profile (`scope_to_launch_profile`,
  `PY:hermes_cli/web_routers/profiles.py:163-184,987`).
* Electron never sends `conn:<id>::<profile>` pool keys to a remote; they are local routing labels
  (`E:connection-registry.ts:249-267`, `SH:backend-scope.ts:15-35`).

### 4.4 Routes the chat UI needs

| Route | Notes |
| --- | --- |
| `GET /api/profiles` | roster: `{profiles:[{name, …}], unfinished_deletes}`; `default` may be missing from older servers (add it) (`PY:…/profiles.py:979-1007`, `E:main.ts:14117-14137`) |
| `GET /api/profiles/sessions/sidebar?recents_profile=<name|all>&recents_limit=&cron_limit=&messaging_limit=[&recents_exclude=&messaging_exclude=]` | one batched read: `{recents, cron, messaging, …}` slices with `sessions`, `profile_totals`, `errors`, per-slice `profiles_failed`; `recents_profile` scopes the **whole** payload; supports `ETag`/`If-None-Match` → `304` (`PY:…/profiles.py:670-830`, `R:api/sessions.ts:211-401`). Older servers 404 it: fall back to three `GET /api/profiles/sessions?…` calls (`R:api/sessions.ts:278-300,364-401`) |
| `GET /api/profiles/sessions?profile=<name|all>&limit=&offset=&min_messages=…` | per-slice list (`PY:…/profiles.py:570`) |
| `GET /api/sessions/{id}/mutation-snapshot?profile=<p>` | `{session_id, exists, runtime_revision, runtime_generation, project_id}`: the fences to present on the next write (`PY:hermes_cli/web_routers/sessions.py:747-767`) |
| `PATCH /api/sessions/{id}` | body `{request_id, expected_revision, expected_generation, title?, archived?, hidden?, pinned?, unread?, project_membership?, profile}`; `operation='sidebar'` (`PY:…/sessions.py:1230-1241`, `web_models.py:338-349`). Flow in Electron: snapshot → PATCH with the snapshot's identity (`R:sdk/index.ts:1370-1392`) |

Session rows on a remote carry `profile` and `is_default_profile`; Electron stamps its own `connection_id` onto each
row (§5).

---

## 5. Several gateways at once

* **All registered gateways are kept connected** ("Every gateway stays connected. Profiles, chats, messaging, and cron
  jobs stay with their gateway", `R:i18n/en.ts:1374-1375`). Mechanically: one *primary* socket (the registry's
  `primary`) plus lazily opened *secondary* sockets keyed by scope `conn:<connectionId>::<profile>` (the local/primary
  profile keeps the bare profile name) (`SH:backend-scope.ts:15-40`, `R:store/gateway.ts:691-760,1024-1060`). Roster and
  session reads enumerate every connection concurrently but **never dial** a gateway just to list it; an unreachable one
  yields an error entry instead of failing the roster (`E:main.ts:14049-14160`, `E:main.ts:14980-14991`). Per-source
  enumeration budget: 10 s, 30 s for an oauth remote (`E:remote-oauth-ticket.ts:13-19`).
* **Roster**: each connection's profiles from its own `GET /api/profiles` (8 s); entries
  `{connectionId, connectionKind, connectionLabel, profile, handle}`. A profile that exists on several gateways gets the
  handle `<profile>-<label-slug>`, otherwise the bare name (`E:connection-registry.ts:223-243`). Two registrations of
  one backend collapse via equal `install_id` from `/api/status` (`E:main.ts:14116-14122`).
* **Merged sessions** (Electron main): the primary's aggregate plus every *already connected* gateway's rows, each row
  tagged `connection_id` (+ its `profile`), sorted by recency and windowed; the first page keeps a per-connection
  window so one busy gateway cannot starve the others (`E:main.ts:14966-15030`, `E:profile-session-routing.ts:60-160,1332-1361`).
  The answer names `uncovered_connections` (saved gateways it did not read); the renderer keeps their old rows until a
  later answer covers them (`E:profile-session-routing.ts:793-804`). A dead gateway contributes no rows and is named in `errors`.
* **Sidebar grouping**: one group per exact owner `[connectionId, profile]`; groups roll up under one section per
  gateway, titled by the registry label (the local entry's label defaults to **"This device"**), nested profile groups
  titled by profile; section order is user-draggable, else primary first (`R:app/chat/sidebar/gateway-group-model.ts:20-83`,
  `gateway-groups.tsx:60-130`). Switcher order: local first, then by label, numeric-aware collation (`R:lib/connection-display.ts:11-24`).
  Untagged rows belong to the registry's `primary`.
* **Routing a chat to its gateway**: the owner is the session row's `(connection_id, profile)`. All calls go through
  `requestGatewayForAgent(connectionId, profile, method, params)`: scope = `conn:<id>::<profile>`; if that is the primary
  route, use the primary socket; if the profile rides the same backend (shared remote/multiplexer), reuse that socket with
  `profile` injected into the params; else open a secondary socket (`R:store/gateway.ts:1024-1070`). Rule of thumb:
  **never open a second socket to the same remote process**: it joins the fan-out and duplicates events
  (`R:store/gateway-shared-route.ts:79-95`). `session_id`s are per owner; key them with `(connectionId, profile, sessionId)`
  (`R:api/canonical-protocol.ts:27-28`, `R:store/session-states.ts:140-215`).
* **Unreachable remote**: the dial fails, the UI marks the machine `closed`/`error`; the sign-in-required case shows a
  Sign in action (`R:store/machine-status.ts`, `R:store/gateway.ts:707-760`); the ladder of §3.6 keeps retrying in
  the background; sidebar rows from it stay until a covering answer arrives. Background contact is tied to a cooldown that
  widens with a failure streak, on the same ceilings as the backoff (`R:store/gateway-dial-failures.ts:131-170`).

---

## 6. `gateway_mode`

`/api/status.gateway_mode` ∈ `"multiplex" | "single" | "multiple" | "none" | "unknown"`
(`PY:hermes_cli/web_server_gateway.py:194-250`; low-sensitivity so it survives the auth gate, `status.py:747-756`):

* **`multiplex`** = the host's default-profile gateway is serving more than one profile in **one process**
  (`served_profiles` > 1) (`web_server_gateway.py:228-246`). For a client: **one socket and one REST base reach every
  profile**; select the profile per call (`profile` param / `?profile=`), do not open a socket per profile
  (`R:store/gateway-shared-route.ts:6-20,79-95`). `/api/status.profiles` lists them (plus `parked_profiles`,
  `multiplex_standalone_reason`), and the socket is host-scoped (`profile_scope: 'host'`, so it "may select any served
  sibling", `PY:hermes_cli/web_routers/chat_ws.py:718-722`).
* `single` (one gateway), `multiple` (separate gateway processes per profile: sessions/state per profile, REST is
  still one host), `none`, `unknown` (enumeration failed). A client should not behave differently on those other than
  not assuming a shared socket for `multiple` (Open question 4).
* **[probe]** reports `multiplex` with several profiles.

---

## 7. What a native (non-browser) client does differently

* **No cookie jar needed in `token` mode.** For cookie `oauth` you need a per-connection jar (never share jars between two
  gateways on one host: cookies ignore the port, `E:main.ts:6633-6640`), honoring `Secure`/`__Host-`/`__Secure-` and `Path`.
  `HttpClientHandler.CookieContainer` works; send `Cookie:` explicitly if a jar drops them (Electron had to,
  `E:main.ts:7011-7020`). Prefer the native PKCE flow where `auth_flows` has `native_pkce`: no cookies at all.
* **Origin / CORS / CSRF**: the gate's cookie-write guard only fires for requests that *carry session cookies*:
  on the Webapp surface any non-safe method must have an allowed `Origin`; elsewhere a write the browser marks
  `Sec-Fetch-Site: same-site|cross-site` is refused with 403 (`PY:…/middleware.py:86-96,280-296`). A native client that
  sends neither `Origin` nor `Sec-Fetch-*` is not judged by the second rule; against a Webapp surface with cookies it
  would be refused by the first, which is another reason to use header/bearer auth. Bearer and header auth bypass the
  cookie guard entirely (`middleware.py:342-346`). Do **not** forge an `Origin`.
* **Host header**: both the HTTP and the WebSocket path verify `Host` against the server's bound/trusted names
  (DNS-rebinding guard): HTTP `400 "Invalid Host header…"`, WebSocket close `4403 host_mismatch` (`PY:hermes_cli/web_server.py:399-416`,
  `web_server_boundary.py:150-176,330-345`). Everything is accepted if bound to `0.0.0.0`/`::`; otherwise the name must
  equal the bound host or a configured public host. Let `HttpClient`/`ClientWebSocket` derive `Host` from the saved URL and
  dial the **same name the operator configured** (IP vs name vs tailnet alias can matter). Never override `Host`.
* **WebSocket `Origin`**: an absent `Origin` is allowed; a present http(s) one must be an accepted host; non-web schemes
  (`file:`, `app:`, `null`) are trusted since credentials are the boundary (`web_server_boundary.py:346-366`).
  `ClientWebSocket` sends none: leave it that way.
* **Peer-IP check** applies only to non-gated loopback servers (`ws_client_reason`, `web_server_boundary.py:253-273`); in
  gated mode any peer passes (behind a proxy the server sees the forwarded address).
* **TLS**: use the platform trust store; Electron uses Node/Chromium defaults and has no "accept self-signed" switch in the
  paths read.
* **Redirects**: do not auto-follow on API calls. A 3xx or an HTML body from `/api/*` is a misconfigured proxy or base
  path, not data (`E:main.ts:5130-5160`). For a path-prefixed gateway (`<base>`), the proxy strips it; send it on every
  path, including `/api/ws`.
* **Tokens in URLs**: `?token=` and `?ticket=` appear in proxy/access logs. Prefer a ticket in the subprotocol where
  the server allows it (§3.1); log URLs redacted.
* **Clock**: native token expiry compares to the local clock (`expires_at` seconds, 60 s skew), so keep it correct.

---

## 8. Implementation checklist for Mercury

1. **Registry**: persist `{id, kind:"remote", label, url, authMode, headers}` in a Mercury-owned file; keep secrets
   (token, header values, native token set) in the OS credential store. Enforce: label unique case-insensitively
   and ≤64, id = label slug (unique, never `local`), URL normalized as §1.3 and unique across remotes, header-name
   allow/deny rules. One `local` entry, `primary`, `lastUsed`.
2. **Probe** (`GET /api/status`, `GET /api/auth/providers`, no credentials, 8 s): derive the mode: `auth_required == false` →
   `token`; `auth_providers` only `session-token` (or empty `providers`) → `token`; an interactive provider → `oauth`
   (native PKCE if `auth_flows` has it and a non-password provider exists, else embedded sign-in).
3. **Token mode first** (the real remote **[probe]** needs it): REST `X-Hermes-Session-Token`, WS `?token=`, extra headers on
   both. Validate a token with an authenticated route (`GET /api/auth/me` or `GET /api/profiles`) plus a WS open; do not
   trust `/api/status`.
4. **Test button**: leg 1 `GET /api/status` with credentials (8 s) + leg 2 open the WS (10 s, 750 ms grace). Show version.
5. **Dial**: `ws(s)://<host><base>/api/ws?…`, no subprotocol (or `hermes-gateway-v1` + one ticket subprotocol for oauth),
   wait for `gateway.ready`, read `session_authority` / `heartbeat` / `replay_epoch`, send `client.capabilities`,
   start ping only if `heartbeat`. Branch canonical vs legacy per socket; cache per connection.
6. **Redial**: full-jitter backoff 300 ms·2ⁿ capped at 15 s, reset after 5 s open; mint a **new ticket** per attempt (oauth);
   stop and ask for credentials on a refusal (401/403/`4401`); park a connection that is deleted.
7. **REST client**: per-connection `HttpClient`; same-origin guard; no redirects; 30 s default, 8 s for status/ticket;
   retry idempotent calls twice on transport errors; treat 3xx / HTML as errors; parse the gate's 401 body
   (`error`, `reason`, `login_url`).
8. **Roster + sidebar**: `GET /api/profiles` per connection; sidebar via `GET /api/profiles/sessions/sidebar` with
   `recents_profile`, fallback to per-slice routes on 404; tag rows with `connection_id`; group by `[connectionId, profile]`;
   a down gateway keeps its last rows and shows a state, never blocks the others.
9. **Routing**: key every session as `(connectionId, profile, sessionId)`; one socket per remote process; put `profile` in
   every session JSON-RPC call; REST `?profile=` for reads, `profile` in the body for writes (snapshot then PATCH).
10. **oauth** (only after token mode works): embedded sign-in (WebView at `<gateway-url>/login`, poll for the session cookie, per-connection
    cookie jar) and/or native PKCE (loopback listener on `127.0.0.1:<random>/callback`, S256, `/auth/native/token`,
    refresh at `expiresAt-60 s`, rotate refresh tokens); ticket minting with one forced refresh on 401; sign-out clears tokens/cookies.

---

## 9. Open questions (need a live probe or server-side access)

1. **The probed remote and Electron's `authMode: oauth`.** Source says a `session-token`-only gate has no sign-in, so
   `oauth` mode cannot complete there. Either the Electron config is stale/broken for it, or there is a path not found in
   the files read (the Electron registry file, not `connection.json`, may differ). Needs: try `token` mode with the real
   deployment token (not done: no credentials were used) and compare.
2. **Does `?token=` + the deployment token open `/api/ws` on that remote, and which REST header does it prefer?**
   Source: both `Authorization: Bearer` and `X-Hermes-Session-Token` are accepted (§2.5); not verified live.
3. **On the Webapp surface** (`ui_surface == "webapp"`) the gate adds sign-in binding and own-origin cookie-write
   checks (`webapp_sign_in`, `middleware.py:366-369`). Whether this remote is a Webapp or the dashboard surface is not
   visible in `/api/status`; it changes which tokens work "alone" (`PY:hermes_cli/webapp_sign_in.py:131-138`).
4. **`gateway_mode: multiple`**: whether a client then needs a socket per profile or whether the dashboard still fronts all
   profiles on one `/api/ws` was not traced; only `multiplex` is described confidently.
5. **Canonical vs legacy on that remote**: whether its `gateway.ready` has `session_authority: true` (gateway owner
   running behind the dashboard, `dashboard.sessions=gateway` relay) is only knowable by opening the socket.
6. **`?profile=` on `/api/ws`** is honored only by the session relay; confirm what it does when the relay is off and the
   named profile differs from the launch profile, and whether `profile` on JSON-RPC calls alone suffices for a
   host-scoped socket on the remote (source says yes: `chat_ws.py:718-722`, `R:api/client.ts:586-593`).
7. **Refresh-token lifetime**: the cookie comment in `E:connection-config.ts:20-26` says 24 h; the server constant is 30 days
   (`PY:…/cookies.py:49`). The IdP decides the real value; only relevant for oauth remotes.
8. **TLS and proxies**: self-signed certificates, HTTP→HTTPS redirects and `X-Forwarded-Prefix` behaviour are not exercised by
   anything in Electron's code paths; need a probe through the actual proxy.
9. **Token-mode validation route**: `GET /api/auth/me` is documented to 401 when unauthenticated and to return a session
   when verified, but was not called (no credentials used).
10. **What a rejected upgrade looks like to a non-browser client** (HTTP 403 on the handshake vs an accepted-then-closed
    socket with code 4401/4403): the pre-accept close in Starlette/uvicorn normally maps to an HTTP 403 response, which was
    not observed here (no auth attempts allowed). Needed to classify failures in `ClientWebSocket`.
