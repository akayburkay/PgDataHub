namespace PgDataHub.Metadata;

internal static class MetadataSql
{
    public const string Collections = """
        WITH collections AS (
            SELECT
                table_schema, 
                table_name, 
                table_type
            FROM information_schema.tables
            WHERE table_schema NOT IN ('pg_catalog', 'information_schema', 'topology')
              AND table_name NOT IN (
                  'geometry_columns',
                  'geography_columns',
                  'spatial_ref_sys',
                  'raster_columns',
                  'raster_overviews'
              )

            UNION ALL

            SELECT 
                schemaname,
                matviewname,
                'MATERIALIZED VIEW'
            FROM pg_matviews
            WHERE schemaname NOT IN ('pg_catalog', 'information_schema', 'topology')
        ),

        feature_ids AS (
            SELECT DISTINCT ON (n.nspname, c.relname)
                n.nspname AS table_schema,
                c.relname AS table_name,
                a.attname AS feature_id
            FROM pg_index i
            JOIN pg_class c
                ON c.oid = i.indrelid
            JOIN pg_namespace n
                ON n.oid = c.relnamespace
            JOIN pg_attribute a ON a.attrelid = i.indrelid
               AND a.attnum = i.indkey[0]
            WHERE 
                (
                    (i.indisprimary AND array_length(i.indkey, 1) = 1)
                    OR (
                        i.indisunique
                        AND array_length(i.indkey, 1) = 1
                    )
                )
            ORDER BY n.nspname, c.relname, i.indisprimary DESC, i.indexrelid
        )

        SELECT
            c.table_schema,
            c.table_name,
            c.table_type,
            g.f_geometry_column,
            g.type,
            g.srid,
            g.spatial_kind,
            f.feature_id,
            ST_XMin(s.bounds), ST_YMin(s.bounds), ST_XMax(s.bounds), ST_YMax(s.bounds)
        FROM collections c

        LEFT JOIN LATERAL (
            SELECT f_geometry_column, type, srid, 'geometry'::text AS spatial_kind
            FROM geometry_columns
            WHERE f_table_schema = c.table_schema AND f_table_name = c.table_name
            UNION ALL
            SELECT f_geography_column, type, srid, 'geography'::text AS spatial_kind
            FROM geography_columns
            WHERE f_table_schema = c.table_schema AND f_table_name = c.table_name
            ORDER BY spatial_kind, f_geometry_column
            LIMIT 1
        ) g ON true

        LEFT JOIN feature_ids f
            ON f.table_schema = c.table_schema
           AND f.table_name = c.table_name

        LEFT JOIN LATERAL (
            SELECT CASE WHEN c.table_type = 'BASE TABLE' AND g.spatial_kind = 'geometry'
                         AND g.type IN ('POINT', 'POLYGON', 'MULTIPOLYGON') AND f.feature_id IS NOT NULL AND g.srid > 0
                         AND strpos(c.table_schema, '"') = 0 AND strpos(c.table_name, '"') = 0
                        THEN ST_EstimatedExtent(c.table_schema::text, c.table_name::text, g.f_geometry_column::text, true)
                   END AS bounds
            OFFSET 0
        ) s ON true

        ORDER BY
            c.table_schema,
            c.table_name;
        """;

    public const string Columns = """
        select
            n.nspname,
            c.relname,
            a.attname,
            format_type(a.atttypid, a.atttypmod),
            not a.attnotnull,
            coalesce((
                select array_agg(distinct source.attname order by source.attname)
                from pg_attrdef definition
                join pg_depend dependency
                  on dependency.classid = 'pg_attrdef'::regclass
                 and dependency.objid = definition.oid
                 and dependency.refclassid = 'pg_class'::regclass
                 and dependency.refobjid = definition.adrelid
                 and dependency.refobjsubid > 0
                join pg_attribute source
                  on source.attrelid = definition.adrelid
                 and source.attnum = dependency.refobjsubid
                where definition.adrelid = a.attrelid
                  and definition.adnum = a.attnum
            ), array[]::name[])
        from pg_attribute a
        join pg_class c on c.oid = a.attrelid
        join pg_namespace n on n.oid = c.relnamespace
        where
            a.attnum > 0
            and not a.attisdropped
            and c.relkind in ('r','p','v','m','f')
            and n.nspname not in ('pg_catalog', 'information_schema', 'topology')
        order by
            n.nspname,
            c.relname,
            a.attnum;
        """;

    public const string Functions = """
        select
            p.oid,
            n.nspname,
            p.proname,
            format('%I.%I(%s)', n.nspname, p.proname, pg_get_function_identity_arguments(p.oid)),
            case
                when p.proretset then 'Rowset'
                when t.typname in ('json', 'jsonb') then 'Json'
                when t.typcategory = 'A' then 'Array'
                when t.typtype = 'c' then 'Composite'
                else 'Scalar'
            end,
            d.description,
            p.provolatile::text
        from pg_proc p
        join pg_namespace n on n.oid = p.pronamespace
        join pg_type t on t.oid = p.prorettype
        left join pg_description d on d.objoid = p.oid and d.objsubid = 0
        left join pg_depend dep on dep.objid = p.oid and dep.deptype = 'e'
        left join pg_extension ext on ext.oid = dep.refobjid
        where
            p.prokind = 'f'
            and (p.provolatile in ('s', 'i') or @include_volatile)
            and ext.extname is null
            and n.nspname not in ('pg_catalog', 'information_schema', 'topology')
            and (
                p.proretset
                or t.typname in ('json', 'jsonb')
                or t.typcategory = 'A'
                or t.typtype = 'c'
                or t.typcategory in ('N', 'S', 'B', 'D')
            )
        order by
            n.nspname,
            p.proname;
        """;

    public const string FunctionColumns = """
               select
            p.oid,
            n.nspname,
            p.proname,
            a.attname,
            format_type(a.atttypid, a.atttypmod),
            a.attnum
        from pg_proc p
        join pg_namespace n on n.oid = p.pronamespace
        join pg_type t on t.oid = p.prorettype
        join pg_class c on c.oid = t.typrelid
        join pg_attribute a on a.attrelid = c.oid
        left join pg_depend dep on dep.objid = p.oid and dep.deptype = 'e'
        left join pg_extension ext on ext.oid = dep.refobjid
        where
            p.prokind = 'f'
            and ext.extname is null
            and n.nspname not in ('pg_catalog', 'information_schema', 'topology')
            and a.attnum > 0
            and not a.attisdropped
            and (
                p.proretset
                or t.typtype = 'c'
            )

        union all

        select
            p.oid,
            n.nspname,
            p.proname,
            a.name,
            format_type(a.type_oid, null),
            a.ord
        from pg_proc p
        join pg_namespace n on n.oid = p.pronamespace
        left join pg_depend dep on dep.objid = p.oid and dep.deptype = 'e'
        left join pg_extension ext on ext.oid = dep.refobjid
        cross join lateral unnest(
            p.proargnames,
            p.proargmodes,
            p.proallargtypes
        ) with ordinality as a(name, mode, type_oid, ord)
        where
            p.prokind = 'f'
            and ext.extname is null
            and n.nspname not in ('pg_catalog', 'information_schema', 'topology')
            and a.mode = 't'

        order by
            1, 6;
        """;

    public const string FunctionParameters = """
              select
            p.oid,
            n.nspname,
            p.proname,
            p.proargnames[a.ord],
            format_type(a.type_oid, null),
            row_number() over (partition by p.oid order by a.ord) > p.pronargs - p.pronargdefaults
        from pg_proc p
        join pg_namespace n
            on n.oid = p.pronamespace

        left join pg_depend dep
            on dep.objid = p.oid
           and dep.deptype = 'e'

        left join pg_extension ext
            on ext.oid = dep.refobjid

        cross join lateral unnest(
            coalesce(p.proallargtypes, p.proargtypes::oid[])
        ) with ordinality as a(type_oid, ord)

        where
            p.prokind = 'f'
            and ext.extname is null
            and n.nspname not in (
                'pg_catalog',
                'information_schema',
                'topology'
            )
            and coalesce(p.proargmodes[a.ord], 'i') in ('i', 'b', 'v')
            and p.proargnames[a.ord] is not null

        order by
            n.nspname,
            p.oid, a.ord;
        """;
}
