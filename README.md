# PgDataHub

PgDataHub exposes PostgreSQL tables, views, and functions through REST and OGC APIs. It supports PostGIS, GeoJSON, CQL2 filters, API keys, JWTs, and a built-in admin console.

For local source runs, copy `deploy/iis/pgdatahub.ini` to `pgdatahub.ini` in the repository root and set your PostgreSQL connection in `[database]`. The local configuration file stays outside Git.

## Install

Build the package for your host from this repository. All three use an existing PostgreSQL database. Have its host, port, database name, username, and password ready.

| Host | Build from the repository root | Install guide | Settings after installation |
|---|---|---|---|
| IIS on Windows x64 | `./deploy/iis/publish.ps1` | [IIS](deploy/iis/README.md) | `data\pgdatahub.ini` in the published folder |
| Windows Service x64 | `./deploy/windows/publish.ps1` | [Windows Service](deploy/windows/README.md) | `data\pgdatahub.ini` in the published folder |
| Linux x64 with systemd | `dotnet publish PgDataHub.csproj -c Release -r linux-x64 --self-contained true -o publish/linux` | [Linux](deploy/linux/README.md) | `/var/lib/pgdatahub/pgdatahub.ini` |

The installers prompt for database settings and an administrator password. IIS also asks for the application and app pool names. The Windows Service asks for a service name. With the defaults, open `https://localhost:7443/PgDataHub/admin/` for IIS or `https://localhost:7444/admin/` for the Windows Service.

## Documentation

- [Usage guide](docs/en/DOCS.en.md)
- [Architecture and development entry points](docs/en/ARCHITECTURE.en.md)
- [OGC compliance report](docs/en/OGC_COMPLIANCE.en.md)
- [Docker installation and operations](docs/en/DOCKER.md)
- [Deployment](deploy/README.md)

## Main endpoints

| Address | Purpose |
|---|---|
| `/admin/` | Manage roles and API keys |
| `/swagger/` | Explore authorized API operations |
| `/collections` | Discover OGC collections |
| `/collections/{schema}.{table}/items` | Query data and GeoJSON |
| `/functions` | Discover exposed PostgreSQL functions |
| `/health/ready` | Check application and database readiness |

[MIT license](LICENSE).
