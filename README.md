# YOUR_DOMAIN

Docker services on a VPS, with nginx as the only process on ports 80 and 443. Cloudflare proxies the domain, Let's Encrypt proves ownership through the Cloudflare DNS API, and the host firewall, fail2ban, and SSH settings sit in front of the containers.

The stacks live in [`selfhost/`](selfhost/README.md). The current step is the deploy login. Networking, management, and the other containers, and their DNS names, come after that login works.

> **Moving to Kubernetes.** The services are being moved from Docker Compose to k3s, deployed by GitOps. The next section covers that setup. Everything after it, from [Services](#services) on, is the Compose setup, which keeps running until each stack has moved.

## Kubernetes (k3s) and GitOps

```mermaid
flowchart LR
  dev[git push] --> gha[GitHub Actions]
  gha -- build --> ghcr[(GHCR images)]
  gha -- "commit new tag" --> repo[(this repo)]
  subgraph server[VPS]
    flux[Flux] -- "polls every 1m" --> repo
    flux --> apps[Deployments]
    cfd[cloudflared] --> traefik[Traefik] --> apps
  end
  apps -- pull --> ghcr
  user[Browser] --> cf[Cloudflare edge, TLS] -- tunnel --> cfd
```

### What each piece does

| Piece | Choice | Why |
| --- | --- | --- |
| Kubernetes | **k3s**, one node | A single binary that runs in about 500 MB of RAM. Traefik, local-path storage and NetworkPolicy come with it. Rancher Desktop also runs k3s, so manifests behave the same on your PC. |
| Host setup | **Ansible** (`infra/ansible`) | Server setup means packages, sysctl, UFW, fail2ban and the k3s install, done over SSH and safe to run again. Ansible is built for that. It replaces `bootstrap-vps.sh` and reuses the files in `selfhost/security/`. |
| Cloudflare | **OpenTofu** (`infra/tofu/cloudflare`) | The tunnel, DNS records and Access apps are API objects with state, which suits Terraform-style tools. OpenTofu is the open-source fork, and it can encrypt its state, which holds the tunnel secret. The state file lives in a private R2 bucket. |
| HTTPS and DNS | **Cloudflare Tunnel** | `cloudflared` runs in the cluster and connects out to Cloudflare. Cloudflare handles TLS at the edge. After cutover, the apex and `*` point at the tunnel, so a new Ingress host works without a DNS change. There is no origin certificate, no certbot cron, and ports 80/443 can close. cert-manager with DNS-01 would add certificates and renewals for no gain, because Cloudflare proxies everything anyway. |
| Deploys | **Flux** (GitOps) | The cluster pulls from git, so GitHub holds no kubeconfig, and the API port stays closed. Flux is lighter than Argo CD, which matters on a 4 GB VPS, and it decrypts SOPS secrets itself. |
| Secrets | **SOPS + age** | Each app's `secret.enc.yaml` is encrypted in git. Only the cluster has the private key, as the Kubernetes Secret `flux-system/sops-age`. CI fails if a plaintext `Secret` is committed. |
| Registry | **GHCR** | Pushes use the workflow's built-in `GITHUB_TOKEN`, so no registry password is stored. |

### Layout

```text
apps/<name>/                 source + Dockerfile of images built in this repo (apps/hello-func = template)
k8s/clusters/prod/           what Flux applies: infrastructure.yaml + apps/<name>.yaml per app
k8s/infrastructure/          cloudflared, the local-retain StorageClass
k8s/apps/<name>/             one folder per app: namespace, workloads, ingress, secret.enc.yaml
k8s/components/app-namespace NetworkPolicy + PVC safety, included by every app
k8s/templates/service/       what scripts/new-service.ps1 copies
infra/tofu/cloudflare/       tunnel, DNS, Access
infra/ansible/               base hardening, k3s, Flux bootstrap
scripts/                     new-service.ps1, validate-k8s.sh, migrate-volume.sh, ...
templates/github/            workflow to copy into other repos that publish images here
```

### Pipeline

| Event | Workflow | Result |
| --- | --- | --- |
| PR or push | `ci.yml` | Renders every kustomization, checks it with kubeconform, blocks plaintext Secrets, and validates OpenTofu and Ansible. |
| Push to `main` touching `apps/<name>/` | `build-deploy.yml` | Builds `ghcr.io/<owner>/<name>:sha-<commit>`, sets `newTag` in `k8s/apps/<name>/kustomization.yaml`, and commits. Flux rolls the app out within about a minute. |
| `repository_dispatch` `image-published` | `build-deploy.yml` | Another repo pushed an image. The tag is set and Flux deploys it. |
| Push to `main` touching `k8s/` | (Flux) | Flux applies it. No workflow is involved. |
| Push touching `infra/tofu/`, or a manual run | `infra.yml` | OpenTofu plans and applies. A manual run with **host** ticked also runs Ansible. |

Rollback: revert the tag commit, or set `newTag` back by hand. Flux applies it.

Check what Flux is doing from your PC (see [kubectl access](#kubectl-access)):

```powershell
flux get kustomizations
```

### Bootstrap (one time)

The server is the same VPS and deploy user as the Compose setup. k3s runs next to Docker during the migration. It does not use ports 80/443 (servicelb is off and Traefik is ClusterIP), so the live nginx is not affected.

**1. Tools on your PC.** `kubectl` and `helm` already come with Rancher Desktop. Install the rest:

```powershell
winget install --id FiloSottile.age -e
```

```powershell
winget install --id Mozilla.SOPS -e
```

```powershell
winget install --id FluxCD.Flux -e
```

**2. age key.** Generate it on your PC. The private key never goes into git, chat, or a ticket:

```powershell
New-Item -ItemType Directory -Force "$env:APPDATA\sops\age" | Out-Null; age-keygen -o "$env:APPDATA\sops\age\keys.txt"
```

- Put the printed `Public key: age1...` into `.sops.yaml` in place of `AGE_PUBLIC_KEY_REPLACE_ME`, then commit it. It is safe to share.
- Copy the whole contents of `keys.txt` into the GitHub secret **`SOPS_AGE_KEY`** (Settings → Secrets and variables → Actions), and into your password manager. If you lose it, every `secret.enc.yaml` has to be re-created.
- sops on Windows finds the key at `%APPDATA%\sops\age\keys.txt`.

**3. Cloudflare and GitHub secrets for OpenTofu.**

1. **R2 → Create bucket** `selfhost-tofu-state`. If you use a different name, set the repository variable `TOFU_STATE_BUCKET`. Then **R2 → Manage API tokens → Create**, with Object Read & Write on that bucket only. Save the key pair as `R2_ACCESS_KEY_ID` and `R2_SECRET_ACCESS_KEY`.
2. **My Profile → API Tokens → Create Custom Token** with *Account · Cloudflare Tunnel · Edit*, *Zone · DNS · Edit* (your zone), and, if you will manage Access here, *Account · Access: Apps and Policies · Edit*. Save it as `CLOUDFLARE_INFRA_API_TOKEN`. Or skip the new token and edit the existing `CLOUDFLARE_API_TOKEN` instead: add those permissions plus an *Account Resources* entry for your account. The workflow uses `CLOUDFLARE_API_TOKEN` whenever `CLOUDFLARE_INFRA_API_TOKEN` is not set.
3. Save `CLOUDFLARE_ACCOUNT_ID` and `CLOUDFLARE_ZONE_ID`, both from the domain's overview page.
4. Save `TOFU_STATE_PASSPHRASE`, a random string of 32+ characters (`openssl rand -hex 32`), and keep a copy in your password manager.
5. Optional: save `ACCESS_EMAILS` as a JSON list, `["you@example.com"]`.

`SSH_HOST`, `SSH_USER`, `SSH_PRIVATE_KEY` and `DOMAIN` are reused from the Compose setup.

**4. Run Actions → Infra → Run workflow** with **Cloudflare** and **host** ticked. OpenTofu creates the tunnel and the `hello` CNAME. Ansible installs k3s and Flux, then stores the age key, the tunnel token and `DOMAIN` in the cluster. Flux starts applying `k8s/clusters/prod`. To gate every apply on your approval, add required reviewers to the `production` environment (Settings → Environments).

**5. First deploy.** Push any change under `apps/hello-func/`, or run **Build and deploy** by hand. The first image push creates a private GHCR package. Either make it public (Package settings → Change visibility) or add a `ghcr-pull` secret ([Private images](#private-images)). Then check:

```powershell
curl.exe https://hello.YOUR_DOMAIN/api/hello
```

The response shows `version: sha-...`, the commit that was deployed.

### Secrets

Each app keeps its Kubernetes Secrets in `k8s/apps/<app>/secret.enc.yaml`, encrypted with SOPS. `secret.example.yaml` next to it shows the keys and is never applied.

To create or edit a secret on your PC:

```powershell
Copy-Item k8s\apps\ghost\secret.example.yaml k8s\apps\ghost\secret.enc.yaml
```

```powershell
sops k8s\apps\ghost\secret.enc.yaml
```

When you save, sops encrypts the file (`sops --encrypt --in-place <file>` does the same for a file already filled in). Commit it, and Flux decrypts it in the cluster. `scripts/check-secrets.sh` runs in CI and fails on anything unencrypted.

**Import from the existing GitHub secrets.** The passwords the Compose stack uses are already GitHub secrets, and the data volumes only accept those values. **Actions → Import secrets to SOPS** builds every app's `secret.enc.yaml` from them, encrypts each file with the public key, and opens a PR. It skips any app whose secrets are not all set. Turn on *Settings → Actions → General → Allow GitHub Actions to create pull requests* first.

### Adding a service

```powershell
.\scripts\new-service.ps1 -Name my-api -Port 8080 -HealthPath /healthz
```

The script creates `k8s/apps/my-api/` (Deployment, Service, Ingress at `my-api.<domain>`, NetworkPolicy), adds `k8s/clusters/prod/apps/my-api.yaml`, and turns it on. With `-Scaffold` it also copies `apps/hello-func` as starting source, which CI then builds on every push. Commit, push, and the app is live once its image exists. Before cutover, also add the host label to `k8s_hosts` in `infra/tofu/cloudflare/selfhost.auto.tfvars`. After cutover, no DNS change is needed. Admin UIs go in `access_protected_hosts`.

### Adding a .NET Azure Functions app

`apps/hello-func` is a working .NET 8 isolated Functions app in a container. It is the pattern for the Merchant Suite and ABA bank-file functions. The Functions host runs outside Azure as an ordinary container:

- **Image.** Copy `apps/hello-func/Dockerfile`. It builds with `sdk:8.0` and runs on `azure-functions/dotnet-isolated:4-dotnet-isolated8.0`, listening on port 80. For a project inside a solution, pass `--build-arg PROJECT=src/X/X.csproj`, with the solution folder as the build context.
- **Health.** Add an anonymous `GET /api/health` function, like `Functions.Health`. The probes call it.
- **Key Vault.** Outside Azure there is no managed identity. `DefaultAzureCredential` falls back to `EnvironmentCredential`, so put a service principal's `AZURE_TENANT_ID`, `AZURE_CLIENT_ID` and `AZURE_CLIENT_SECRET` in the app's `secret.enc.yaml` and load them with `envFrom`. Grant that principal *get/list* on the vault. No code change is needed.
- **Dataverse.** The ClientSecret connection string goes in the same secret, under the setting name the app already reads. Double underscores map to nested config keys: `Dataverse__ConnectionString`.
- **Timer, queue and blob triggers** need `AzureWebJobsStorage`. Use a real storage account connection string, as a secret. HTTP-only apps can leave it out.
- **Function keys.** Outside Azure the host keeps keys on local disk, and they change when the pod restarts. For endpoints that must not be public, prefer `AuthorizationLevel.Anonymous` plus Cloudflare Access (service tokens for machine callers), or check a shared secret header in code. Webhook callbacks from Merchant Suite usually need a public host, and the code should verify their signature.
- **Two ways to build.** Keep the source in its own repo (Fundraising) and copy `templates/github/publish-to-selfhost.yml` there. Or vendor the source under `apps/<name>/` and let `build-deploy.yml` build it.

```powershell
.\scripts\new-service.ps1 -Name merchant-suite -Kind function -Image ghcr.io/nghianguyen170192/merchant-suite
```

### Images built in another repository

That repo pushes its image, then sends this repo a `repository_dispatch`. The bump job checks the values, sets the tag, and commits:

```text
POST /repos/NghiaNguyen170192/my-linux-server/dispatches
{"event_type":"image-published","client_payload":{"app":"beoni","image":"beoni-oms-backend","tag":"sha-abc123"}}
```

`templates/github/publish-to-selfhost.yml` is a ready-made workflow for this. The calling repo needs a fine-grained PAT limited to this repo with *Contents: read and write*. For beoni, add the dispatch step to the beoni-oms publish workflow, sending one dispatch per image, and set your Docker Hub user in `k8s/apps/beoni/kustomization.yaml`.

### Private images

For private GHCR packages, add this to the app's `secret.enc.yaml`. The template Deployment already references it:

```powershell
kubectl create secret docker-registry ghcr-pull --docker-server=ghcr.io --docker-username=<github-user> --docker-password=<PAT with read:packages> --dry-run=client -o yaml
```

### Migrating a Compose stack

Move one stack at a time, so the 4 GB VPS never runs both copies of a service.

1. Have the app's `secret.enc.yaml` in `main`, from the import workflow or written by hand.
2. Stop the Compose stack on the server. Example: `docker compose --env-file .env -f n8n/docker-compose.yml down`. Volumes are kept.
3. Uncomment the app in `k8s/clusters/prod/apps/kustomization.yaml`. Also add its hosts to `k8s_hosts` and merge. A CNAME cannot coexist with another record of the same name, so the Infra workflow deletes the old `A`/`CNAME` records for exactly those names just before it creates the tunnel CNAMEs (`scripts/cf-free-hostnames.py`; on a PR it only lists them).
4. Once its PVCs exist, pause Flux and stop the pods: `flux suspend kustomization n8n`, then `kubectl -n n8n scale deploy,sts --all --replicas=0`.
5. Copy the data on the server: `sudo bash scripts/migrate-volume.sh n8n_n8n-data n8n n8n-data`. The mapping is below.
6. `flux resume kustomization n8n`, then check the site.

The copy keeps the Docker volume's owner. A local-path volume ignores `fsGroup`, so if the app logs `Permission denied`, chown the volume directory to the user the container runs as (Jupyter: `1000:100`).

| Compose volume / path | Namespace / PVC |
| --- | --- |
| `data_postgres-db-volume` | `data` / `data-postgres-0` |
| `data_redis-data` | `data` / `data-redis-0` |
| `data_pgadmin-data` | `data` / `pgadmin-data` |
| `management_redisinsight-data` | `data` / `redisinsight-data` |
| `ghost_ghost-db` | `ghost` / `data-ghost-db-0` |
| `ghost_ghost-content` | `ghost` / `ghost-content` |
| `n8n_n8n-data` | `n8n` / `n8n-data` |
| `notebooks_jupyter-work`, `_jupyter-local`, `_jupyter-conda-envs` | `notebooks` / `jupyter-work`, `jupyter-local`, `jupyter-conda-envs` |
| `data_beoni-media` | `beoni` / `beoni-media` |
| `management_grafana-data`, `management_uptime-kuma-data` | `monitoring` / `grafana-data`, `uptime-kuma-data` |
| `management_prometheus-data` | `monitoring` / `data-prometheus-0` (or start fresh) |
| `management_homarr-data` | `homarr` / `homarr-data` |
| `/var/lib/selfhost/komga/config` | `komga` / `komga-config` (the library stays a host path) |

Move `data` first: beoni, keycloak and airflow depend on it. Postgres stays on 16, so copying the data directory works. `pg_dump` from [Operate](#13-operate) is the fallback.

Changes from Compose:

- **Not carried over:** Portainer and the Docker socket proxy (Docker-only), the nginx and certbot containers (replaced by the tunnel and Traefik), the nginx fail2ban jails, and Flower.
- **Airflow** uses the official Helm chart with LocalExecutor, which drops the Celery worker. DAGs come from `selfhost/data/dags` by git-sync. Check `k8s/apps/airflow/helmrelease.yaml` against `helm show values` for the chart version before you enable it.

### Cutover

Done on 2026-12-01. `cutover = true`: the apex and `*` point at the tunnel, every Compose container is stopped, UFW no longer allows 80/443 (`legacy_web_open: false`), and `deploy.yml` runs only by hand. Running on k3s: ghost (retired on 2026-12-02, see below), n8n, notebooks, monitoring (Grafana, Prometheus, Uptime Kuma), homarr, data (Postgres, Redis, pgAdmin, RedisInsight), beoni, hello-func. Keycloak, Airflow and Komga were not running under Compose and stay disabled until you want them.

On 2026-12-02 the apex moved from Ghost to a static Astro blog (`k8s/apps/blog`), built in the [astro-blog](https://github.com/NghiaNguyen170192/astro-blog) repository (`v2/`) and deployed here by `repository_dispatch`. `www` and `ghost` redirect to the apex. Ghost and its MySQL are scaled to 0 with their ingress removed; the namespace, secret and volumes are kept. To bring Ghost back, set `replicas: 1` in `k8s/apps/ghost/ghost.yaml` and `mysql.yaml` and re-enable `ingress.yaml` there (and remove the blog's apex ingress).

Rollback for one app: `flux suspend kustomization <app>`, scale it to 0, `docker start <containers>`, then `docker start nginx` and open 80/443 again (Infra with **legacy_web_open**), and put the old A records back. The Docker volumes and the SQL dumps in the server's home directory are untouched.

Still to do when you are happy with k3s:

1. Remove the stopped containers, then the Docker volumes, the certbot cron (`/etc/cron.d/selfhost-certbot`) and Docker itself.
2. Delete `.github/workflows/deploy.yml` and `selfhost/`, except `selfhost/security` and `selfhost/data/dags`, which the new setup reuses.
3. Delete the leftover CNAMEs `airflow`, `api`, `dashboard` and `minio` in Cloudflare (they point at the apex; the wildcard covers anything new).
4. Optional: move the Access apps you made by hand into `access_protected_hosts`. Delete the old ones in the dashboard first, or `tofu import` them.

### Object storage, backups and PrivateBin

- **RustFS** (`k8s/apps/storage`): S3-compatible storage. Console at `https://rustfs.<domain>`, S3 API at `https://s3.<domain>` (in-cluster `http://rustfs.storage.svc.cluster.local:9000`). Root keys are in `k8s/apps/storage/secret.enc.yaml`. Read them with `kubectl -n storage get secret rustfs -o jsonpath='{.data.RUSTFS_ACCESS_KEY}'` (base64; same for `RUSTFS_SECRET_KEY`). A namespace labelled `selfhost/s3-access: "true"` may use the S3 API.
- **Backups** (`k8s/apps/backup`): a CronJob at 03:00 (cluster `TZ`) writes to bucket `backups`: `daily/<date>/postgres.sql.gz` (pg_dumpall), `ghost-mysql.sql.gz` while Ghost runs (while it is scaled to 0, its stopped data volume is archived instead), and `volumes/<ns>_<pvc>.tar.gz` for every other volume (Prometheus and RustFS itself are skipped). Sundays also go to `weekly/`. Keeps 7 daily and 4 weekly. They live on the same server, so mirror the bucket elsewhere (e.g. `rclone sync`) if you need protection from losing the VPS.
  - Run one now: `kubectl -n backup create job --from=cronjob/backup backup-manual`, then `kubectl -n backup logs -f job/backup-manual`.
  - Restore Postgres: download `postgres.sql.gz` from the console, then `gunzip -c postgres.sql.gz | kubectl -n data exec -i postgres-0 -c postgres -- psql -U <user> -d postgres`.
  - Restore Ghost's MySQL: `gunzip -c ghost-mysql.sql.gz | kubectl -n ghost exec -i ghost-db-0 -- sh -c 'mysql -uroot -p"$MYSQL_ROOT_PASSWORD"'`.
  - Restore a volume: `flux suspend kustomization <app>`, scale it to 0, unpack the tarball into its directory under `/var/lib/rancher/k3s/storage/`, then `flux resume kustomization <app>`.
- **PrivateBin** (`k8s/apps/privatebin`): encrypted pastebin at `https://bin.<domain>`. Pastes are encrypted in the browser and the server only stores ciphertext.

### kubectl access

The API server is not exposed. From your PC, tunnel it over SSH:

```powershell
ssh -i $env:USERPROFILE\.ssh\deploy_key -N -L 6443:127.0.0.1:6443 USERNAME@YOUR_VPS_ADDRESS
```

Copy the kubeconfig once, in a second terminal:

```powershell
scp -i $env:USERPROFILE\.ssh\deploy_key USERNAME@YOUR_VPS_ADDRESS:.kube/config $env:USERPROFILE\.kube\selfhost.yaml
```

Then point kubectl at it:

```powershell
$env:KUBECONFIG = "$env:USERPROFILE\.kube\selfhost.yaml"; kubectl get pods -A
```

### Local checks

```powershell
bash scripts/validate-k8s.sh
```

To try an app on Rancher Desktop:

```powershell
kubectl kustomize k8s/apps/hello-func | ForEach-Object { $_ -replace '\$\{DOMAIN\}','localhost' -replace '\$\{TZ\}','Etc/UTC' } | kubectl apply -f -
```

Then call it with `curl.exe -H "Host: hello.localhost" http://127.0.0.1/api/hello`.

## Services

```mermaid
flowchart LR
  client[Browser] --> cf[Cloudflare]
  cf --> nginx[nginx]
  nginx --> ghost[Ghost]
  nginx --> notebooks[Jupyter]
  nginx --> n8n[n8n]
  nginx --> beoni[Beoni OMS]
  nginx --> airflow[Airflow]
  nginx --> minio[MinIO]
  nginx --> admin[Portainer Homarr Grafana Uptime Kuma pgAdmin]
  airflow --> pg[(Postgres)]
  beoni --> pg
  airflow --> redis[(Redis)]
  grafana --> prom[Prometheus]
```

| URL | Service |
| --- | --- |
| https://YOUR_DOMAIN | The blog (static Astro site; Ghost until 2026-12-02) |
| https://airflow.YOUR_DOMAIN | Airflow |
| https://minio.YOUR_DOMAIN | MinIO console |
| https://s3.YOUR_DOMAIN | MinIO S3 API |
| https://pgadmin.YOUR_DOMAIN | pgAdmin |
| https://portainer.YOUR_DOMAIN | Portainer |
| https://homarr.YOUR_DOMAIN | Homarr start page |
| https://status.YOUR_DOMAIN | Uptime Kuma health checks |
| https://grafana.YOUR_DOMAIN | Grafana, fed by Prometheus |
| https://keycloak.YOUR_DOMAIN | Keycloak, started with the data stack |
| https://redisinsight.YOUR_DOMAIN | RedisInsight |
| https://komga.YOUR_DOMAIN | Komga books and comics, optional |
| https://adguard.YOUR_DOMAIN | AdGuard Home, optional |
| https://flower.YOUR_DOMAIN | Celery Flower, optional |
| https://ghost.YOUR_DOMAIN | Redirects to the blog on YOUR_DOMAIN |
| https://notebooks.YOUR_DOMAIN | JupyterLab, conda, and a Python kernel |
| https://n8n.YOUR_DOMAIN | n8n playground |
| https://beoni.YOUR_DOMAIN | Beoni OMS |
| https://beoni-api.YOUR_DOMAIN | Beoni OMS API |

Postgres, Redis, Prometheus, and the node exporter have no public ports. nginx is the only published service.

Use a VPS with 2 vCPU and 4 GB of RAM when Airflow is included. Ubuntu 24.04 or Debian 12. SSH key access. The domain `YOUR_DOMAIN` on Cloudflare, using Cloudflare's nameservers.

## 1. Cloudflare

In the Cloudflare dashboard for `YOUR_DOMAIN`:

1. **DNS → Records**. Add an `A` record for `@` pointing at the VPS IPv4 address, proxy on (orange cloud). Add an `A` record for `*` with the same address, proxy on. Add an `AAAA` record for each if the VPS has IPv6. Proxied wildcards work on every Cloudflare plan. That certificate covers one label, such as `beoni.YOUR_DOMAIN` and `beoni-api.YOUR_DOMAIN`. It does not cover `api.beoni.YOUR_DOMAIN`. Deploy with **beoni** checked creates proxied `A` records for `beoni` and `beoni-api`.
2. **SSL/TLS → Overview**. Set the mode to **Full (strict)** after the first successful deploy. Before the origin certificate exists, Cloudflare returns error 526, which is expected.
3. **SSL/TLS → Edge Certificates**. Turn on **Always Use HTTPS** and **Automatic HTTPS Rewrites**. Set **Minimum TLS Version** to 1.2.
4. **Security → Settings**. Turn on **Bot Fight Mode**. Leave the free managed WAF ruleset enabled.
5. **My Profile → API Tokens → Create Token**. Use the **Edit zone DNS** template and limit it to `YOUR_DOMAIN`. Save it as the GitHub secret `CLOUDFLARE_API_TOKEN`. Certificate issuance uses it, and the Beoni deploy uses it to write the `beoni` DNS records.
6. Copy the **Zone ID** from the domain overview page. A second token, limited to the same zone with **Zone → Firewall Services → Edit**, is used later by fail2ban.

Turn on two-factor authentication for the Cloudflare account.

## 2. Create the deploy user

The deploy user replaces root. It has sudo, no password of its own, and only the SSH key. Root cannot SSH in, and the root password is locked. The provider console can still open a root shell if the key login fails. Do not put the account name in this repository. Store it as the GitHub secret `SSH_USER`.

This step does not start nginx, the management stack, or the security containers, and it does not create DNS names.

### Key on your PC

In PowerShell:

```powershell
ssh-keygen -t ed25519 -f $env:USERPROFILE\.ssh\deploy_key -N ([string]::Empty)
Get-Content $env:USERPROFILE\.ssh\deploy_key.pub
```

The `.pub` line is what the server stores. The file without `.pub` is the private key. It must have no passphrase. Put that whole file, from `BEGIN` through `END`, in the GitHub secret `SSH_PRIVATE_KEY` (Settings → Secrets and variables → Actions). Also set `SSH_HOST` to the VPS address, `SSH_USER` to the deploy account, and `DOMAIN` to the site domain. The workflow logs in as `SSH_USER`.

### On the VPS, still as root

Open the provider console, or the current root SSH session, and leave it open. Clone the repo if it is not there yet, then pass the public key line:

```bash
git clone https://github.com/NghiaNguyen170192/my-linux-server.git /opt/my-linux-server
bash /opt/my-linux-server/selfhost/scripts/setup-deploy-user.sh USERNAME 'ssh-ed25519 AAAA... github-actions'
```

The script creates that user, writes `~/.ssh/authorized_keys`, gives that user ownership of `/opt/my-linux-server` and passwordless sudo, locks the root password, and sets `PermitRootLogin no`.

### Confirm before you close root

From your PC:

```powershell
ssh -i $env:USERPROFILE\.ssh\deploy_key USERNAME@YOUR_VPS_ADDRESS
```

`sudo -n whoami` should print `root`. After that succeeds, close the root session. Further SSH as root is refused.

A merge to `main` then copies the repository to `/opt/my-linux-server` as the deploy user. It does not install Docker or issue a certificate. The first container start stays behind the **containers** and **bootstrap** switches on a manual Deploy run. Later merges reload nginx and start Ghost when that env file is already on the server.

## 7. Accept web traffic only from Cloudflare

The Deploy workflow does not change UFW or the nginx client-IP list. After https://YOUR_DOMAIN loads through the orange-cloud records, ports 80 and 443 should accept traffic only from Cloudflare's published ranges, and `networking/nginx/conf.d/00-cloudflare-realip.conf` should match that list. SSH stays open.

## 8. fail2ban

The Deploy workflow's bootstrap step jails SSH. Four failures in ten minutes bans the address for a day. Repeat offenders are banned for a week. Add your home IP to `ignoreip` in `security/fail2ban/jail.d/selfhost.conf` before that step runs, so the jail file is copied with your address in it.

Check it:

```bash
sudo fail2ban-client status sshd
```

HTTP bans on the VPS firewall miss the client, because the TCP connection comes from Cloudflare. The nginx jails in `selfhost.conf` send bans to the Cloudflare API instead, and they start disabled. To turn them on:

1. Create the firewall token from step 1.
2. Install the env file and restart fail2ban:

```bash
sudo cp security/fail2ban/cloudflare.env.example /etc/fail2ban/cloudflare.env
sudo chmod 600 /etc/fail2ban/cloudflare.env
sudoedit /etc/fail2ban/cloudflare.env
```

3. In `/etc/fail2ban/jail.d/selfhost.conf`, set `enabled = true` for `nginx-limit-req` and `nginx-probes`.
4. If `ROOT_DATA_PATH` is not `/var/lib/selfhost`, point `logpath` at `${ROOT_DATA_PATH}/nginx/logs/`.
5. `sudo systemctl restart fail2ban`

nginx writes the real client address only after it trusts `CF-Connecting-IP` from Cloudflare's ranges. That list is `networking/nginx/conf.d/00-cloudflare-realip.conf`.

## 9. SSH keys

Section 2 already turns off root SSH and password login. On Ubuntu, a later `PasswordAuthentication yes` in `/etc/ssh/sshd_config` overrides a drop-in. `setup-deploy-user.sh` comments those lines out. If password login still works, comment them out by hand and reload SSH again.

## 10. First login

| Service | First visit |
| --- | --- |
| Portainer | Create the admin user at https://portainer.YOUR_DOMAIN. The container can see the Docker socket, so this login is root on the host. |
| Uptime Kuma | Create the admin user at https://status.YOUR_DOMAIN. Add an HTTPS monitor for each URL in the table above, interval 60 seconds. Optional Docker host: `tcp://socket-proxy:2375`. |
| Homarr | Create the admin user at https://homarr.YOUR_DOMAIN. Add the same URLs as tiles. Docker integration host `socket-proxy`, port `2375`. The socket proxy allows reads and blocks container create and delete. |
| Grafana | User and password are `GRAFANA_ADMIN_USER` and `GRAFANA_ADMIN_PASSWORD`. Prometheus is already added. Import dashboard **1860** (Node Exporter Full) and pick the Prometheus datasource. |
| pgAdmin | Email and password are `PGADMIN_DEFAULT_EMAIL` and `PGADMIN_DEFAULT_PASSWORD`. Register a server with host `postgres`, port `5432`, and the Postgres user, password, and database from `.env`. |
| MinIO | Console user is `MINIO_ROOT_USER`. API endpoint for clients is `https://s3.YOUR_DOMAIN`. Cloudflare's free plan limits a proxied request body to 100 MB. |
| Airflow | User and password are `AIRFLOW_WWW_USER_USERNAME` and `AIRFLOW_WWW_USER_PASSWORD`. Put DAG files in `data/dags`. Example DAGs are off. |
| Ghost | Open https://YOUR_DOMAIN/ghost and create the owner account. The public site is https://YOUR_DOMAIN. MySQL is not reachable from the internet. |
| Jupyter | Open https://notebooks.YOUR_DOMAIN and sign in with `JUPYTER_TOKEN`. Conda and the Python 3 kernel are already installed. Notebooks and extra conda environments stay in Docker volumes. |
| n8n | Open https://n8n.YOUR_DOMAIN and create the owner account. Workflows stay in the container volume. JavaScript and Python Code nodes run in the separate runners container. SQLite is not published. |
| Beoni OMS | https://beoni.YOUR_DOMAIN after Deploy with **beoni** checked. Sign in with `BEONI_FIRST_SUPERUSER`. The API is https://beoni-api.YOUR_DOMAIN. The database is `beoni_oms` on the shared Postgres; open it from pgAdmin. |
| Keycloak | https://keycloak.YOUR_DOMAIN when the data stack is running. Admin user and password are `KEYCLOAK_ADMIN` and `KEYCLOAK_ADMIN_PASSWORD`. The database role is created in Postgres on first start. |
| RedisInsight | https://redisinsight.YOUR_DOMAIN. Add a database with host `redis`, port `6379`, and `REDIS_PASSWORD`. |
| AdGuard | Only present after `--with-adguard`. See below. |

## 11. Cloudflare Access for the admin hostnames

Application passwords stay in place. Access adds a login wall in front of them.

In **Zero Trust → Access → Applications**, add a self-hosted application for each admin hostname (`airflow`, `minio`, `pgadmin`, `portainer`, `homarr`, `grafana`, `status`, `keycloak`, `redisinsight`, `notebooks`, `n8n`, and `adguard` / `komga` / `flower` if you use them). Policy: allow your email. Leave `YOUR_DOMAIN` and `s3.YOUR_DOMAIN` without Access so readers and S3 clients keep working. Ghost's admin is `https://YOUR_DOMAIN/ghost`. S3 clients authenticate with MinIO keys.

## 12. Optional pieces

AdGuard Home, web UI only. DNS ports stay closed so the VPS is not an open resolver.

Set the `DEPLOY_ARGS` repository variable to `--with-adguard`, then run Deploy with **containers** enabled.

The first start serves the setup wizard on port 3000. If https://adguard.YOUR_DOMAIN does not load, edit `networking/nginx/conf.d/55-adguard.conf`, change the upstream to `adguardhome:3000`, then:

```bash
docker exec nginx nginx -s reload
```

Finish the wizard, point the upstream back at `adguardhome:80`, and reload nginx again. For DNS on your own devices, use a VPN such as Tailscale and keep port 53 off the public interface.

Komga was on `komga.YOUR_DOMAIN` in the previous proxy config. The container is optional:

Add `--with-komga` to `DEPLOY_ARGS`, then run Deploy with **containers** enabled.

Libraries go in `/var/lib/selfhost/komga/data`. Change the volume in `media/docker-compose.yml` if the files already live somewhere else. Create the Komga admin user at https://komga.YOUR_DOMAIN and put that hostname behind Cloudflare Access.

Flower:

Add `--with-flower` to `DEPLOY_ARGS`, then run Deploy with **containers** enabled.

https://flower.YOUR_DOMAIN shows Celery workers. Put it behind Cloudflare Access with the other admin hostnames.

## 13. Operate

A merge to `main` copies this repo to the server as the deploy user, reloads nginx, and starts Ghost when `selfhost/.env` is already on the server. The other stacks start only when you run Deploy with **containers** enabled.

Pull a stack and recreate it. Example for the management stack:

```bash
docker compose --env-file .env -f management/docker-compose.yml pull
docker compose --env-file .env -f management/docker-compose.yml up -d
```

Bump image tags in the compose files when you mean to upgrade. Homarr, MinIO, and Komga follow `latest`. The other images are pinned. Airflow's Postgres volume is Postgres 16. A directory written by Postgres 13 has to be dumped with the old image and restored into 16.

Backup the database and the host data directory:

```bash
docker exec postgres pg_dump -U airflow airflow > "$HOME/airflow-$(date +%F).sql"
docker exec postgres pg_dump -U airflow beoni_oms > "$HOME/beoni-oms-$(date +%F).sql"
sudo tar -C /var/lib -czf "$HOME/selfhost-data-$(date +%F).tar.gz" selfhost
```

Named volumes (`postgres-db-volume`, Grafana, Portainer, Homarr, Uptime Kuma, Prometheus) live in Docker's volume directory. `pg_dump` covers the database. For the other volumes, copy them with a short-lived container, for example:

```bash
docker run --rm -v management_grafana-data:/from -v "$HOME:/backup" alpine \
  tar -C /from -czf /backup/grafana-$(date +%F).tar.gz .
```

The volume name is `<compose-project>_<volume>`. The project name is the directory (`management`, `data`).

Logs: `docker logs nginx`, `docker logs airflow-scheduler`, and files in `/var/lib/selfhost/nginx/logs/`.

## Checklist

- Cloudflare proxy is on for `@` and `*`, SSL mode is Full (strict), minimum TLS is 1.2, Bot Fight Mode is on.
- The deploy user logs in with the key, `sudo -n whoami` prints `root`, and SSH as root is refused. `SSH_HOST`, `SSH_USER`, `SSH_PRIVATE_KEY`, and `DOMAIN` are set in GitHub.
- `FERNET_KEY` and `HOMARR_SECRET_ENCRYPTION_KEY` are new values stored in a password manager.
- UFW allows SSH, and 80/443 only from Cloudflare.
- `fail2ban-client status sshd` shows the jail running. Your home IP is in `ignoreip`.
- A second SSH session as the deploy user works before the root session is closed.
- Portainer, Grafana, pgAdmin, Homarr, and Uptime Kuma have their own admin users, and Cloudflare Access covers those hostnames.
- The renewal cron is installed.
- Postgres is not published on a host port. The Docker socket is mounted on Portainer only. Homarr and Uptime Kuma talk to the read-only socket proxy.
