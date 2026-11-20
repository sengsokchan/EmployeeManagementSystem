# Authentication and authorization

Two kinds of callers, two kinds of tokens - both standard JWTs (RFC 7519) signed with **RS256**.

| | People (web/mobile) | Systems (other bank apps, services) |
|---|---|---|
| Obtain | `POST /api/auth/login` (email + password) | `POST /connect/token`, `grant_type=client_credentials` |
| Token claims | `token_use=user`, `sub`, `role`, `perm[]`, `emp`, `sst` | `token_use=client`, `client_id`, `scope` |
| Lifetime | access 60 min + refresh token 14 days (rotating) | 30 min, no refresh token (just request a new one) |
| Checks | signature, expiry, issuer, audience **+ security stamp + idle timeout on every request** | signature, expiry, issuer, audience **+ required scope** |
| Alternative | - | HTTP Basic with client id/secret (SOAP, legacy systems) |

## JWT

- Signed with an RSA-2048 private key (`Auth:RsaPrivateKeyPath`), published as a JWK at `/.well-known/jwks.json`
  (public parameters only). Other services set `Authority=http://hr-api:5088` and validate tokens themselves.
- Fallback for single-service hosting: HS256 with `Auth:SigningKey` (min 32 chars; the old committed key is refused).
- `MapInboundClaims=false`, `ClockSkew=30s`, algorithm pinned (`ValidAlgorithms`) to prevent "alg" confusion.
- Every user request also runs `AuthorizeSession`: deactivated users, changed passwords (security stamp) and idle
  sessions are rejected even while the token is still within its lifetime.

## Refresh tokens (rotation + reuse detection)

- 256-bit random, sent once to the client; the database stores only its SHA-256 hash.
- `POST /api/auth/refresh` (or `/connect/token` with `grant_type=refresh_token`) returns a **new** refresh token and
  revokes the old one inside `dbo.usp_RotateRefreshToken` (row lock, one transaction).
- Presenting an already-rotated token means it was copied: the whole sign-in (token family) is revoked, an audit
  entry "Refresh token reuse detected" is written, and the user must sign in again.
- Password change / admin password reset revokes all sessions. `POST /api/auth/logout` revokes the current one.

```bash
curl -s -X POST http://localhost:5080/api/auth/login -H "Content-Type: application/json" \
     -d '{"email":"admin@hr.local","password":"<password>"}'
curl -s -X POST http://localhost:5080/api/auth/refresh -H "Content-Type: application/json" \
     -d '{"refreshToken":"<refreshToken from login>"}'
```

## OAuth 2.0 client credentials

Clients live in `dbo.ApiClients` (secret hashed with PBKDF2-SHA256, 100k iterations; constant-time check, dummy
hash for unknown ids). Locally they are created from `Bootstrap:ApiClients` with secrets from `.env`.

| Client | Scopes |
|---|---|
| `notification-service` | `hr.employees.read` |
| `partner-demo` | `hr.employees.read hr.payroll.read hr.soap` |
| `hr-api` (internal, minted by the HR API itself) | `payroll.calculate` |

```bash
# client authentication with HTTP Basic (RFC 6749 2.3.1) - preferred
curl -s -u partner-demo:<secret> -d grant_type=client_credentials -d scope=hr.employees.read \
     http://localhost:5080/connect/token
# then
curl -s -H "Authorization: Bearer <access_token>" -H "User-Agent: my-system/1.0" \
     http://localhost:5080/api/partner/v1/employees
```

Errors follow RFC 6749: `invalid_client` (401), `invalid_scope`, `invalid_grant`, `unsupported_grant_type` (400).
The **password grant is not offered** (removed in OAuth 2.1). Discovery: `/.well-known/openid-configuration`.

## HTTP Basic

For systems that cannot do OAuth2 (typical for SOAP integrations): `Authorization: Basic base64(client_id:secret)`.
Accepted on the SOAP endpoint and the partner API; the principal gets the client's scopes, so the same scope rules apply.
Always over HTTPS in production.

```bash
curl -s -u partner-demo:<secret> -H "User-Agent: my-system/1.0" http://localhost:5080/api/partner/v1/employees/1
```

## User agents

- At sign-in and on every refresh the `User-Agent` is parsed (UAParser) into a device name such as
  "Chrome 131 on Windows 10" and stored with the session and IP (`X-Forwarded-For` from the gateway).
- `GET /api/auth/sessions` lists the user's devices (`X-Refresh-Token` header marks the current one);
  `DELETE /api/auth/sessions/{id}` signs one device out.
- System callers on `/api/partner/*` and `/soap/*` **must** send a User-Agent naming their system (400 otherwise),
  so integrations are identifiable in logs and incident reviews.

## Brute force protection

- Per-account: 5 wrong passwords -> 30 s lock; repeated -> locked until HR Admin resets (existing logic).
- Per-IP at the gateway: 10 sign-in/token requests per minute (`429` + `Retry-After`).
