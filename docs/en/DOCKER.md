# Docker Installation

This setup starts only PgDataHub. Connect it to an existing PostgreSQL server; enable PostGIS on that server only if you use spatial data. Application configuration is persisted in a named volume.

## Requirements

- Windows/macOS: a current Docker Desktop installation
- Linux: Docker Engine and Docker Compose v2
- A PostgreSQL server reachable from the container

```bash
docker version
docker compose -f deploy/docker/docker-compose.yml version
```

## First Installation

From the repository root, create your local environment file:

```bash
cp .env.example .env
```

On Windows PowerShell, use `Copy-Item .env.example .env` instead.

Set the address and credentials of your PostgreSQL server and a strong admin key in `.env`:

```dotenv
PGDATAHUB_DB_HOST=your-postgresql-host
PGDATAHUB_DB_PORT=5432
PGDATAHUB_DB_NAME=your-database
PGDATAHUB_DB_USER=your-database-user
PGDATAHUB_DB_PASSWORD=a-long-random-database-password
PGDATAHUB_ADMIN_KEY=a-long-random-admin-key-at-least-16-characters
```

The host must be reachable **from inside the container**. For a PostgreSQL server on the Docker host, use `host.docker.internal` on Docker Desktop. On Linux, use a reachable host address or configure Docker's host gateway. Make sure PostgreSQL accepts connections from the container.

Start PgDataHub:

```bash
docker compose -f deploy/docker/docker-compose.yml up -d --build
docker compose -f deploy/docker/docker-compose.yml ps
```

When `pgdatahub` reports `healthy`, open <http://localhost:5270/admin/> and sign in with the `PGDATAHUB_ADMIN_KEY` value.

If you previously used the bundled `db` service, move its data to your PostgreSQL server before switching `PGDATAHUB_DB_HOST`. After verifying the new connection, `docker compose -f deploy/docker/docker-compose.yml up -d --build --remove-orphans` stops the old database container. Its old Docker volume remains until you remove it separately.

## Verify the Installation

```bash
curl http://localhost:5270/health/live
curl http://localhost:5270/health/ready
curl -H "X-API-Key: YOUR_ADMIN_KEY" http://localhost:5270/metadata
```

The health endpoints should report `ok` and `ready`. `/metadata` should return `401` without credentials and `200` with a valid admin key.

```bash
docker compose -f deploy/docker/docker-compose.yml logs -f pgdatahub
```

## Configuration and Persistence

- Application configuration is stored in the `pgdatahub_config` volume.
- On first startup, a secure template is copied into the configuration volume.
- Database connection values are applied from the Compose environment.
- Only the SHA-256 hash of the admin key is stored; the raw key is never written to configuration.
- Changing the admin key in `.env` and recreating the service safely rotates the Docker-managed key.
- Administration console changes are persisted and applied immediately.

PgDataHub is published only on `127.0.0.1:5270` by default. Change `PGDATAHUB_PORT` in `.env` and run `docker compose -f deploy/docker/docker-compose.yml up -d` to use another port.

Grant the database user only the minimum permissions required for the schemas and objects being exposed.

## Upgrade

```bash
git pull
docker compose -f deploy/docker/docker-compose.yml up -d --build
docker compose -f deploy/docker/docker-compose.yml ps
```

The application configuration volume is preserved. Back up application configuration and your PostgreSQL server before production upgrades.

## Backup

Back up PostgreSQL using the backup procedure for your existing server. This Compose file does not run or store the database.

Export application configuration:

```bash
docker compose -f deploy/docker/docker-compose.yml exec -T pgdatahub sh -c "cat /data/pgdatahub.ini" > pgdatahub.docker.ini
```

Backups may contain database data and API key hashes. Store them securely.

## Stop or Remove the Stack

Stop services while preserving data:

```bash
docker compose -f deploy/docker/docker-compose.yml down
```

`docker compose -f deploy/docker/docker-compose.yml down -v` deletes the application configuration volume. It does not delete your PostgreSQL server or its data.

## Production Security Checklist

- Replace every example value in `.env`, and never commit that file.
- Use a TLS-terminating reverse proxy such as Caddy, Traefik, or Nginx.
- Restrict access to your PostgreSQL server to trusted clients.
- Restrict the administration console to a trusted network or VPN.
- Give non-admin clients separate API keys and least-privilege roles.
- Rotate API keys periodically. Raw keys are displayed only once when created.

## Troubleshooting

For a TLS reverse proxy, configure its actual address in the application container. For example, a `compose.override.yml` for a proxy on a dedicated network can contain:

```yaml
services:
  pgdatahub:
    environment:
      ReverseProxy__KnownProxies__0: "172.30.0.2"
      Cors__AllowedOrigins__0: "https://maps.example.com"
      Metadata__PollIntervalSeconds: "60"
      Metadata__DebounceMilliseconds: "500"
```

Use your deployment's proxy IP and browser origin. The proxy must forward `X-Forwarded-For` and `X-Forwarded-Proto`; the admin login limiter then applies per client IP. Multiple origins use numbered CORS entries. Without an origin list, cross-origin GET requests are allowed and browser credentials are disabled. Managed databases can run without event trigger privileges; metadata still refreshes by polling. See [DOCS.en.md](DOCS.en.md#browser-access-and-reverse-proxies) for the available settings.

If PgDataHub cannot connect to PostgreSQL, check `PGDATAHUB_DB_HOST`, the server's connection permissions, and `docker compose -f deploy/docker/docker-compose.yml logs pgdatahub`. Changing `.env` does not change credentials on the PostgreSQL server.

If Docker Desktop cannot start or reports local socket errors involving paths such as `engine.sock` or `dockerInference`, the failure occurs before Compose or PgDataHub runs. Repair or reset Docker Desktop, or use its official diagnostics.
