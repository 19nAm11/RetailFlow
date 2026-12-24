# Browser and API security

See [API request limits](api-request-limits.md) for abuse protection, separate identity provider controls and deployment considerations.

Serve the SPA and `/api/v1` from one public HTTPS origin. The [browser client](../frontend/src/shared/api/transport.ts) accepts only a same-origin API path, omits cookies, explicitly sends a bearer token and refuses redirects. Keep the OIDC issuer and provider-registered callback, logout and web origins separate from the API's cross-origin allowlist. See [OIDC configuration](oidc-authentication.md).

## Environment settings

| Environment | API transport | API CORS |
| --- | --- | --- |
| Development | Loopback HTTP is accepted for the local Vite proxy. Other peers require HTTPS. HSTS is off. | [Development settings](../src/RetailFlow.Api/appsettings.Development.json) allow only `https://localhost:5173` by default. |
| Staging, Production and other environments | HTTPS required, including probes. HTTP returns `400 https-required` before authentication, without a redirect. HSTS is enabled for 30 days on HTTPS with the framework's local-host exclusions. | [Base settings](../src/RetailFlow.Api/appsettings.json) have an empty list. Same-origin deployment needs no CORS grants. |

The [local sign-in guide](local-sign-in.md) uses the registered HTTPS frontend and a loopback API. Bind the development API to loopback. Vite accepts a remote development proxy target only over HTTPS. Use trusted certificates. Keep API tokens off plaintext networks, even when testing.

Only if a separate browser client needs cross-origin access, set indexed API environment variables before startup. Replace the example with the actual trusted UI origin.

```powershell
$env:Cors__AllowedOrigins__0 = 'https://staff.example.test'
```

An origin consists of the scheme, host and optional non-default port. Use canonical lowercase HTTPS origins without wildcards, credentials, a trailing slash, path, query or fragment. Invalid entries fail startup. Additional entries use consecutive indexes. Check merged configuration because higher-priority settings replace individual indexes. Restart the API after changes. This setting does not change the SPA's same-origin transport.

## What CORS controls

The browser uses CORS to decide whether scripts from another origin can read responses. For requests such as JSON writes with an Authorization header it first checks the server's answer to an OPTIONS preflight. A successful preflight conveys no identity or store permissions. An allowed origin without a token still receives a 401 on a protected operation. Some browser requests can reach the server without preflight, and non-browser clients can omit or supply an Origin header. [ASP.NET Core CORS guidance](https://learn.microsoft.com/en-us/aspnet/core/security/cors?view=aspnetcore-10.0)

[JWT validation](../src/RetailFlow.Api/Authentication/ApiAuthentication.cs) checks signatures, issuer, audience and lifetime. Application policies still enforce account state, MFA, roles and store membership. The [permission matrix](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.PermissionMatrix.cs) exercises those controls independently of CORS.

The [API policy](../src/RetailFlow.Api/Http/ApiBrowserSecurity.cs) covers the versioned API except health probes. It grants GET, POST, PUT, PATCH and DELETE with Authorization, Content-Type and Idempotency-Key. Additional readable response headers are X-Correlation-ID, Location, Idempotency-Replayed and Retry-After. No credentialed CORS or wildcard grant is enabled. Evaluate the returned permissions when testing preflight. A 204 alone does not mean the browser permits the requested method, headers or origin. Vite and the static site grant no cross-origin reads. No new public application routes were added.

## Hosting checklist

For a gateway on the same host, mount the PEM certificate and private key read-only and configure the API process with these environment settings. Replace paths and port with the deployment values. Use a certificate valid for the name the gateway verifies. [Kestrel endpoint and certificate configuration](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/kestrel/endpoints?view=aspnetcore-10.0)

```dotenv
ASPNETCORE_URLS=https://127.0.0.1:8443
Kestrel__Certificates__Default__Path=/run/secrets/api-chain.pem
Kestrel__Certificates__Default__KeyPath=/run/secrets/api-key.pem
```

1. Configure a trusted TLS certificate and HTTPS listener at Kestrel, or have the gateway re-encrypt requests to an HTTPS API upstream with certificate verification. Use HTTPS probes and the existing readiness peer restrictions. Leave automatic forwarded headers disabled. The API does not rely on client-provided `X-Forwarded-Proto`. Block public HTTP API traffic at ingress. Rejecting an HTTP request cannot protect secrets already sent over it. [ASP.NET Core HTTPS guidance](https://learn.microsoft.com/en-us/aspnet/core/security/enforcing-ssl?view=aspnetcore-10.0)
2. Route API requests before SPA fallback. Keep the [Nginx static server](../frontend/nginx.conf) internal behind the HTTPS gateway. Set HSTS on the public HTTPS frontend after verifying TLS. Avoid duplicate HSTS values when proxying API responses. Do not add permissive CORS overrides, cache API responses or log bearer headers and callback query strings.
3. Build with the intended HTTPS `VITE_OIDC_ISSUER`. The generated HTML restricts connections to the site and that issuer origin. Discovery, keys and token endpoints must be reachable within that policy. A split-origin provider needs explicit review and a rebuild. With no issuer only same-origin connections are permitted. Inline styles support chart sizing and component styles. Production scripts are restricted to the site. Development keeps Vite's refresh scripts working.
4. Preserve the CSP response header because HTML metadata cannot enforce framing denial. [CSP policy delivery](https://www.w3.org/TR/CSP3/#meta-element) Nginx and Vite HTML deny framing, object embedding, base URL changes and cross-origin form posts. Nginx applies the headers to errors and assets as well. Only successful fingerprinted assets receive long-lived immutable caching. [Nginx header inheritance](https://nginx.org/en/docs/http/ngx_http_headers_module.html)
5. Check the gateway on public, callback, signed-out, private and missing routes. Verify frame denial, no-referrer, nosniff and disabled camera, microphone and geolocation. The API additionally returns no-store and a default-deny content policy. Validate login, logout, a protected challenge and store authorization against the deployed provider.

## Regression checks

Local verification on 2026-12-22 passed 181 selected backend tests, 154 frontend tests, 21 preview route checks, 86 browser tests and six disposable full-stack tests. A loopback Nginx container served the built demo in Chromium and blocked iframe embedding. The static build smoke check used no issuer. The full-stack sign-in checks used Vite with an isolated Keycloak realm.

Run the [API browser security tests](../tests/RetailFlow.IntegrationTests/HealthAndOpenApiTests.BrowserSecurity.cs) with `dotnet test tests/RetailFlow.IntegrationTests -c Release --filter FullyQualifiedName~HealthAndOpenApiTests`. In `frontend`, run `npm run check`, `npm run build`, `npm run test:preview` and the [browser suites](../frontend/README.md). TestServer uses HTTPS request URIs without a TLS handshake. Disposable Kestrel fixtures use the loopback Development path with JWT and authorization enabled. Hosted TLS, gateway policy and external provider configuration require deployment verification.
