# Deploying Nido Backend on Railway

This guide covers deploying `nido-backend` (API + EF Core migrator + PostgreSQL) on **Railway Hobby** with Serverless sleep enabled, keeping `nido-frontend` on Vercel and DNS on Cloudflare (`nidoapp.online`).

Out of scope for this minimal deployment: Redis, `nido-comparator`, `nido-ia`, Caddy, and Telegram workers.

## Services

Create a Railway project with two services:

1. **PostgreSQL** (`Postgres`) — Railway managed PostgreSQL service.
2. **API** — Connected to the `nido-backend` GitHub repository (deploys automatically on push) using the repository `Dockerfile` and its `runtime` target (the final stage in `Dockerfile`).

The `runtime` image contains both the API (`/app/Nido.Api.dll`, default `ENTRYPOINT`) and the published EF Core migrator (`/app/migrator/Nido.Migrator.dll`) in a separate folder to avoid assembly collisions.

## Service Settings (API)

| Setting | Value | Notes |
|---|---|---|
| Dockerfile target | `runtime` | Default final stage in `Dockerfile` |
| Pre-deploy command | `dotnet /app/migrator/Nido.Migrator.dll` | Applies pending EF Core migrations before starting the API (`Nido.Api` skips `MigrateAsync()` in `Production`) |
| Healthcheck path | `/health` | Verifies PostgreSQL connectivity (`CanConnectAsync`); returns `200` `{"status":"healthy"}` or `503` |
| Port | `8080` | Set `PORT=8080` in Railway variables (matches `EXPOSE 8080` and .NET 10's default `ASPNETCORE_HTTP_PORTS=8080`). If you use another port, set `ASPNETCORE_HTTP_PORTS` to the same value because ASP.NET Core does not read `PORT`. |

## Environment Variables

### Core (Required to Boot in Production)

| Variable | Value / Format | Notes |
|---|---|---|
| `ASPNETCORE_ENVIRONMENT` | `Production` | Enables production validation, disables OpenAPI/Scalar and auto-migration on API startup, and enforces `Secure` cookies |
| `PORT` | `8080` | Tells Railway which container port to route traffic to; matches `ASPNETCORE_HTTP_PORTS=8080` |
| `ConnectionStrings__DefaultConnection` | `Host=${{Postgres.PGHOST}};Port=${{Postgres.PGPORT}};Database=${{Postgres.PGDATABASE}};Username=${{Postgres.PGUSER}};Password=${{Postgres.PGPASSWORD}};Connection Idle Lifetime=60` | Must be in **Npgsql key-value format** (not a `postgresql://` URL) because both `Nido.Migrator` and `Nido.Api` pass it directly to Npgsql. Replace `Postgres` if your Railway Postgres service has a different name. `Connection Idle Lifetime=60` releases idle pooled connections quickly for Serverless sleep |
| `Jwt__Key` | `<high-entropy-secret>` | Required at startup (`JwtOptions`); use at least 32 random bytes |
| `Google__ClientId` | `<google-oauth-client-id>` | Required at startup (`GoogleOptions`) |
| `Frontend__BaseUrl` | `https://nidoapp.online` | Required absolute HTTPS URL in `Production` (`FrontendOptions`). Defaults to `https://nidoapp.online` in `appsettings.Production.json` |
| `MercadoPago__Mode` | `Disabled` | Boots without Mercado Pago credentials; checkout and confirm return `503` and webhooks return `200 OK` |
| `ForwardedHeaders__Enabled` | `true` | Honors Railway's TLS proxy `X-Forwarded-For` and `X-Forwarded-Proto` headers (`ForwardLimit=1`) so rate limiting and scheme detection see the real client IP and `https` |
| `Cors__AllowedOrigins__0` | `https://nidoapp.online` | Primary frontend origin |
| `Cors__AllowedOrigins__1` | `https://www.nidoapp.online` | Secondary `www` frontend origin |

> **Warning (`ForwardedHeaders__Enabled`):** Only enable `ForwardedHeaders__Enabled=true` while the API is reachable solely through Railway's public HTTP edge (no Railway TCP proxy, no private-network exposure, and keep Cloudflare set to **DNS only**, not proxied). Because Railway's proxy IPs are not fixed, `KnownProxies`/`KnownIPNetworks` are cleared (`ForwardLimit=1`); any direct path or extra proxy hop would let clients spoof their IP and bypass per-IP rate limiting.

### Object Storage — Cloudflare R2 (`Spaces__*`)

Set `Spaces__Enabled=true` to store uploaded images in Cloudflare R2. When `Spaces__Enabled=true`, startup validation requires `Bucket`, `Endpoint`, `PublicBaseUrl`, `AccessKey`, and `SecretKey` to be non-empty, and profile image URLs also resolve from `Spaces__PublicBaseUrl`.

| Variable | Value / Format | Notes |
|---|---|---|
| `Spaces__Enabled` | `true` | Set `false` only if temporarily deferring object storage |
| `Spaces__Bucket` | `<r2-bucket-name>` | Target R2 bucket |
| `Spaces__Endpoint` | `https://<account-id>.r2.cloudflarestorage.com` | Cloudflare R2 S3-compatible endpoint |
| `Spaces__AccessKey` | `<r2-access-key-id>` | R2 API token access key ID |
| `Spaces__SecretKey` | `<r2-secret-access-key>` | R2 API token secret access key |
| `Spaces__PublicBaseUrl` | `https://<public-r2-domain>` | Public base URL used to serve uploaded assets (custom domain or `r2.dev`) |
| `Spaces__ForcePathStyle` | `true` | Required for Cloudflare R2 S3 compatibility |
| `Spaces__AuthenticationRegion` | `auto` | SigV4 signing region expected by R2 |
| `Spaces__DisablePayloadSigning` | `true` | Required by Cloudflare R2 for S3 SDK uploads |
| `Spaces__UsePublicReadAcl` | `false` | R2 does not support S3 canned `PublicRead` ACLs |

### Email — Resend (Optional at Boot)

Not required to pass startup checks, but sending invitation or password-reset emails in `Production` throws if `RESEND_API_KEY` is missing.

| Variable | Value / Format | Notes |
|---|---|---|
| `RESEND_API_KEY` | `<resend-api-key>` | Resend API token |
| `Email__FromAddress` | `<verified-sender@nidoapp.online>` | Optional; defaults to `onboarding@resend.dev` |
| `Email__FromName` | `Nido` | Optional; defaults to `Nido` |

## Serverless Sleep Notes

Enable **Serverless** (app sleeping) on the Railway API service to minimize Hobby plan usage:

- **Keep `Telegram__BotToken` empty/unset.** When `Telegram__BotToken` is populated, `Nido.Api` starts `TelegramOutboxWakeupService`, `TelegramBatchingWorker`, and `TelegramSenderWorker`, whose background PostgreSQL/polling activity can prevent the service from sleeping.
- **`AlertaDiariaWorker` will not fire while asleep.** Daily alerts are scheduled in-process for `11:00 UTC` (`08:00` Argentina / UTC-3) via `Task.Delay`. While the container is asleep, no alerts run; when woken after `11:00 UTC`, the worker schedules the next run for the following day.
- **Cold-start `502` on first wake.** The first request arriving after a sleep period may receive a transient `502` while Railway boots the container and waits for `/health`. A retry succeeds once the instance is awake.

## Usage Limits

In Railway **Account / Workspace Settings -> Usage Limits**, configure:

- **Email alert:** `$5`
- **Hard limit:** `$10` (the minimum hard limit Railway allows)

## Custom Domain & Cloudflare DNS (`api.nidoapp.online`)

1. In the Railway API service **Settings -> Networking -> Custom Domain**, add `api.nidoapp.online` and copy the Railway-provided CNAME target (for example `<id>.up.railway.app`).
2. In **Cloudflare DNS** for `nidoapp.online`, create or update the record:
   - **Type:** `CNAME`
   - **Name:** `api`
   - **Target:** `<railway-provided-target>`
   - **Proxy status:** **DNS only** (grey cloud — required so Railway can provision and renew TLS directly)
3. Once Railway marks the certificate active, verify the deployment:

```bash
curl -i https://api.nidoapp.online/health
```

Expected response: `HTTP/2 200` with `{"status":"healthy"}`.
