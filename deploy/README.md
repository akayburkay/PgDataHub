# Deployment

Build from the repository root with the .NET 10 SDK. Publish each target to its own folder. The IIS and Windows Service scripts prepare a clean configuration template and an installer in the output folder.

| Target | Build command | Installation |
|---|---|---|
| IIS | `./deploy/iis/publish.ps1` | [IIS guide](iis/README.md) |
| Windows Service | `./deploy/windows/publish.ps1` | [Windows Service guide](windows/README.md) |
| Linux systemd | `dotnet publish PgDataHub.csproj -c Release -r linux-x64 --self-contained true -o publish/linux` | [Linux guide](linux/README.md) |
| Docker | `docker compose -f deploy/docker/docker-compose.yml up -d --build` | [Docker guide](../docs/en/DOCKER.md) |

The Windows build outputs are `publish/iis` and `publish/windows`. Extract or copy an output folder to its permanent location before running its installer. Run the installer in administrator PowerShell from that folder. Its `data/pgdatahub.ini` contains the database settings and administrator password hash after setup.
