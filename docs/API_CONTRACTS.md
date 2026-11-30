# M1 API contracts

All error responses use `application/problem+json`. Endpoints require a valid bearer access token unless marked public. Organization routes also require `X-Organization-Id: <organization-guid>` matching the route ID and an active membership.

## Authentication

| Method and route | Request | Success | Notes |
|---|---|---|---|
| `POST /api/auth/register` (public) | `{ email, password, displayName }` | `201` user profile | Creates only a global Candidate. Duplicate email returns `409`; password minimum is 10 characters. Unknown fields such as role/org are ignored. |
| `POST /api/auth/login` (public) | `{ email, password }` | `200 { tokens: { accessToken, refreshToken, accessTokenExpiresAt }, user }` | Invalid email/password or inactive account returns generic `401`. |
| `POST /api/auth/refresh` (public) | `{ refreshToken }` | `200` same token envelope | Rotation returns a new refresh token. Invalid, expired, used, or revoked token returns `401`; replay revokes the family. |
| `POST /api/auth/logout` | `{ refreshToken }` | `204` | Revokes the caller's `sid` family. |
| `POST /api/auth/logout-all` | empty body | `204` | Revokes all sessions for the caller. |
| `GET /api/auth/me` | — | `200` user profile | Returns id, email, display name, and global role. |

## Organizations and memberships

| Method and route | Request | Success | Notes |
|---|---|---|---|
| `POST /api/organizations` | `{ name, slug }` | `201` organization | Any authenticated user can onboard an organization and becomes its OrganizationAdmin. Maximum three created by that user. |
| `GET /api/organizations` | — | `200` array | Lists only the caller's active memberships. |
| `GET /api/organizations/{id}` | — | `200` organization | Requires matching tenant header and active membership; otherwise `404`. |
| `GET /api/organizations/{id}/members` | — | `200` member array | OrganizationAdmin only; Recruiter receives `404`. |
| `POST /api/organizations/{id}/members` | `{ email, role }` | `201 { membershipId, role, email }` | Admin only; email must identify an active existing user; role is Recruiter or OrganizationAdmin. The response echoes the submitted email and does not include the target's user ID or display name. |
| `PATCH /api/organizations/{id}/members/{membershipId}` | `{ role }` | `200 { id, role }` | Admin only; cannot demote the last active admin (`409`). |
| `DELETE /api/organizations/{id}/members/{membershipId}` | — | `204` | Admin only; cannot remove the last active admin (`409`). |

## Health and throttling

- `GET /health/live` is an anonymous process liveness check.
- `GET /health/ready` is an anonymous PostgreSQL readiness check and returns no component details.
- Rate-limit rejection is `429` Problem Details with a generic message.
