# Deploying Nido Backend for Free (Render + Neon + Vercel)

Current free deployment of `nido-backend`: no paid plan and no credit card. The paid alternative is [`deploy-railway.md`](deploy-railway.md).

| Piece | Service | Plan |
|---|---|---|
| Frontend (`nido-frontend`) | Vercel | Free (unchanged) |
| API (`Nido.Api`) | Render web service, built from the repo `Dockerfile` (`runtime` target) | Free |
| PostgreSQL | Neon Postgres | Free |
| Uploaded images | Neon Object Storage (S3-compatible) | Free |

Out of scope: Redis, `nido-comparator`, Caddy, and Telegram workers. Recipe AI runs directly inside `Nido.Api` via OpenAI.

## 1. Neon: Postgres and Object Storage

1. Create a Neon project. Pick a region that supports Object Storage: `aws-us-east-1`, `aws-us-east-2`, `aws-eu-central-1` or `aws-ap-southeast-1`. The region cannot be changed later.
2. From the Neon Console copy the host, database, user and password of the branch and build the connection string in **Npgsql key-value format** (not a `postgresql://` URL, because `Nido.Api` and `Nido.Migrator` pass it directly to Npgsql):

```text
Host=<neon-host>;Port=5432;Database=<db>;Username=<user>;Password=<password>;SSL Mode=Require;Connection Idle Lifetime=60
```

`SSL Mode=Require` is mandatory on Neon. `Connection Idle Lifetime=60` releases idle pooled connections quickly so Neon can scale to zero (it suspends compute after 5 minutes without activity; the next query wakes it).

## 2. Render: web service

Create **New -> Web Service** from the `nido-backend` GitHub repository and set:

| Setting | Value | Notes |
|---|---|---|
| Language / Runtime | `Docker` | Uses the repo `Dockerfile` |
| Dockerfile path | `./Dockerfile` | Default |
| Build target | nothing to set | `runtime` is the last stage in `Dockerfile`, and Docker builds the last stage by default. Do not add stages after `runtime`. |
| Instance type | `Free` | |
| Branch / Auto-Deploy | `main` / `On Commit` | Deploys on every push to `main` |
| Health Check Path | `/health` | Returns `200` `{"status":"healthy"}` when PostgreSQL is reachable, `503` otherwise |
| `PORT` (env var) | `8080` | Matches `EXPOSE 8080` and .NET 10's default `ASPNETCORE_HTTP_PORTS=8080`. If you use another port, set `ASPNETCORE_HTTP_PORTS` to the same value because ASP.NET Core does not read `PORT`. |

## 3. Environment variables (Render -> Environment)

### Core (required to boot in Production)

| Variable | Value / Format | Notes |
|---|---|---|
| `ASPNETCORE_ENVIRONMENT` | `Production` | Enables production validation, disables OpenAPI/Scalar and auto-migration on startup, enforces `Secure` cookies |
| `PORT` | `8080` | See the table above |
| `ConnectionStrings__DefaultConnection` | Neon string from step 1 | Npgsql key-value format with `SSL Mode=Require` |
| `Jwt__Key` | `<high-entropy-secret>` | Required at startup; at least 32 random bytes |
| `Google__ClientId` | `<google-oauth-client-id>` | Required at startup |
| `Frontend__BaseUrl` | `https://nidoapp.online` | Absolute HTTPS URL, required in `Production`. Defaults to `https://nidoapp.online` in `appsettings.Production.json`; set it to the Vercel/landing origin if that differs. |
| `MercadoPago__Mode` | `Disabled` | Boots without Mercado Pago credentials; checkout and confirm return `503`, webhooks return `200 OK` |
| `ForwardedHeaders__Enabled` | `true` | Honors Render's TLS proxy `X-Forwarded-For` / `X-Forwarded-Proto` (`ForwardLimit=1`) so rate limiting and scheme detection see the real client IP and `https` |
| `Cors__AllowedOrigins__0` | `https://nidoapp.online` | Primary frontend origin (use the Vercel URL if the custom domain is not set up) |
| `Cors__AllowedOrigins__1` | `https://www.nidoapp.online` | Secondary `www` origin |

> **Warning (`ForwardedHeaders__Enabled`):** Enable it only while the API is reachable solely through Render's public HTTPS edge, and keep Cloudflare on **DNS only** (not proxied) for `api.nidoapp.online`. Proxy IPs are not fixed, so `KnownProxies`/`KnownIPNetworks` are cleared (`ForwardLimit=1`); any direct path or extra proxy hop would let clients spoof their IP and bypass per-IP rate limiting.

### Object storage: Neon Object Storage (`Spaces__*`)

> **Verify with one upload after deploy.** The values below come from Neon's documentation, not from a real upload against this API yet. Upload one image through the app and confirm that it is stored and that its public URL loads.

1. In the **Neon Console**, create a bucket with access level **`public_read`**. The access level cannot be changed later, and buckets created through the S3 API are always private, so create it in the Console.
2. Create a storage credential (access key + secret key) in the Console.
3. Set:

| Variable | Value / Format | Notes |
|---|---|---|
| `Spaces__Enabled` | `true` | When `true`, startup requires `Bucket`, `Endpoint`, `PublicBaseUrl`, `AccessKey`, `SecretKey` |
| `Spaces__Bucket` | `<bucket-name>` | The `public_read` bucket |
| `Spaces__Endpoint` | value of `AWS_ENDPOINT_URL_S3` | Branch storage endpoint shown in the Neon Console |
| `Spaces__AccessKey` | `<access-key-id>` | Credential from step 2 |
| `Spaces__SecretKey` | `<secret-access-key>` | Credential from step 2 |
| `Spaces__PublicBaseUrl` | `https://<branch-endpoint-host>/<bucket-name>` | Public object URLs have the form `https://<branch-id>.storage.c-<N>.<region>.aws.neon.tech/<bucket>/<object-key>`; the base URL is everything before `/<object-key>` |
| `Spaces__ForcePathStyle` | `true` | Neon supports path-style requests only |
| `Spaces__AuthenticationRegion` | `<project-region>` | SigV4 signing region, e.g. `us-east-2` |
| `Spaces__UsePublicReadAcl` | `false` | ACL calls return `501` on Neon; public access comes from the bucket's `public_read` level |
| `Spaces__DisablePayloadSigning` | leave unset (default `false`) | Not required by Neon per its docs. Confirm on the first real upload; set to `true` only if uploads fail with a payload-signing/checksum error. |

### Email: Resend (optional at boot)

Sending invitation or password-reset emails in `Production` throws if `RESEND_API_KEY` is missing.

| Variable | Value / Format | Notes |
|---|---|---|
| `RESEND_API_KEY` | `<resend-api-key>` | Resend API token |
| `Email__FromAddress` | `<verified-sender@nidoapp.online>` | Optional; defaults to `onboarding@resend.dev` |
| `Email__FromName` | `Nido` | Optional; defaults to `Nido` |

### Recipe AI: OpenAI (optional at boot)

`Nido.Api` boots normally when `OpenAI__ApiKey` is unset; AI endpoints return `503 AI_SERVICE_UNAVAILABLE` until a key is configured.

| Variable | Value / Format | Notes |
|---|---|---|
| `OpenAI__ApiKey` | `<openai-api-key>` | Required for recipe AI endpoints; never logged |
| `OpenAI__Model` | `gpt-4o-mini` | Optional; default text chat model |
| `OpenAI__VisionModel` | `gpt-4o-mini` | Optional; default vision model |
| `OpenAI__BaseUrl` | `https://api.openai.com/v1` | Optional; defaults to OpenAI API v1 |
| `OpenAI__TimeoutSeconds` | `30` | Optional; HTTP timeout in seconds |

Keep `Telegram__BotToken` empty/unset (Telegram is out of scope; populating it starts the Telegram background workers).

## 4. Migrations (manual)

Render Free has no pre-deploy command and `Nido.Api` skips `MigrateAsync()` in `Production`, so run the migrator yourself against Neon whenever the schema changes (first deploy included). The `runtime` image bundles it at `/app/migrator/Nido.Migrator.dll`:

```bash
docker build --target runtime -t nido-api .
docker run --rm \
  -e ConnectionStrings__DefaultConnection='Host=<neon-host>;Port=5432;Database=<db>;Username=<user>;Password=<password>;SSL Mode=Require' \
  --entrypoint dotnet nido-api /app/migrator/Nido.Migrator.dll
```

Run it before (or right after) deploying a commit that contains new migrations.

## 5. Free-tier limits and behavior

**Render Free web service**

- Spins down after 15 minutes without inbound traffic; the first request afterwards takes about 1 minute to wake it (it may return a transient `502`/timeout; retry).
- 750 instance hours per month (enough for one always-on-when-awake service).
- Can be restarted at any time; the filesystem is ephemeral (images live in Neon Object Storage, never on disk).
- `AlertaDiariaWorker` is scheduled in-process for `11:00 UTC` and does not fire while the instance is asleep.
- In `Production`, `Microsoft.EntityFrameworkCore` logs (including the per-query SQL from `Microsoft.EntityFrameworkCore.Database.Command`) are emitted only at `Warning` or above (`appsettings.Production.json`). To see SQL temporarily, set `Logging__LogLevel__Microsoft.EntityFrameworkCore=Information` in Render -> Environment (remove it afterwards).

**Neon Free**

- 1 GB Postgres storage; 100 CU-hours per project per month; compute scales to zero after 5 minutes idle.
- Object Storage: 5 GB.
- 5 GB/month of public network transfer, shared by Postgres and Object Storage within the project. When a limit is exhausted the project is suspended until the next month; it is never billed.

**Other**

- OpenAI usage is billed by OpenAI separately; leave those features off (no key) to keep the deployment at zero cost.

## 6. Custom domain (optional)

- With a custom domain: in Render **Settings -> Custom Domains** add `api.nidoapp.online`, then in Cloudflare DNS create a `CNAME` record named `api` pointing to the Render service host (`<service>.onrender.com`) with **Proxy status: DNS only**.
- Without it, use the `https://<service>.onrender.com` URL.

In both cases, set the Vercel frontend's API base URL to the chosen API URL and verify:

```bash
curl -i https://<api-host>/health
```

Expected: `HTTP/2 200` with `{"status":"healthy"}` (the first call after idle can take about a minute).

## 7. Upgrade path

No migration is needed to leave the free tier: switch the Render service to a paid instance type (no spin-down) and the Neon project to the Launch plan. Connection strings, bucket and environment variables stay the same.
