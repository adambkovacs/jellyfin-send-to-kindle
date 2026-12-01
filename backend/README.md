# Self-hosted Books backend

Run this optional service to add **Upload books** and **Trash** to one Jellyfin Books library. The service stages one file at a time and keeps receipts for recoverable Trash.

Pair it with the plugin's built-in SMTP delivery. A separate delivery worker needs coordination with the service that moves its source files.

## 1. Prepare a Books library

Use Docker Compose on Linux with a filesystem that supports atomic exclusive rename.

- Put `Books/`, `stage/`, and `trash/` on the same mount.
- Create a separate private state directory on local storage.
- Give the backend account read and write access to all four directories. Give Jellyfin read access only to `Books/`. Restrict `stage/`, `trash/`, and the state directory to the backend account. [Docker bind mounts](https://docs.docker.com/engine/storage/bind-mounts/)

Mount only `Books/` into Jellyfin, read-only. With a Compose-based Jellyfin install, add a bind mount to the Jellyfin service.

```yaml
volumes:
  - /your/books-storage/Books:/media/books:ro
```

1. Create a Books library with `/media/books` as its sole location, or use your equivalent mount path.
2. Turn off metadata and artwork writes to media folders.
3. Review existing sidecars. Under **Metadata readers**, move **Open Packaging Format** ahead of **EPUB Metadata** so reviewed `metadata.opf` fields take precedence.

<details>
<summary>Set the reader order through the Jellyfin API</summary>

If your interface does not expose the order, read `GET /Library/VirtualFolders`. Send `POST /Library/VirtualFolders/LibraryOptions` with the selected library's `Id` and complete `LibraryOptions` object. Update only `LocalMetadataReaderOrder`. [Jellyfin Books](https://jellyfin.org/docs/general/server/media/books/) · [Jellyfin library options](https://github.com/jellyfin/jellyfin/blob/v12.4/MediaBrowser.Model/Configuration/LibraryOptions.cs) · [Library options update](https://github.com/jellyfin/jellyfin/blob/v12.4/Jellyfin.Api/Controllers/LibraryStructureController.cs)

</details>

For a fresh, empty library, place a DRM-free EPUB or PDF in `Books/` during setup and run Jellyfin's native library scan once. Wait until that seed appears as a Book. The backend can then discover new imports with a Books-only refresh. Keep the backend as the sole writer after setup.

## 2. Configure HTTPS and credentials

From this directory, create a private settings file.

```sh
umask 077
cp settings.example.env .env
```

- Set the absolute host paths for storage, state, and TLS in `.env`. Set `BOOKS_UID` and `BOOKS_GID` to the dedicated writer account.
- Set `BOOKS_BACKEND_HOST` to the hostname on your TLS certificate. Place its certificate chain and private key at `fullchain.pem` and `privkey.pem` in the configured TLS directory. Keep the listener reachable only from Jellyfin. The default host bind is loopback. If Jellyfin runs in another container or on another host, bind to a private interface and restrict access at the network layer. The server inside the Jellyfin container or host must trust the issuing CA. [Caddy TLS configuration](https://caddyserver.com/docs/caddyfile/directives/tls)
- Set `JELLYFIN_URL` to Jellyfin's verified HTTPS base URL, including its base path if configured. For a private Jellyfin CA, mount a trusted PEM CA bundle read-only into the backend and set `SSL_CERT_FILE` to its container path. [Jellyfin reverse proxy](https://jellyfin.org/docs/general/post-install/networking/reverse-proxy/)
- Set `JELLYFIN_BOOKS_ROOT` to the path as Jellyfin sees it, and `JELLYFIN_BOOKS_LIBRARY_ID` to the selected library's ID. Use 32 lowercase hexadecimal characters with no hyphens for library and account IDs.
- Create a dedicated native API key in Jellyfin's **Dashboard → API Keys** and set `JELLYFIN_API_KEY`. The backend uses this key to recheck account and item access, verify the storage mapping and refresh the Books catalog. Keep it server-side.
- Run `openssl rand -hex 32` once per service credential. Put a different value in each of `BOOKS_UPLOAD_TOKEN` and `BOOKS_MANAGEMENT_TOKEN`. The management credential also enables the storage check for Jellyfin administrators.
- Set `BOOKS_UPLOAD_USERS` and `BOOKS_MANAGEMENT_USERS` to the comma-separated IDs of accounts you want to grant each capability. Each grant also requires the Jellyfin account to be enabled and allowed into the selected library. A management grant allows moving titles out of the shared library and restoring titles from shared Trash. An empty list grants that capability to nobody, including administrators.

Bring up the backend and HTTPS proxy.

```sh
docker compose config --quiet
docker compose up -d --build
docker compose logs backend https
```

## 3. Connect the plugin

1. Set `BOOKS_MANAGEMENT_URL` (the backend HTTPS base URL) and `BOOKS_MANAGEMENT_TOKEN` in Jellyfin's server environment. Restart Jellyfin after changing its environment.
2. For Upload, set `BOOKS_UPLOAD_CLIENT_NETWORKS` in Jellyfin's server environment to a comma-separated list of your allowed client CIDRs. Set `BOOKS_UPLOAD_ORIGIN` to the exact Jellyfin browser origin, including the scheme and port if present. Allow at least 101 MiB on the Jellyfin proxy's upload route if it limits request sizes. If Jellyfin is behind a reverse proxy, configure Jellyfin to trust that proxy and retain the real client IP for the CIDR check. [Jellyfin reverse proxy](https://jellyfin.org/docs/general/post-install/networking/reverse-proxy/)
3. Open the Books to Kindle plugin settings. Under **Books upload**, select the Books library, enter the backend HTTPS URL and the upload key, then save. Click **Check saved storage mapping** as a Jellyfin administrator. This checks the configured single-path mapping and writer directory readiness. A successful test upload confirms that both processes see the same files.

For upload-only access, provision the management key for the storage check and leave the management grants empty. For Trash-only access, configure the management URL and key and leave the upload key empty.

## 4. Verify with a test book

1. Sign in as a granted user and upload a DRM-free test EPUB or PDF. Wait for indexing and open the Book from the receipt.
2. For a management check, preview, move to Trash, then restore the test Book. Verify that it returns to its original location after indexing.
3. Sign in with an account without grants and verify that Upload and Trash are unavailable.

The writer places each new upload in its own book directory. Trash can move that directory and its recognized sidecars together. It also supports a loose ebook in the Books root. It refuses nested directories that mix multiple ebooks or unrelated files. The storage check inspects the configured management service. Use the same backend URL for upload and management in this setup.

## Limits, backups, and recovery

- The service accepts one file up to 100 MiB. It keeps PDF and EPUB originals as supplied and converts supported DRM-free imports to EPUB.
- Incomplete stages expire after 24 hours. The backend keeps receipts and Trash.
- Pause backend writes before backing up `Books/`, `stage/`, `trash/`, and the private state directory together.
- A storage operation can finish before indexing. If indexing stays pending, check backend logs, the library path, the seed scan, and the metadata reader order.

If the server loses a response during Trash, the plugin settles the original operation with the backend before it can send or move that Book again. Leave the backend URL and its state in place until interrupted operations settle.

See [the plugin setup](../README.md) for delivery and web-client requirements. The backend and plugin use [GPL-3.0-or-later](../LICENSE).
