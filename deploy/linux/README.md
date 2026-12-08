# Install on Linux x64

Use a glibc-based x64 Linux host with systemd, the .NET 10 SDK for publishing, and the native dependencies for .NET 10. Run these steps in Bash on the server.

1. From the repository root, publish the self-contained application and copy its configuration template and service file. Then copy the published files to the installation directory.

   ```bash
   dotnet publish PgDataHub.csproj -c Release -r linux-x64 --self-contained true -o publish/linux
   install -Dm644 deploy/iis/pgdatahub.ini publish/linux/data/pgdatahub.ini
   cp deploy/linux/pgdatahub.service publish/linux/
   sudo mkdir -p /opt/pgdatahub
   sudo cp -a publish/linux/. /opt/pgdatahub/
   cd /opt/pgdatahub
   ```

2. Install the service definition and create its private settings directory. Use a persistent service account so it can update its configuration.

   ```bash
   sudo useradd --system --user-group --home-dir /var/lib/pgdatahub --shell /usr/sbin/nologin pgdatahub
   sudo install -d -m 0700 -o pgdatahub -g pgdatahub /var/lib/pgdatahub
   sudo install -m 0600 -o pgdatahub -g pgdatahub data/pgdatahub.ini /var/lib/pgdatahub/
   sudo install -m 0644 pgdatahub.service /etc/systemd/system/
   sudoedit /var/lib/pgdatahub/pgdatahub.ini
   ```

   In `[database]`, set `host`, `port`, `database`, `user`, and `password`. To enable admin sign-in, generate a password hash and add the output as `passwordHash=...` under a new `[admin]` section in the same file.

   ```bash
   read -rsp 'Admin password (12+ characters): ' admin_password; echo
   printf '%s\n' "$admin_password" | ./PgDataHub --hash-admin-password
   unset admin_password
   ```

3. Start the service and verify that it can reach PostgreSQL.

   ```bash
   sudo systemctl daemon-reload
   sudo systemctl enable --now pgdatahub
   curl --fail http://127.0.0.1:5080/health/ready
   ```

4. For the admin console, point an HTTPS reverse proxy on this host at `http://127.0.0.1:5080`. In an existing TLS-enabled Nginx server block, use the following location and reload Nginx. Open `https://YOUR-HOST/admin/` and sign in.

   ```nginx
   location / {
       proxy_pass http://127.0.0.1:5080;
       proxy_set_header Host $host;
       proxy_set_header X-Forwarded-Proto $scheme;
       proxy_set_header X-Forwarded-For $remote_addr;
   }
   ```

After changing **/var/lib/pgdatahub/pgdatahub.ini**, run `sudo systemctl restart pgdatahub`. To change the listening port, edit `ASPNETCORE_URLS` in **/etc/systemd/system/pgdatahub.service**, update the proxy, and run `sudo systemctl daemon-reload` before restarting. For startup logs, run `journalctl -u pgdatahub -n 50`.
