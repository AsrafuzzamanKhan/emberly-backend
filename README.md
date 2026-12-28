# Emberly backend (API)

ASP.NET Core (.NET 10) minimal APIs · EF Core · PostgreSQL · ASP.NET Core Identity · Stripe · Australia Post · SignalR.
The storefront in `../frontend` talks to this API only over HTTP.

```
src/Store.Api/        the API (store name and rules: appsettings.json)
tests/Store.Api.Tests xUnit unit tests + API tests against a real PostgreSQL (Testcontainers)
seed/                 starter catalogue generator
docker-compose.yml    PostgreSQL + API for local development
```

## Run it

Needs the .NET 10 SDK and Docker Desktop.

```bash
cp .env.example .env          # fill in what you have; blanks are fine at first
docker compose up --build     # PostgreSQL + API on http://localhost:8080/healthz
```

Or run only the database in Docker and the API with `dotnet run` while coding:

```bash
docker compose up db
cd src/Store.Api
export ConnectionStrings__Store="Host=localhost;Port=5432;Database=store;Username=store;Password=<POSTGRES_PASSWORD from .env>"
dotnet run
```

In Development the API loads the starter catalogue into an empty database. The first SuperAdmin comes from `SEED_ADMIN_EMAIL` / `SEED_ADMIN_PASSWORD` (15+ characters); at first sign-in you scan a code into an authenticator app.

**Stripe locally:** install the Stripe CLI, run `stripe listen --forward-to localhost:8080/api/webhooks/stripe` and put the `whsec_…` it prints into `STRIPE_WEBHOOK_SECRET`. Test card 4242 4242 4242 4242. Without Stripe keys, checkout answers "Payments are temporarily unavailable".

## Commands

```bash
dotnet test Store.slnx                 # needs Docker running (Testcontainers)
dotnet tool restore                    # installs the pinned dotnet-ef
dotnet ef migrations add <Name> --project src/Store.Api --output-dir Data/Migrations
node seed/generate-seed.mjs            # regenerate src/Store.Api/Data/Seed/seed.json
```

## Settings

`.env` feeds `docker-compose.yml`. Outside Docker, use `src/Store.Api/appsettings.json` or environment variables; in Azure, put secrets in Key Vault using `--` for nesting (e.g. `Stripe--SecretKey`).

| Setting | Required | What it is | Where to get it |
|---|---|---|---|
| `ConnectionStrings__Store` | Yes | PostgreSQL connection | Azure Database for PostgreSQL (Australia East) |
| `Store__SiteUrl` | Yes | Public site address, used in emails and Stripe redirects | Your domain |
| `Store__AllowedOrigins__0` | Yes | Origin allowed to POST (CSRF check) | Same as SiteUrl |
| `Store__GstRegistered` | Yes | `false` until you register for GST ($75k turnover) | Your accountant |
| `Stripe__SecretKey` | For payments | `sk_test_…` / `sk_live_…` | Stripe Dashboard → Developers → API keys |
| `Stripe__PublishableKey` | For payments | `pk_test_…` / `pk_live_…`, sent to the browser for the card form | Stripe Dashboard → Developers → API keys |
| `Stripe__WebhookSecret` | For payments | `whsec_…` | Stripe Dashboard → Webhooks → endpoint `https://YOUR_DOMAIN/api/webhooks/stripe`, events: `checkout.session.completed`, `checkout.session.expired`, `checkout.session.async_payment_succeeded`, `checkout.session.async_payment_failed`, `charge.refunded` |
| `Shipping__AusPostApiKey` | Optional | Live postage prices (falls back to flat rates) | developers.auspost.com.au → PAC API key |
| `Shipping__FromPostcode` | Yes | Where you ship from | e.g. 5000 |
| `Shipping__FreeShippingThresholdCents` | Yes | Free Parcel Post threshold | 9900 = $99 |
| `Authentication__Google__ClientId` / `ClientSecret` | Optional | Google sign-in | Google Cloud Console → OAuth client (Web). Redirect URI `https://YOUR_DOMAIN/api/auth/signin-google` |
| `Auth__RequireStaffMfa` | – | Staff need an authenticator app to sign in. `false` allows password-only admin sign-in: demos only, set back to `true` before launch | – |
| `Email__ResendApiKey` | For emails | Order, shipping, refund, password emails (blank = logged only) | resend.com, verify your domain |
| `Email__From`, `Email__OwnerEmail` | Yes | Sender; where low-stock alerts go | – |
| `Cloudinary__CloudName` / `ApiKey` / `ApiSecret` | For photo upload | Signed uploads from admin | cloudinary.com |
| `Dropshipzone__Email` / `Password` | Optional | Supplier API | Dropshipzone account manager |
| `DataProtection__UseDatabase` + `DataProtection__CertificateBase64` / `DataProtection__CertificatePassword` | Hosts without a disk | Keeps encryption keys in PostgreSQL, encrypted with your certificate | See "Deploying for free" |
| `KeyVault__Uri` | Azure | Loads all secrets from Key Vault via managed identity | Azure Key Vault |
| `DataProtection__BlobUri` + `DataProtection__KeyVaultKeyId` | Azure | Where encryption keys live | Blob container + Key Vault key |
| `APPLICATIONINSIGHTS_CONNECTION_STRING` | Azure | Errors and slow-request monitoring | Application Insights |
| `Seed__AdminEmail` / `Seed__AdminPassword` | First run | Creates the owner account once | You choose |
| `Seed__Catalogue` | Dev only | Loads the starter catalogue into an empty database | Keep `false` in production |
| `Database__MigrateOnStartup` | – | `true` locally; `false` in production (run migrations with an EF bundle when deploying) | – |

## Deploying for free (Render + Supabase)

For demos and testing. The API sleeps after 15 idle minutes and takes about a minute to wake.

1. **Key certificate:** run this outside the project folder and choose an export password when asked:
   ```bash
   openssl req -x509 -newkey rsa:2048 -nodes -days 3650 -subj "/CN=store-keys" -keyout key.pem -out cert.pem
   openssl pkcs12 -export -inkey key.pem -in cert.pem -out store-keys.pfx -keypbe AES-256-CBC -certpbe AES-256-CBC -macalg sha256
   base64 < store-keys.pfx | tr -d '\n' | pbcopy   # now on your clipboard
   ```
   Keep `store-keys.pfx` and its password safe. **If they are lost, encrypted phone numbers and addresses can't be read again.**
2. **Database:** on supabase.com create one project in Singapore and save the database password.
   - In the project's API settings, **turn off the Data API**. This app doesn't use it, and it could expose customer and order tables to anyone with the project's public key.
   - Click Connect, choose **Session pooler** (port 5432, not the transaction pooler on 6543) and rewrite the details as one line:
     `Host=<pooler host>;Port=5432;Database=postgres;Username=postgres.<project-ref>;Password=<password>;SSL Mode=Require`
3. **GitHub:** commit and push this `backend` repository (`render.yaml` must be in it).
4. **API:** on render.com choose New > Blueprint, pick the repository and fill in the values it asks for:

   | Value | What to enter |
   |---|---|
   | `ConnectionStrings__Store` | The line from step 2 |
   | `DataProtection__CertificateBase64` / `CertificatePassword` | From step 1 |
   | `Store__SiteUrl` and `Store__AllowedOrigins__0` | The frontend's address, no trailing slash (`http://localhost:3000` until it is online) |
   | `Seed__AdminEmail` / `Seed__AdminPassword` | Your admin login, 15+ character password |

   Add Stripe, Resend and other settings from the table above under Environment. `render.yaml` loads the sample products into an empty database; set `Seed__Catalogue` to `false` before launch.
5. **Check:** `https://<service>.onrender.com/healthz` answers `Healthy`.
6. **Frontend:** set `API_URL` to the Render address and rebuild.

Supabase pauses a free project after about a week of low activity. Your data is kept; resume it from the Supabase dashboard.

## Deploying (Azure Container App `store-api`)

Port 8080, health probe `/healthz`, env `KeyVault__Uri`, `DataProtection__*`, `ASPNETCORE_ENVIRONMENT=Production`. Give it a managed identity with Key Vault "Secrets User" and Storage "Blob Data Contributor". The Stripe webhook must reach the API: expose it publicly, or point Stripe at the site URL (the frontend proxies `/api/*`).

**Back up the Data Protection keys (Blob + Key Vault). If they are lost, encrypted phone numbers and addresses can't be read again.**

## Security built in

Passwords hashed by ASP.NET Identity (15-character minimum, breached-password check, lockout 5 tries / 5 minutes, email confirmation) · authenticator-app 2FA required for Staff and SuperAdmin · named policies on every admin endpoint, deny by default · customers only see their own orders (others get 404) · HttpOnly, Secure, SameSite cookies + origin check against CSRF · rate limits on sign-in, register, checkout · prices re-read from the database at checkout · stock reserved with optimistic concurrency (PostgreSQL `xmin`) · webhook signature check + duplicate event skip · phone and address encrypted at field level · audit log of every admin change (EF Core interceptor) · emails redacted in logs · data export and account deletion with order anonymisation.

## Order rules

- Cart and checkout endpoints return 401 without a session; the admin login refuses customer accounts (403, no session).
- An order becomes Paid when Stripe confirms, by webhook or when the confirmation page checks with Stripe (so it works locally without `stripe listen`).
- Paid orders wait for approval. **Approve** moves them to packing and emails the customer. **Reject** refunds in full through Stripe, restocks and emails the reason. Orders are never hard-deleted; rejected ones stay as Cancelled.
- Stock is taken when payment starts and returned if the Stripe session expires (webhook plus a one-minute backstop job).

## Known limits

- **Dropshipzone**: the connector is written from their public integration notes; check endpoint paths and field names against the docs from your account manager. Until then, use CSV import (Admin → Suppliers → Import CSV).
- Starter products are samples, and their photos are Unsplash placeholders. Replace them before launch.
