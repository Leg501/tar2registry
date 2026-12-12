# tar2registry

**English** | [Русский](README.ru.md)

[![Build](https://github.com/Leg501/tar2registry/actions/workflows/build.yml/badge.svg)](https://github.com/Leg501/tar2registry/actions/workflows/build.yml)
[![.NET 10](https://img.shields.io/badge/.NET-10-512bd4)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/license-MIT-green.svg)](LICENSE)

A small web UI for a private **Docker Registry v2**. Browse repositories and tags, copy `docker pull` commands, and upload images from `docker save` archives directly in a browser — **no Docker daemon required on the server**.

Designed for offline image delivery: build an image on one machine, bring the tar archive to an isolated network, and publish it to a local registry through [skopeo](https://github.com/containers/skopeo).

![tar2registry web interface](docs/screenshot.png)

## Features

- **Image catalog** with registry pagination, live filtering, and scrollable tag lists.
- **Tar and tar.gz uploads** with automatic repository/tag suggestions from `manifest.json`.
- **Multiple destination tags** for the uploaded image.
- **Upload progress**, including the server-side push stage.
- **Optional UI password** and Basic authentication for the upstream registry.
- **Russian, English, German, Spanish, and Chinese** interface languages.
- Optional manifest deletion, disabled by default.
- A single non-root container with a `/healthz` endpoint.

## Quick start

> The application needs an existing Registry v2. The example below starts an unauthenticated registry that is accessible only inside the Compose network and protects the web UI with a password.

Create `docker-compose.yml`:

```yaml
services:
  registry:
    image: registry:2
    restart: unless-stopped
    volumes:
      - registry-data:/var/lib/registry

  tar2registry:
    image: ghcr.io/leg501/tar2registry:latest
    restart: unless-stopped
    depends_on:
      - registry
    ports:
      - "5001:8000"
    environment:
      REGISTRY_URL: http://registry:5000
      # Host shown to users and used in docker pull; keep REGISTRY_URL internal.
      # REGISTRY_PUBLIC_HOST: registry.example.com:5000
      APP_PASSWORD: ${APP_PASSWORD:?Set APP_PASSWORD in .env}
      ENABLE_DELETE: "false"
    volumes:
      - upload-tmp:/tmp

volumes:
  registry-data:
  upload-tmp:
```

Create `.env` next to it:

```dotenv
APP_PASSWORD=replace-with-a-strong-password
```

Start the services:

```bash
docker compose up -d
```

Open **http://localhost:5001**, sign in, and upload a `docker save` archive.

The registry itself is not published to the host in this example. To pull images from another machine, expose and secure it separately, then set `REGISTRY_PUBLIC_HOST` to the address reachable from client machines. Keep `REGISTRY_URL` pointing to the internal registry address used by the backend and skopeo.

## Upload an image

Save an image on a machine with Docker:

```bash
docker save --output backend.tar registry.example.com/team/backend:2026.12.11
```

Gzip compression is also supported:

```bash
docker save registry.example.com/team/backend:2026.12.11 | gzip > backend.tar.gz
```

In the web UI:

1. Select the archive.
2. If it contains multiple images, choose the image to upload.
3. Check the suggested registry path and tags.
4. Add custom tags if needed.
5. Click **Upload**.

The source registry, including a port, is removed from archive references. For example, `registry.example:5000/team/backend:stable` becomes repository `team/backend` with tag `stable` in the destination registry.

After uploading, click a tag to copy its pull command:

```bash
docker pull registry.example.com/team/backend:2026.12.11
```

## Configuration

| Variable | Description | Default |
|---|---|---|
| `REGISTRY_URL` | Upstream Registry v2 base URL. Must be an absolute `http(s)` URL with a host and optional port; userinfo, path, query and fragment are rejected at startup. Its authority is used for catalog, delete, skopeo and the auth file. | `http://registry:5000` |
| `REGISTRY_PUBLIC_HOST` | Host or `host:port` shown in the UI and used in `docker pull` commands. Must not contain a scheme, path, query or userinfo. It never affects backend requests or the auth file. | Authority from `REGISTRY_URL` |
| `REGISTRY_USER` | Optional username for Basic authentication. | Empty |
| `REGISTRY_PASSWORD` | Password for the upstream registry. | Empty |
| `APP_PASSWORD` | Password for the web UI. Empty disables authentication and is not recommended. | Empty |
| `ENABLE_DELETE` | Enables manifest deletion by digest after a preview of all related tags. **Every listed tag is deleted with the manifest.** | `false` |
| `MAX_UPLOAD_GB` | Maximum input archive size in GiB. Use `.` as the decimal separator. | `5` |
| `MAX_EXPANDED_UPLOAD_GB` | Maximum size after gzip decompression. `manifest.json` is additionally limited to 16 MiB. | `4 × MAX_UPLOAD_GB` |
| `MAX_UPLOAD_TAGS` | Maximum number of destination tags in one upload (1–1000). | `20` |
| `UPLOAD_TIMEOUT_SECONDS` | Deadline for archive inspection and upload, including receiving the archive and all skopeo copies, in seconds (1–86400). Passed to skopeo as `--command-timeout`. | `7200` |
| `UPLOAD_TMPDIR` | Directory for streamed inspect/upload files, the auth file, and skopeo `--tmpdir`. Created at startup if missing. | System temp directory (`/tmp` in the container) |
| `REGISTRY_TLS_VERIFY` | Verify the registry certificate for skopeo uploads. | `false` |
| `DEFAULT_LANGUAGE` | Initial UI language: `ru`, `en`, `de`, `es`, or `zh`. | `ru` |
| `SKOPEO_PATH` | Path to the skopeo executable. | `skopeo` (`/usr/bin/skopeo` in the container) |

The application listens on port **8000** inside the container.

### Existing registry and Docker networks

The `docker-compose.yml` supplied with the repository contains only the UI service. Its default `registry:5000` hostname must resolve to an existing registry on the same Docker network. Configure an external network/alias or replace `REGISTRY_URL` with the actual address.

Example for a registry that already runs in another Compose project:

```yaml
services:
  tar2registry:
    networks:
      - default
      - registry-net
    environment:
      REGISTRY_URL: http://registry:5000
      REGISTRY_PUBLIC_HOST: registry.example.com:5000

networks:
  registry-net:
    external: true
    name: existing-registry-network
```

The external network must contain a container reachable as `registry` (or set `REGISTRY_URL` to its actual name). `REGISTRY_PUBLIC_HOST` is optional; without it the UI shows the authority from `REGISTRY_URL`.

If the registry runs directly on the Docker host, use host networking where supported:

```yaml
network_mode: host
environment:
  REGISTRY_URL: http://localhost:5000
```

## Temporary storage

The inspect and upload endpoints stream the multipart file directly to one temporary tar in `UPLOAD_TMPDIR`; they do not keep a second backend copy. Skopeo uses the same directory for its working files and may decompress gzip content there.

Plan free space conservatively as:

```text
compressed upload size + expanded archive size + skopeo working space
```

With the defaults, that worst case is larger than `MAX_UPLOAD_GB + MAX_EXPANDED_UPLOAD_GB` (for example, more than 25 GiB), plus a safety margin. For large images, mount a sufficiently large volume at the configured directory:

```yaml
environment:
  UPLOAD_TMPDIR: /tmp
volumes:
  - upload-tmp:/tmp
```

Archive inspections and uploads are processed one at a time. A named volume avoids host ownership setup; a bind-mounted host directory must be writable by the non-root container user. When the upload deadline expires, the skopeo process tree is killed and awaited before cleanup; if it does not stop, the error is logged and subsequent uploads remain blocked until restart.

## Security notes

- The built-in HTTP listener does not provide TLS. For remote access, use an **HTTPS reverse proxy**.
- Set a strong `APP_PASSWORD`; an empty value leaves the UI and API unauthenticated.
- Registry credentials are read from environment variables and passed to skopeo through a temporary auth file.
- `REGISTRY_TLS_VERIFY=false` disables certificate verification **only for skopeo uploads**. Catalog and delete requests still use normal platform TLS validation. A private CA and valid certificates are recommended.
- The host shown in pull commands comes from `REGISTRY_PUBLIC_HOST`, or from `REGISTRY_URL` when it is not set. If that address is an internal Docker DNS name, clients outside the network will not be able to use the commands directly.

## Limitations

- Input must be a `docker save` archive containing `manifest.json`; OCI archives are not supported.
- Multi-image archives (`docker save imageA imageB`) are supported by selecting one image in the UI; the API uses `sourceIndex` and passes `docker-archive:<path>:@<index>` to skopeo. One upload still publishes one selected image.
- When uploading several tags, each tag is copied separately. A partial failure returns HTTP `207` with `succeededTags` and per-tag `failedTags`; the UI shows a warning, keeps the form for retry, and refreshes the catalog. The upload deadline still applies to the whole operation.
- Pagination is followed for both the catalog and `/tags/list`, including relative and absolute same-origin `Link` values. Cross-origin or malformed links, link cycles, and more than 1000 pages are treated as upstream errors; Basic credentials are never sent outside the configured registry.
- Deletion is **manifest deletion by digest**, not isolated untagging. A preview shows the digest and every related tag before confirmation; deleting the manifest deletes all listed tags. The expected digest and related-tag set are checked again before deletion to detect changes since the preview. All pages of the tag list are read before building the alias set, and any page failure cancels the preview instead of returning an incomplete list. Disk space is reclaimed only after registry garbage collection.

## Development

Prerequisites: **.NET 10 SDK**, **skopeo**, and a reachable Registry v2.

```bash
REGISTRY_URL=http://localhost:5000 \
ASPNETCORE_URLS=http://localhost:5080 \
dotnet run --project src/Tar2Registry/Tar2Registry.csproj
```

Open `http://localhost:5080`.

Build the container locally:

```bash
docker build -t tar2registry .
```

Current review notes and remaining fixes are tracked in [docs/review-2026-12-12.md](docs/review-2026-12-12.md).

A push to `main` triggers GitHub Actions and publishes `ghcr.io/leg501/tar2registry` with `latest` and commit-SHA tags.

## API endpoints

| Method | Endpoint | Purpose |
|---|---|---|
| `GET` | `/healthz` | Liveness check |
| `GET` | `/api/catalog` | Repositories and tags |
| `POST` | `/api/inspect` | Read RepoTags from an archive |
| `POST` | `/api/upload` | Push an archive through skopeo; `sourceIndex` selects an image in a multi-image archive |
| `GET` | `/api/delete/preview` | Digest and all related tags for deletion (when enabled) |
| `POST` | `/api/delete` | Delete a manifest when enabled; requires `expectedDigest` and the full alias list from the preview |

## License

[MIT](LICENSE)
