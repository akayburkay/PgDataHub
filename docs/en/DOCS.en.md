# PgDataHub usage guide

This guide explains how to use a running PgDataHub service. See [Docker operations](DOCKER.md) for installation and server operations, and [Architecture](ARCHITECTURE.en.md) for development guidance.

Example base URL: `http://localhost:5270`. Collection IDs use `schema.table`, for example `public.cities`.

## 1. Authentication

API key:

```http
X-API-Key: YOUR_KEY
```

JWT:

```http
Authorization: Bearer TOKEN
```

In Postman, define the key as a collection variable and add the header at collection level. Use `Content-Type: application/json` for requests with JSON bodies.

## 2. API discovery

| Endpoint | Purpose |
|---|---|
| `GET /` | OGC landing document and important links |
| `GET /conformance` | Actually advertised OGC/CQL2 classes |
| `GET /collections` | Collections visible to the caller |
| `GET /collections/{id}` | Collection, CRS, extent, and links |
| `GET /collections/{id}/extent` | Spatial BBOX computed from authorized rows |
| `GET /metadata` | Visible table, column, and function metadata |
| `GET /metadata/foreign-keys` | Authorization-filtered foreign keys |
| `GET /api`, `/openapi.json` | Caller-specific dynamic OpenAPI document |
| `GET /swagger/` | Interactive API UI |
| `GET /health/live` | Process liveness |
| `GET /health/ready` | Application and database readiness |

OpenAPI and Swagger contain only resources and columns visible to the current caller.

## 3. Querying data

### List features

```http
GET /collections/public.cities/items?limit=20
X-API-Key: YOUR_KEY
```

Spatial collections return a GeoJSON `FeatureCollection`. A visible primary key is also written as `feature.id`. If another page exists, follow the `rel=next` link without rebuilding its query string.

### Get one feature

```http
GET /collections/public.cities/items/42
```

Returns one GeoJSON `Feature`. It returns `404` when the row is missing or hidden by row authorization, and `400` when the collection has no visible single-column identifier.

### Common parameters

| Parameter | Meaning | Example |
|---|---|---|
| `limit` | Page size, capped by the server | `limit=100` |
| `offset` | Rows to skip | `offset=200` |
| `count` | Include `numberMatched` | `count=true` |
| `properties` | Properties to return | `properties=id,name,geom` |
| `sortby` | `-` descending, `+` ascending | `sortby=-created_at,+id` |
| `distinct` | Deduplicate selected values | `distinct=true` |
| `precision` | GeoJSON coordinate precision, `0..15` | `precision=6` |
| `bbox` | Four- or six-coordinate spatial filter | `bbox=28,40,30,42` |
| `bbox-crs` | CRS of BBOX coordinates | `bbox-crs=EPSG:4326` |
| `crs` | Output geometry CRS | `crs=EPSG:3857` |
| `datetime` | Instant or interval | `datetime=2026-01-01T00:00:00Z/..` |
| `filter` | CQL2 Text or JSON expression | `filter=population > 1000000` |
| `filter-lang` | `cql2-text` or `cql2-json` | `filter-lang=cql2-json` |
| `filter-crs` | CRS of CQL2 geometry literals | `filter-crs=EPSG:4326` |
| `search` | Full-text query | `search=Ankara` |
| `search_column` | Prepared `tsvector` column | `search_column=fts` |
| `search_fields` | Text columns searched dynamically | `search_fields=name,address` |
| `search_language` | PostgreSQL search configuration; default `simple` | `search_language=english` |
| `profile` | FK representation profile | `profile=rel-as-link` |
| `f` | `json` or `geojson` on feature resources | `f=geojson` |

`select` and `orderby` are legacy aliases for `properties` and `sortby`. Do not use an alias and its standard name in the same request.

### Property selection

```http
GET /collections/public.cities/items?properties=id,name
GET /collections/public.cities/items/42?properties=id,geom
```

- Omitting the parameter returns all visible columns.
- Unknown, duplicate, empty, or unauthorized names return `400`.
- If geometry is not selected, GeoJSON still contains its mandatory `geometry: null` member.
- Optional non-geometry properties whose database value is `NULL` are omitted.

### Sorting and paging

```http
GET /collections/public.orders/items?sortby=-created_at,+id&limit=50&offset=0
```

A visible identifier is used as a final tie-breaker when available. Geometry, JSON, array, and binary fields are not sortable; `/sortables` publishes the actual list.

### Full-text search

Search a prepared, indexable `tsvector`:

```http
GET /collections/public.buildings/items?search=Ankara&search_column=fts&search_language=turkish
```

Search visible text columns directly:

```http
GET /collections/public.buildings/items?search=Ankara&search_fields=name,address,description&search_language=english
```

- Queries use PostgreSQL `websearch_to_tsquery` syntax.
- `search_column` accepts one visible `tsvector`; `search_fields` accepts visible text/varchar/char/name/citext columns. They are mutually exclusive.
- A prepared vector is queried directly with `@@`, allowing an existing GIN index to be used. Dynamic search computes `to_tsvector` per query and is more expensive on large tables.
- Row and column policies remain active. A vector derived from hidden columns, or whose sources cannot be verified, is rejected for column-restricted roles.
- Search is combined with BBOX, datetime, URL filters, and CQL2 using `AND`; ordinary sorting and paging still apply.
- Values are parameterized. PgDataHub never creates a column or index automatically.

## 4. Simple URL filters

Different filters are combined with `AND`.

```http
GET /collections/public.products/items?status=active
GET /collections/public.products/items?price>=10&price<=50
GET /collections/public.products/items?category=book,electronic
GET /collections/public.products/items?deleted_at=null
GET /collections/public.products/items?name~=Ali*
```

| Form | Meaning |
|---|---|
| `col=value` | Exact equality; `*` is literal |
| `col!=value` | Not equal |
| `col>`, `col>=`, `col<`, `col<=` | Numeric/temporal comparison |
| `col=a,b`, `col!=a,b` | `IN`, `NOT IN` |
| `col=min..max` | `BETWEEN` |
| `col=null`, `col!=null` | `IS NULL`, `IS NOT NULL` |
| `col~=Ali*` | Case-insensitive wildcard matching |

Values are safely converted to the PostgreSQL column type. Invalid values or hidden columns return `400`.

## 5. BBOX, CRS, and time

```http
GET /collections/public.parcels/items?bbox=28.8,40.9,29.2,41.2
GET /collections/public.parcels/items?bbox=4500000,3500000,4600000,3600000&bbox-crs=EPSG:3857&crs=EPSG:3857
```

- The default BBOX CRS is `CRS84` in longitude/latitude order.
- `EPSG:4326` uses latitude/longitude axis order and is not the same as `CRS84`.
- Six-value BBOXes include a vertical range; CRS84 antimeridian wrapping is supported.
- `Content-Crs` identifies output coordinates.
- A feature with `NULL` geometry does not match a BBOX.

The datetime filter uses the first visible `date` or `timestamp` column:

```http
GET /collections/public.events/items?datetime=2026-11-18T10:00:00Z
GET /collections/public.events/items?datetime=2026-01-01T00:00:00Z/2026-12-31T23:59:59Z
GET /collections/public.events/items?datetime=../2026-06-01T00:00:00Z
```

## 6. CQL2 filters

Text:

```http
GET /collections/public.buildings/items?filter=storeys%20%3E%205%20AND%20city%20%3D%20%27Ankara%27
```

JSON:

```http
GET /collections/public.buildings/items?filter-lang=cql2-json&filter=%7B%22op%22%3A%22%3E%22%2C%22args%22%3A%5B%7B%22property%22%3A%22storeys%22%7D%2C5%5D%7D
```

Supported groups:

- Comparisons: `=`, `<>`, `!=`, `<`, `<=`, `>`, `>=`, `BETWEEN`, `IN`, `LIKE`, `ILIKE`, `IS NULL`.
- Logic: `AND`, `OR`, `NOT`, and nested expressions.
- Property-to-property comparisons.
- Arithmetic: `+`, `-`, `*`, `/`, `%`, `^`, `DIV`.
- Spatial: `S_INTERSECTS`, `S_WITHIN`, `S_CONTAINS`, `S_DISJOINT`, `S_TOUCHES`, `S_CROSSES`, `S_OVERLAPS`, `S_EQUALS`.
- Temporal instant/interval relation family.
- Arrays: `A_EQUALS`, `A_CONTAINS`, `A_CONTAINEDBY`, `A_OVERLAPS`.
- WKT/GeoJSON Point, LineString, Polygon, Multi*, GeometryCollection, BBOX, Z/M/ZM, and EMPTY forms.

```http
GET /collections/public.roads/items?filter=S_INTERSECTS(geom,POINT(29%2041))&filter-crs=EPSG:4326
GET /collections/public.events/items?filter=T_DURING(observed_at,INTERVAL(TIMESTAMP('2026-01-01T00:00:00Z'),TIMESTAMP('2026-01-31T23:59:59Z')))
```

BBOX, datetime, URL filters, CQL2, and row rules are all combined with `AND`. `CASEI`/`ACCENTI` are useful subsets but their full Unicode conformance classes are not advertised. Custom CQL function discovery is unavailable. `DWITHIN`/`S_DWITHIN` is a PgDataHub extension.

## 7. Schemas, queryables, sortables, and foreign keys

| Endpoint | Purpose |
|---|---|
| `GET /collections/{id}/schema` | Returnables, JSON Schema 2020-12 types, and OGC roles |
| `GET /collections/{id}/queryables` | Filterable properties |
| `GET /collections/{id}/sortables` | Sortable properties |
| `GET /metadata/foreign-keys` | Visible foreign-key relationships |

Schemas contain only authorized columns. A visible single-column FK targeting the visible identifier of another accessible collection is published with the `reference` role.

```http
GET /collections/public.orders/items?profile=rel-as-key
GET /collections/public.orders/items?profile=rel-as-uri
GET /collections/public.orders/items?profile=rel-as-link
```

- `rel-as-key`: `"customer_id": 10`
- `rel-as-uri`: `"customer_id": "https://.../collections/public.customers/items/10"`
- `rel-as-link`: `"customer_id": {"href":"https://.../items/10"}`

## 8. GROUP BY and aggregation

```http
GET /collections/public.sales/aggregate?groupby=region&aggregate=sum&value=amount
GET /collections/public.parcels/aggregate?groupby=type&aggregate=count
GET /collections/public.parcels/aggregate?aggregate=union
```

- `groupby`: up to eight visible non-spatial properties.
- `aggregate`: `count`, `sum`, `avg`, `min`, `max`, `union`, `extent`.
- `value`: source property for numeric aggregates.

BBOX, CQL2, datetime, URL filters, and row rules run before aggregation. `union` can be expensive on large result sets.

## 9. Spatial analysis

List operations with `GET /analysis/operations`. Execute them with:

```http
POST /collections/public.roads/analysis/dwithin?limit=25
Content-Type: application/json
X-API-Key: YOUR_KEY

{"geometry":{"type":"Point","coordinates":[29,41]},"inputCrsSrid":4326,"workingCrsSrid":32635,"distance":100}
```

| Operations | Input | Result |
|---|---|---|
| `buffer` | `distance` | Buffered geometry |
| `centroid`, `envelope`, `convex-hull`, `boundary` | — | Derived geometry |
| `simplify` | `tolerance` | Topology-preserving simplification |
| `transform` | `targetCrsSrid` | Reprojected geometry |
| `intersection`, `union`, `difference` | `geometry` | Per-row overlay |
| `area`, `length` | — | `properties.analysisValue` |
| `distance` | `geometry` | Distance value |
| `intersects` | `geometry` | Matching features and boolean value |
| `dwithin` | `geometry`, `distance` | Nearby features and boolean value |

`geometry` must be a GeoJSON Geometry, not a Feature. Measurement units come from `workingCrsSrid`; use an appropriate projected CRS for meters. Analyses are read-only, authorized, and paged. Follow a `next` URL by resending the same POST body.

## 10. PostgreSQL functions

| Endpoint | Purpose |
|---|---|
| `GET /functions` | List authorized functions |
| `GET /functions/{schema}.{name}` | Metadata by name; use OID for ambiguous overloads |
| `GET /functions/{oid}` | Metadata by OID |
| `GET /functions/{schema}.{name}/items?...` | Execute STABLE/IMMUTABLE function |
| `POST /functions/{schema}.{name}/items?...` | Execute VOLATILE function |

Parameters with PostgreSQL DEFAULT values may be omitted; other inputs are required.

```http
GET /functions/public.nearby_places/items?lon=29&lat=41&radius=1000
GET /functions/84231/items?limit=50&sortby=-score&bbox=28,40,30,42
```

Rowset results support `limit`, `offset`, `sortby`, `bbox`, `filter`, `filter-lang`, `filter-crs`, and next links. A geometry/geography function parameter named `bbox` accepts `minx,miny,maxx,maxy` and receives an envelope automatically.

| PostgreSQL result | API output |
|---|---|
| `SETOF` / `TABLE` | FeatureCollection or `items` array |
| Composite | One JSON object |
| `json` / `jsonb` | Raw JSON |
| Array | JSON array |
| Scalar | `{ "value": ... }` |

Security boundary: collection row rules are not injected into function bodies. Tenant-aware functions must filter internally. VOLATILE functions require POST, explicit opt-in, and a separate role permission. STABLE/IMMUTABLE functions run in a read-only transaction.

## 11. Authorization and admin console

Use `/admin/` to manage API keys, roles, collection/function allow-deny patterns, column rules, and fixed/JWT-claim row rules. Raw API keys are shown only once.

- Deny overrides allow.
- Hidden columns are unavailable in metadata, schemas, filters, and output.
- Conditions within one role are combined with `AND`; row grants from different granting roles are combined with `OR`.
- Missing JWT claims, invalid values, or unknown policy columns grant no rows.
- Row rules apply to list/single reads, counts, paging, aggregation, and spatial analysis.
- Function permissions are independent of collection permissions.

Admin APIs:

| Endpoint | Purpose |
|---|---|
| `GET/POST /auth/apikeys` | List/create keys |
| `PUT/DELETE /auth/apikeys/{id}` | Update/delete key |
| `GET /auth/roles` | List roles |
| `PUT/DELETE /auth/roles/{name}` | Save/delete role |
| `GET/PUT /admin/config` | Read/update admin configuration |
| `GET /admin/config/lookup` | Admin form lookup data |
| `GET /admin/config/metadata-listener` | Metadata listener status |
| `POST /admin/config/metadata-refresh` | Refresh metadata cache |

## 12. Responses and errors

| Status | Meaning |
|---|---|
| `200` | Success |
| `400` | Invalid parameter, property, CRS, CQL, or value |
| `401` | Missing/invalid credentials |
| `403` | Resource is forbidden |
| `404` | Resource or authorized row not found |
| `405` | Wrong method, such as GET for VOLATILE function |
| `406` | Unsupported `Accept` or `f` |
| `413` | Request body exceeds 1 MB |
| `429` | Concurrency limit exceeded |
| `504` | Request timeout |

Errors use JSON Problem Details and include an `errorId`. Client disconnects cancel database work. Optional `Server-Timing` exposes metadata, authorization, and database timing.

## 13. Short Postman workflow

1. Call `/collections` and choose an accessible collection.
2. Inspect `/collections/public.cities/schema`.
3. Try `/collections/public.cities/items?properties=id,name&limit=10`.
4. Add `bbox` for spatial filtering or `filter` for advanced filtering.
5. Follow the `next` link when present.
6. Use `/swagger/`, `/queryables`, `/sortables`, and the response `errorId` when troubleshooting.

See [OGC compliance](OGC_COMPLIANCE.en.md) for declared classes and verification details.
