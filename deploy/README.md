# Deployment

Download a ready-to-install package from the [latest GitHub release](https://github.com/akayburkay/PgDataHub/releases/latest). All packages connect to an existing PostgreSQL server; no database is installed with PgDataHub.

| Host | Package | Instructions |
|---|---|---|
| IIS on Windows x64 | [PgDataHub-iis.zip](https://github.com/akayburkay/PgDataHub/releases/latest/download/PgDataHub-iis.zip) | [IIS](iis/README.md) |
| Windows Service x64 | [PgDataHub-windows-x64.zip](https://github.com/akayburkay/PgDataHub/releases/latest/download/PgDataHub-windows-x64.zip) | [Windows Service](windows/README.md) |
| Linux x64 with systemd | [PgDataHub-linux-x64.tar.gz](https://github.com/akayburkay/PgDataHub/releases/latest/download/PgDataHub-linux-x64.tar.gz) | [Linux](linux/README.md) |
| Docker | Build from the repository | [Docker](../docs/en/DOCKER.md) |

Extract the Windows package into the folder where it will stay, then run `install.ps1` there in administrator PowerShell. The installer asks for the database connection and administrator password. IIS also asks for the application and app pool names; Windows Service asks for the service name. To change database settings later, edit `data/pgdatahub.ini` in that folder.

To build your own Windows packages from source with the .NET 10 SDK, run `./deploy/iis/publish.ps1` or `./deploy/windows/publish.ps1` from the repository root. Their outputs are `publish/iis` and `publish/windows`.
