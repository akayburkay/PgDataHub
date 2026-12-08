# Install on IIS

1. Enable IIS with the IIS Management Scripts and Tools feature. Install the x64 .NET 10 ASP.NET Core Hosting Bundle after enabling IIS.
2. Download [PgDataHub-iis.zip](https://github.com/akayburkay/PgDataHub/releases/latest/download/PgDataHub-iis.zip) and extract it into the folder where the application should stay. `install.ps1` is inside the ZIP.
3. Open PowerShell as Administrator in that folder and run `.\install.ps1`. Windows PowerShell 5.1 and PowerShell 7 can start the installer.
4. Enter the PostgreSQL connection details, choose an administrator password of at least 12 characters, and enter the IIS application name and application pool name. Press Enter to accept the suggested names. Choose an unused HTTPS port with `.\install.ps1 -Port 7445` when needed.
5. Open `https://localhost:7443/PgDataHub/admin/` on the server and sign in. Use your chosen application name in the URL. The installer uses a local self-signed certificate.

The installer uses the published folder as the application path under **Default Web Site**, creates a separate app pool, and adds a local HTTPS binding. To use another location, move the published files there before running `install.ps1`. The selected port must be free.

To change the database later, edit **data\pgdatahub.ini** inside the extracted folder, section `[database]`, and recycle the app pool in IIS Manager. Check `https://localhost:7443/PgDataHub/health/ready` for database readiness, using your chosen application name and port.
