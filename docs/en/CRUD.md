# CRUD API

Writes require existing authentication, collection access, column visibility and row policies.
They also require explicit grants in a new INI section (configuration reload/restart required):

```ini
[crud]
insert.editor=public.orders
update.editor=public.orders
delete.editor=public.orders
```

The role must already exist and grant access to that collection. No write grants are
implicit, including for admin or when authentication is disabled. The admin role editor
manages insert/update/delete collection lists through the existing protected role API.
An explicit empty list revokes an operation; omitted fields preserve grants for older clients.
The INI writer persists grants atomically in one canonical [crud] section.

- POST /collections/{schema.table}/items: a JSON object or array of 1–100 objects.
- PATCH /collections/{schema.table}/items/{id}: a partial JSON object.
- DELETE /collections/{schema.table}/items/{id}.
- Existing GET endpoints provide reads.

Omitted insert properties use database defaults; explicit null remains null.
Only base tables with a visible, single-column primary key are writable.
Generated columns and identity-always columns cannot be supplied; keys cannot be patched.
Primary geometry accepts GeoJSON Geometry in CRS84 and is transformed into the stored SRID.
PUT, composite primary keys and views are not implemented. Mutation query parameters
are limited to the explicitly documented conflict target or bulk filters below.

Prefer: return=minimal (default) returns 201 for insert, 204 for update/delete.
Prefer: return=representation returns an array of authorized row objects (201/200).
Unknown preferences are rejected. These are plain row objects, not GeoJSON Features.
Forbidden writes return 403; an inaccessible/missing update/delete target returns 404.
Constraint and concurrency errors use ProblemDetails, with a trace errorId.

Every request is one transaction, including bulk inserts. Existing-row predicates
are checked by the mutation statement; final inserted/updated rows are checked
after defaults/triggers, before commit. Any failure rolls back the whole request.
Lock timeout is 2 seconds; statement timeout 15 seconds; idle transaction timeout
20 seconds. Settings are transaction-local and no application advisory/session
locks are acquired. PostgreSQL row locks are released by commit/rollback.
Successful return=minimal is sent only after commit.

PostgreSQL HTTP regression tests cover row/column rules, atomic rollback, trigger
postconditions, lock contention, upsert conflicts and concurrent version checks.
These tests do not constitute a production capacity or long-running stability certification.

## Upsert

`POST /collections/public.orders/items?on_conflict=external_id`

Send `Prefer: resolution=merge-duplicates, return=representation` with a JSON object
or array (up to 100). The default conflict target is the primary key. Explicit targets
are comma-separated visible columns backed by a PostgreSQL non-partial unique constraint.
Only supplied non-key, non-conflict fields are updated; omitted fields remain unchanged
on the update branch. New rows use database defaults. Primary keys cannot be changed.
An upsert requires a writing role with both insert and update grants; separate unrelated
roles do not combine to widen access. Existing conflicting rows and final tuples must
satisfy that role's row policy. An inaccessible conflicting row returns 403. Any failure
rolls back the whole array. Successful POST, including conflict updates, returns 201.

## Optimistic concurrency

1. `GET /collections/public.orders/items/42/version` returns `{ "version": "\"...\"" }`
   and the same quoted token in `ETag`. Hidden/missing rows return 404; response is no-store.
2. Send that ETag unchanged in `If-Match` on single-row PATCH or DELETE.
3. A changed row returns 412 without writing; fetch the current row/version and resolve
   the conflict. Hidden/missing rows still return 404.

The check takes a row lock inside the mutation transaction, preventing two requests
with the same token from silently overwriting each other. Tokens scope the table,
canonical primary key, xmin and ctid; they are short-lived PostgreSQL row-version tokens,
not permanent revisions across restore/rewrite/transaction-ID wraparound. No schema column
is required. Obtain the token from the dedicated version resource, not a feature GET.
If-Match remains optional for backward compatibility. Weak/wildcard/list tokens and
If-Match on POST or bulk routes return 400. Clients needing lost-update protection must
use this conditional-write flow.

## Filtered atomic PATCH / DELETE

`PATCH /collections/public.orders/items?filter=status%20%3D%20'pending'`

`DELETE /collections/public.orders/items?status=obsolete`

At least one property, CQL2, BBOX or datetime filter is required. Filter languages/CRS
follow GET semantics. Filters are combined with writing-role row policies; hidden columns
cannot be queried or updated. Presentation/pagination parameters are rejected.
Matching keys are locked before mutation. Maximum matches are `min(1000, feature.maxLimit-1)`;
feature.maxLimit must be at least 2. Excess matches cause 400 and no writes, not truncation.
Final defaults/trigger values must remain authorized or the entire request rolls back.
No matches is a successful no-op. `X-Affected-Rows` gives the count. DELETE representation
is an empty array; it never returns pre-delete rows. Locks on selected rows do not lock
future insertions: rows inserted after selection are outside this operation's target set.

## Publication

Collection include patterns match schema-qualified IDs such as public.orders.
An explicit list of two collections publishes only those two collections.
An empty include list publishes no collections; * deliberately selects all.
Exclusion takes precedence. Identical include/exclude entries are rejected when
saving admin configuration or roles. Broad includes with narrower exclusions remain valid.
Choosing individual entries in the picker removes existing wildcard patterns.
Admin lookup intentionally lists unpublished tables so they can be selected.
The public catalog and direct collection endpoints apply the publication filter.

## Production admin access

Production management routes require HTTPS. Behind a reverse proxy, configure
only trusted proxies so the forwarded HTTPS scheme can be accepted safely.
Development can use HTTP locally.

The login page is public; the panel HTML and application script require an active
admin session. A valid API key assigned to the configured admin role is required
to create that session. An API key alone cannot call the management APIs.
Session cookies are HttpOnly, SameSite=Strict and Secure in production.
Every management mutation also requires the session's CSRF token.
Disabling authentication or API-key support closes admin access, rather than
making the panel public. Revoked, disabled or expired admin keys invalidate sessions.

The sample-data Site is a separate demo. Its mock API and login-free document
are not part of the application's wwwroot or deployment source.
