# PgDataHub architecture

PgDataHub reads PostgreSQL metadata and exposes tables, views, and functions through an authorization-aware HTTP/OGC API. Requests do not go directly from controllers to SQL: visible metadata and role rules are applied first, parameterized SQL is generated next, and results are streamed as JSON/GeoJSON.

```mermaid
flowchart LR
    Client[Client<br/>Postman · GIS · Application] --> Pipeline[ASP.NET Core<br/>Auth · timeout · rate limit]
    Pipeline --> Controllers[API endpoints<br/>Features · OGC · Functions · Admin]
    Controllers --> Access[Authorization + visible metadata<br/>CollectionAccessService]
    Access --> Query[Query layer<br/>FeatureQueryBuilder · CQL · Analysis]
    Query --> DB[(PostgreSQL / PostGIS)]
    DB --> Writer[JSON / GeoJSON<br/>JsonWriter]
    Metadata[Metadata cache<br/>LISTEN/NOTIFY + polling] --> Access
    Admin[Admin console] --> Config[INI + AuthService]
    Config --> Pipeline
```

## Where should I start when adding a feature?

| Change | Start here | Continue with | Main tests |
|---|---|---|---|
| Items parameter or filter | `Features/FeatureQueryBuilder.cs` | `FeatureController.cs`, `OpenApiController.cs` | `FeatureQueryParametersParserTests.cs`, `FeatureQueryBuilderTests.cs` |
| CQL2 operator/function | `Features/Cql.cs` | `FeatureQueryBuilder.cs` | `CqlTests.cs`, `OgcIntegrationTests.cs` |
| GeoJSON output | `Features/JsonWriter.cs` | `OgcSupport.cs` | `JsonWriterTests.cs` |
| OGC endpoint/conformance | `Features/OgcController.cs` | `FeatureController.cs`, `SchemaSupport.cs`, `OpenApiController.cs` | `OgcIntegrationTests.cs`, `OgcSupportTests.cs` |
| Spatial analysis | `Features/SpatialAnalysis.cs` | `SpatialAnalysisController.cs` | `OgcIntegrationTests.cs` |
| GROUP BY / aggregation | `Features/AggregationController.cs` | `FeatureQueryBuilder.cs` | `NewQueryFeaturesTests.cs` |
| PostgreSQL functions | `Functions/FunctionService.cs` | `FunctionController.cs` | `ApiRegressionTests.cs`, `SecurityBoundaryTests.cs` |
| Table/column/FK discovery | `Metadata/MetadataService.cs` | `MetadataModels.cs`, `MetadataSql.cs` | `MetadataSqlTests.cs`, `OgcIntegrationTests.cs` |
| Role, column, or row access | `Auth/AuthService.cs` | `CollectionAccessService.cs`, `RowRule.cs` | `AuthorizationIntegrationTests.cs`, `RowAuthorizationTests.cs` |
| Admin console | `wwwroot/admin/admin.js` | `Auth/*Controller.cs`, `Config/*` | `admin-i18n.test.cjs`, `ConfigPersistenceTests.cs` |
| Middleware, timeout, CORS, DI | `Program.cs` | `ApiExceptionHandler.cs`, `RequestTiming.cs` | `ApiRegressionTests.cs` |

## Core rules

- SQL values are parameterized; user input is never concatenated as an SQL fragment.
- Authorization narrows metadata before query construction. Hidden columns are unavailable in metadata, schemas, filters, and output.
- Large results are streamed through `NpgsqlDataReader`; avoid unnecessary materialization.
- A new endpoint or parameter must also update dynamic OpenAPI and security/regression tests.
- Collection row rules are not injected into PostgreSQL function bodies; functions must enforce their own tenant isolation.
