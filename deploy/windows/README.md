# Install as a Windows Service

1. Download [PgDataHub-windows-x64.zip](https://github.com/akayburkay/PgDataHub/releases/latest/download/PgDataHub-windows-x64.zip) and extract it into the folder where the service should stay. The package includes the .NET runtime.
2. Open **PowerShell as Administrator** in that folder and run `.\install.ps1`.
3. Enter the PostgreSQL connection details, choose an administrator password of at least 12 characters, and enter a Windows service name. Press Enter to accept the suggested name.
4. Open `https://localhost:7444/admin/` on the server and sign in. The service uses a local self-signed certificate and starts automatically with Windows.

The extracted folder becomes the service's permanent application folder. To install elsewhere, move the files there before running `install.ps1`. You can run `.\install.ps1 -Port 7445` to select a different HTTPS port.

To change the database later, edit **data\pgdatahub.ini** inside the extracted folder, section `[database]`. Run `Restart-Service <your-service-name>` in administrator PowerShell and check `https://localhost:7444/health/ready`, using your chosen port.
