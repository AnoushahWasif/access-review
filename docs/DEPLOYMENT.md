# Deployment

How to run access-review somewhere other than a laptop. Nothing here is deployed yet. The AWS options below cost money, so they wait for an explicit go-ahead on a personal account with a budget alarm.

## What the local stack already does

`docker compose up` (see [TESTING.md](TESTING.md#layers) for the steps) runs:

- postgres, with the migrator and app roles created from `.env` on first start
- `migrate`, once, with only the migrator's connection string
- `web` on `https://localhost:8443`, read-only, no capabilities, non-root
- `worker`, the same
- `mailpit`, which catches the emails the worker sends

A real deployment needs the first four pieces, a mail server if you want reminders, plus the things below.

## What a real deployment adds

| Need | Local stack | Production |
|------|-------------|------------|
| Certificate | Self-signed from `scripts/dev-cert.sh` | A real one for the host name. Kestrel serves it directly, mounted as PEM files (`Kestrel__Certificates__Default__Path` and `KeyPath`), renewed before expiry. A proxy or load balancer that ends TLS in front works too, once it's listed in `App__TrustedProxies` |
| `App__TrustedProxies__0`, `__1`, ... | Unset: Kestrel faces the browser | Only when a proxy ends TLS in front of the app: each proxy's address or CIDR network, such as `10.0.0.0/24`. Only requests from these may set the client address and scheme through `X-Forwarded-For` and `X-Forwarded-Proto`, which HSTS and the sign-in rate limit depend on ([#12](https://github.com/AnoushahWasif/access-review/issues/12)). Loopback isn't trusted unless listed. A `/0` network or anything that isn't an address stops startup. List the proxy's private address, not a range that also holds clients |
| `App__PublicUrl` | `https://localhost:8443/` | The public `https://` address. Every invitation link is built from it, never from the request's Host header |
| `App__TimeZone` | `America/New_York` | The organisation's IANA time zone, the same on web and worker. Due dates, leavers' end dates and "overdue" are dates there. Unset means UTC; anything that isn't an IANA id stops both at startup |
| Second-factor key | `.certs/second-factor.key` from `scripts/dev-cert.sh` | 32 random bytes in base64 (`openssl rand -base64 32`), mounted read-only for the web container only, named by `App__SecondFactorKeyPath`. It seals every TOTP key, so it isn't stored with the database or its backups. Back it up separately: without it, no stored TOTP key can be read, so every user with TOTP, every Admin included, is locked out until reset. Startup stops if it's missing or malformed |
| Replacing the second-factor key | `reseal-second-factor` | 1. Back up the old key and make a new one. 2. Point `App__SecondFactorKeyPath` at the new file and `App__OldSecondFactorKeyPaths__0` at the old one, mount both, and restart the web app. Everyone can still sign in. 3. Run `docker compose run --rm web reseal-second-factor`. It moves every stored authenticator key to the new key and exits 1, naming the users, if any can't be read. 4. When it says no key needs an old key, remove the old setting and file and restart. Keep the old key as long as you keep database backups from before the change, or a restored backup can't be read. If someone may have both the old key and a copy of the database, this isn't enough: they can read the authenticator keys themselves, so reset those users too |
| Lost authenticator | `reset-totp` | An Admin resets another user on the Users page (Reset authenticator, or `POST /api/v1/users/{id}/totp-reset`) and passes on the link. If no Admin can sign in, for example after losing the key file, put a new key file in place and run `docker compose run --rm web reset-totp --email admin@company`, then have that Admin reset everyone else. Each link is single-use, valid for 24 hours, and needs the account's password |
| Database passwords | `.env` | A secret store, for example SSM Parameter Store SecureString, read into the environment at start. Never in the image or the repository |
| Migrations | `migrate` on every `up` | `migrate` once per release, before the new web and worker start. The app role can't change the schema, so a missed migration fails loudly instead of half-applying. If another migrate run holds the lock, it waits up to 2 minutes (`Migrate__LockWaitSeconds`) and then exits 1 with "Another migration is running", so a stuck run fails the deploy instead of hanging it |
| First admin | `bootstrap-admin` | The same, once: `docker compose run --rm web bootstrap-admin --email you@company`. The link is single-use and valid for 24 hours. Admins must set up an authenticator app |
| GitHub App | Not configured | `GitHub__AppId` and a private key file mounted read-only for the worker (`GitHub__PrivateKeyPath`), readable only by the container's user |
| `App__RequireApproval` | Unset: one Admin is enough | `true` makes sensitive Admin actions wait for a second Admin (REQUIREMENTS A1). First invite a second Admin and check they can sign in, because with only one the actions are refused. Then revoke any pending Admin or Auditor invitation you don't recognise: links made before the change still work. If you're ever down to one Admin, turn it off, add another, and turn it back on. An Admin can't change it in the app |
| `App__AnchorDirectory` | `/anchors`, a volume on the same machine | A folder where the worker saves the audit log's latest hash each day. Set it on both: the worker needs to write, the web app only to read, so mount it read-only there. Use storage that whoever runs the database can't change, or copy each new file to write-once storage such as an S3 bucket with Object Lock (that bucket costs money, and nothing here creates it). Both stop at startup if the folder is missing. After restoring the database from a backup, the check reports the hashes saved since that backup: note the restore, and move those files aside rather than deleting them |
| Company sign-in | Off | On the web app: `Sso__Authority` (the provider's https address; for Entra ID, `https://login.microsoftonline.com/{tenant id}/v2.0`, not `common`), `Sso__ClientId`, `Sso__ClientSecretPath` (a file mounted for the web app only) and `Sso__Name` for the button. Register the app at the provider as a web app with the redirect address `{App__PublicUrl}/signin-oidc`. The web app needs outgoing https to the provider. People then link their account on their account page, and new Members and Auditors can join with it from their invitation. Keep at least one Admin who doesn't link, with a long password and an authenticator app, for when the provider is down. If nobody can get in, take the `Sso` settings away and restart: every password works again. Anyone who joined without one needs a set-up link from the Users page |
| Reminder emails | Mailpit catches them, at `http://localhost:8025`. Nothing is delivered | On the worker: `Mail__Host`, `Mail__From`, and `App__PublicUrl`, the same as the web app's. `Mail__Port` is 587 unless set. If the server needs a login, `Mail__Username` and `Mail__PasswordPath`, a file mounted for the worker only. The server must offer STARTTLS; port 465 isn't supported. Leave out `Mail__AllowPlaintext` and the Mailpit service. Set up SPF, DKIM and DMARC for the sending domain, or reminders may land in spam. With no `Mail__Host`, no email is sent. A reminder that fails is tried again for a day, and each failure is in the worker's log |
| Key file permissions | `.certs/` files are 644 on purpose: the container's user reads them through the "other" bits | Each key file (second-factor, TLS, GitHub App, mail password) at mode 600, owned by the user the container runs as. At startup the web app and worker log a warning naming the setting when a key file can be read by its group or by every user ([#69](https://github.com/AnoushahWasif/access-review/issues/69)). Links are followed, so Kubernetes-style mounts are judged by the real file. It's a warning, not a stop: on the local stack it's expected |
| Backups | None | Daily, kept 30 days, restored at least once to prove they work. The audit chain must still verify after a restore (`GET /api/v1/audit-events/verify`) |
| Logs | `docker compose logs` | Shipped off the host. The app logs no secrets (SR15), but logs still contain email addresses |
| Health | `/health/live` | The same, for the load balancer or a monitor. It says the process is up, nothing about the database |

## Option A: one small EC2 instance running Compose

The same `compose.yaml`, on one Graviton instance, with Postgres in a container on the instance's disk.

- **Instance:** t4g.small (2 vCPU, 2 GiB), Amazon Linux 2023 with Docker. The base images are multi-arch, so the images build natively for arm64 on the instance (`docker compose build`) or in CI with `docker buildx --platform linux/arm64`.
- **Disk:** 20 GB gp3, encrypted, with daily snapshots through Data Lifecycle Manager.
- **Network:**
  - The security group allows 443 from the internet and nothing else.
  - No SSH port: administration goes through SSM Session Manager.
  - IMDSv2 is required.
  - Port 443 is mapped to the container's 8443 in a Compose override.
- **Backups:** `pg_dump` nightly to an S3 bucket with versioning and a 30-day lifecycle rule, on top of the disk snapshots.

| Item | List price (us-east-1, on-demand) | Per month |
|------|------------------------------------|-----------|
| t4g.small | $0.0168 per hour | about $12.26 |
| 20 GB gp3 | $0.08 per GB-month | $1.60 |
| Public IPv4 address | $0.005 per hour | about $3.65 |
| **Total** | | **about $17.50**, plus snapshots, S3 and data transfer (small at this size) |

**Good for:** a demo or one small team. **Cost:** the database shares a machine with the app, an instance failure means restoring from backups, and patching the OS and Postgres is our job.

## Option B: EC2 for the app, RDS for PostgreSQL

The same instance runs `migrate`, `web` and `worker`. Postgres moves to RDS.

- **Database:** RDS for PostgreSQL 18, db.t4g.micro, Single-AZ, 20 GB, encrypted, with automated backups and point-in-time restore (7 days or more).
- **Roles:** the RDS master user runs the statements in `deploy/postgres/init-roles.sh` once, then is kept for emergencies only. The app and migrator roles get their own passwords from the secret store.
- **Network:** RDS sits in private subnets. Its security group accepts 5432 only from the instance's security group, and it requires TLS from the app (`SSL Mode=VerifyFull` with the RDS CA bundle).

| Item | List price (us-east-1, on-demand) | Per month |
|------|------------------------------------|-----------|
| Instance, 20 GB disk and public IPv4, as in option A | as above | about $17.50 |
| db.t4g.micro, Single-AZ | about $0.016 per hour | about $11.68 |
| 20 GB RDS storage | about $0.115 per GB-month (not confirmed, check the RDS page) | about $2.30 |
| **Total** | | **about $31.50**, plus backup storage beyond the free allowance |

**Good for:** keeping real review data. Backups, restores and minor-version patching are managed. **Cost:** about twice option A, and one more service to set up.

## Not chosen for now

- **ECS on Fargate or App Runner:** no servers to patch, but each needs a load balancer or its own pricing model on top. That only pays for itself with more than one instance, which this app doesn't need.
- **Multi-AZ RDS:** doubles the database cost. Worth it only when a few hours of downtime during a restore isn't acceptable.

## Before anything is created

1. A personal AWS account (not a work one), with an AWS Budgets alarm at a low monthly amount and alerts by email.
2. Her approval of the option and the monthly figure above.
3. Free-tier eligibility checked for that account, since it changes these totals.
4. Infrastructure written down (Terraform or CloudFormation) before it's created, so it can be reviewed and torn down in one step.

## Sources

Prices checked on 10 Dec 2026. AWS changes them, so check the AWS Pricing Calculator before deciding.

- [EC2 on-demand pricing](https://aws.amazon.com/ec2/pricing/on-demand/). The t4g.small rate is from [Economize](https://www.economize.cloud/resources/aws/pricing/ec2/t4g.small/) and [Holori](https://calculator.holori.com/aws/ec2/t4g.small/us-east-1)
- [EBS volume types](https://aws.amazon.com/ebs/volume-types), for the gp3 rate
- [Public IPv4 address charge](https://aws.amazon.com/blogs/aws/new-aws-public-ipv4-address-charge-public-ip-insights)
- [RDS for PostgreSQL pricing](https://aws.amazon.com/rds/postgresql/pricing). The db.t4g.micro rate is from [Sparecores](https://sparecores.com/database/aws/db.t4g.micro) and [Bytebase](https://www.bytebase.com/dbcost/rds/instance/db.t4g.micro/). The storage rate wasn't confirmed from a source.
