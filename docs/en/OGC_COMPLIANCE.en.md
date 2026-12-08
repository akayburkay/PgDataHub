# OGC API Features compliance status

The last official ETS run was on 2026-11-18. This report records implementation behavior, test results, and known exceptions. The executable OGC Validator ETS covers Features Part 1 and Part 2. Local tests for Part 3, CQL2, Part 5, and draft Part 6 derive from their normative requirements and abstract tests.

## Scope

| Specification | Status | PgDataHub status |
|---|---|---|
| [Features Part 1 Core 1.0.1](https://docs.ogc.org/is/17-069r4/17-069r4.html) | Published | The 2D and 3D BBOX filters exclude records with NULL geometry as an intentional exception to Requirement 24(C). The ETS results below predate this change. |
| [Features Part 2 CRS 1.0.1](https://docs.ogc.org/is/18-058r1/18-058r1.html) | Published | CRS84/EPSG:4326 axis order, BBOX/filter CRS, additional geometries, `Content-Crs`, extent, and mixed SRID behavior implemented. |
| [Features Part 3 Filtering 1.0](https://docs.ogc.org/is/19-079r2/19-079r2.html) | Published | Queryables, URL queryable parameters, filter parameters, Features Filter, and AND composition implemented and advertised. |
| [CQL2 1.0](https://docs.ogc.org/is/21-065r2/21-065r2.html) | Published | Verified Text/JSON, basic, advanced comparison, spatial, temporal, array, property-property, and arithmetic classes are advertised. Full CASEI/ACCENTI and custom function discovery are not advertised. |
| [Features Part 5 / Common Part 3 Schemas 1.0](https://docs.ogc.org/is/23-058r2/23-058r2.html) | Published in 2026 | Schema/queryables/sortables, roles, visible simple FK references, and three reference profiles implemented. |
| [Features Part 4 CRUD](https://github.com/opengeospatial/ogcapi-features) | Draft | Not advertised; write operations and their authorization model remain separate future work. |
| [Features Part 6 Property Selection](https://docs.ogc.org/DRAFTS/24-019.html) | Draft | Collection and single-feature `properties` behavior is implemented and locally verified; advertised with draft class URIs. |

Tiles, Maps, Coverages, Processes, and Records are outside this scope.

## Official Part 1/2 ETS results

- EPSG:3857 primary fixture: **152 total, 125 passed, 0 failed, 27 skipped**.
- EPSG:4326 fixture: **152 total, 124 passed, 1 failed, 27 skipped**. The single failure is an ETS axis-order assumption described below.
- 3D PointZ/EPSG:4326: **146 total, 119 passed, 0 failed, 27 skipped**.
- Multiple geometry properties: **152 total, 125 passed, 0 failed, 27 skipped**.
- Mixed per-row SRIDs: **145 total, 116 passed, 0 failed, 29 skipped**. No false `storageCrs` was advertised.
- Authorization-restricted collection: **92 total, 81 passed, 0 failed, 11 skipped**. Hidden rows/columns did not leak through metadata, schema, OpenAPI, extent, or feature responses.
- Empty spatial collection: **87 total, 72 passed, 4 failed, 11 skipped**. Four tests require discovering an existing feature ID; the API correctly returns an empty FeatureCollection and `404` for an unknown ID.

Skipped checks cover optional `timeStamp`, BBOX samples that happened not to intersect fixture data, missing extent on empty/restricted collections, and intentionally absent `storageCrs` on mixed-SRID data.

### EPSG:4326 ETS finding

ETS 1.9 reuses CRS84 numeric BBOX values for EPSG:4326 without swapping axes. CRS84 is longitude/latitude; EPSG:4326 is latitude/longitude. A deterministic reproduction returned IDs `1..10` for CRS84 and the correctly swapped EPSG:4326 request, but `11..20` for the ETS request. PgDataHub preserves the standards-compliant axis behavior instead of changing correct output to satisfy that assertion.

## Part 3, CQL2, Part 5, and Part 6 verification

- Part 3's four classes are covered for schema discovery, URL parameters, Text/JSON filters, filter CRS, and conjunction with BBOX/datetime/property/row filters.
- CQL2 Text/JSON equivalence and positive/negative cases cover comparison, nested logic, property-property, arithmetic, spatial, temporal, and array predicates.
- Part 5 checks cover JSON Schema 2020-12 IDs, roles, property sequence, geometry formats, links, media types, FK types/references, profile negotiation, OpenAPI, and authorization leakage.
- Draft Part 6 checks cover collection/single-feature property selection, geometry included/omitted behavior, invalid/empty/duplicate/unauthorized names, and OpenAPI array definitions. The draft currently has no executable Annex A suite.

## Remaining work

1. Run official Part 3/CQL2/Part 5 ETS packages if OGC publishes executable suites.
2. Do not advertise full Unicode CASEI/ACCENTI or custom-functions classes until those requirements are implemented.
3. Track Part 4 and Part 6 draft changes; never present Part 6 as published/certified.
4. Re-run optional Part 1 response checks if `timeStamp` is added.
