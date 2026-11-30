# M1 security notes

## Authentication and sessions

- Configure `Jwt:SigningKey` through user-secrets or `Jwt__SigningKey`; the API rejects a missing key outside `Testing` and requires at least 32 UTF-8 bytes. Use a different key outside local development. JWT validation pins HS256 and validates issuer, audience, signature, expiry, and a 20 second clock skew.
- The access token lasts 15 minutes. Every authenticated request checks the account's active state, current Identity security stamp, and an unrevoked, unexpired refresh-token family in PostgreSQL. There is no cache. `sid` identifies that family; changing the Identity security stamp immediately invalidates issued access tokens and their stored refresh family.
- Refresh credentials are 48 random bytes encoded for JSON transport; only SHA-256 hashes are stored. Rotation retains the family's original 14 day absolute expiry. The refresh transaction locks and consumes the old row before issuing its successor. A token reuse or a losing simultaneous refresh revokes the whole family. Clients must single-flight refresh calls and require login again after a collision.
- Refresh credentials are returned and accepted in JSON bodies, never cookies or URLs. Clients should keep them in memory or session storage and never log them. JavaScript-accessible storage carries an XSS theft risk; deploy a frontend with a strict content security policy and avoid persistent local storage.
- Logout revokes the authenticated `sid` family and verifies the supplied refresh token belongs to that family. Logout-all revokes every family for the user. Inactive users fail token validation immediately.

## Authorization and tenant boundaries

- Public registration grants only global `Candidate`. Global roles are `Candidate` and `PlatformAdmin`; organization authority comes from active `Membership` rows. An authenticated candidate can create an organization and receives an `OrganizationAdmin` membership only there. A creator can create at most three organizations.
- Organization routes with an organization ID require `X-Organization-Id` to match the route ID and require active membership. Organization admin mutations additionally require an active admin membership. Missing or foreign organization access returns 404. No route in M1 gives `PlatformAdmin` implicit tenant bypass.
- Membership role changes and removal lock the organization row and count admins inside the same transaction, preserving at least one active admin under concurrent requests. `OrganizationId` comes from the route/server, not a request body. The sole `IgnoreQueryFilters` use is in `MembershipQueries`, limited to listing the authenticated user's own memberships before a tenant is selected.
- The optional PlatformAdmin bootstrap is accepted only through `Seed:PlatformAdmin:Email` and `Seed:PlatformAdmin:Password` in Development or Testing. Any configured seed is rejected in Production. An existing user is never promoted by rerunning the seed.

## Abuse controls, data, and deployment

- Native ASP.NET Core rate limits are in process memory and assume a single API instance. Login/register: 10 requests per IP per minute; refresh/logout: 20 per IP per minute; organization creation: 5 per IP per hour plus the per-user three-organization cap; membership writes: 30 per IP per minute. Multi-instance deployments need a shared limiter before horizontal scaling.
- Login failures use the same 401 response whether the email exists. Registration returns 409 for duplicates; this deliberate enumeration trade-off is rate limited.
- Refresh and audit rows retain the source IP for now. Retention and minimization remain an M8 decision. Passwords, email addresses, and tokens are not written by application audit events.
- CORS is fail-closed: an empty `Cors:AllowedOrigins` list allows no browser origins. Configure exact origins per environment; do not add wildcards or credentials.
- API responses set `X-Content-Type-Options: nosniff` and `Referrer-Policy: no-referrer`; all auth responses use `Cache-Control: no-store`. TLS termination and HSTS belong at the production edge. JWT key rotation (`kid` and overlap window) remains future work; replacing the key invalidates all access tokens.
- PostgreSQL backups and restore checks are an operations responsibility and must be configured before production use. Run `dotnet ef database update` as a controlled deployment step; Testing applies migrations automatically for integration tests.
