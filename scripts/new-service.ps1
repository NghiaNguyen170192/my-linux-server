<#
.SYNOPSIS
  Add a containerised service to the cluster: manifests, Flux entry, optional source scaffold.

.EXAMPLE
  # .NET 8 isolated Azure Functions app whose source lives in THIS repo (apps/merchant-suite),
  # scaffolded from apps/hello-func. CI builds it on every push.
  .\scripts\new-service.ps1 -Name merchant-suite -Kind function -Scaffold

.EXAMPLE
  # Image built in ANOTHER repo (e.g. the Fundraising repo) and pushed to GHCR.
  # That repo sends a repository_dispatch after each push; see README.
  .\scripts\new-service.ps1 -Name aba-bankfile -Kind function -Image ghcr.io/owner/aba-bankfile

.EXAMPLE
  # Any web container listening on 8080, health at /healthz, public at status-api.<domain>
  .\scripts\new-service.ps1 -Name status-api -Hostname status-api -Port 8080 -HealthPath /healthz
#>
[CmdletBinding()]
param(
  [Parameter(Mandatory)] [ValidatePattern('^[a-z][a-z0-9-]{1,40}[a-z0-9]$')] [string] $Name,
  [ValidateSet('function', 'web')] [string] $Kind = 'web',
  # Label under the domain: <Hostname>.<domain>. One level only (Cloudflare free cert).
  [ValidatePattern('^[a-z0-9][a-z0-9-]{0,61}[a-z0-9]$')] [string] $Hostname,
  [int] $Port,
  [string] $HealthPath,
  # Full image name without tag. Default: ghcr.io/<repo owner>/<Name>
  [string] $Image,
  # Copy apps/hello-func into apps/<Name> as a starting point (function kind only).
  [switch] $Scaffold,
  # Leave the app out of k8s/clusters/prod/apps/kustomization.yaml for now.
  [switch] $Disabled
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$utf8 = New-Object System.Text.UTF8Encoding($false)

if (-not $Hostname) { $Hostname = $Name }
if (-not $Port) { $Port = 80 }    # Functions host and most images listen on 80
if (-not $HealthPath) {
  if ($Kind -eq 'function') { $HealthPath = '/api/health' } else { $HealthPath = '/' }
}
if (-not $Image) {
  $remote = (git -C $root remote get-url origin) 2>$null
  if ($remote -match 'github\.com[:/]([^/]+)/') { $owner = $Matches[1].ToLower() } else { throw 'Cannot read the GitHub owner from git remote; pass -Image.' }
  $Image = "ghcr.io/$owner/$Name"
}

$appDir = Join-Path $root "k8s/apps/$Name"
$fluxFile = Join-Path $root "k8s/clusters/prod/apps/$Name.yaml"
if (Test-Path $appDir) { throw "$appDir already exists." }

function Expand-Template([string] $src, [string] $dest) {
  $text = [IO.File]::ReadAllText($src)
  $text = $text.Replace('__NAME__', $Name).Replace('__IMAGE__', $Image).Replace('__PORT__', "$Port")
  $text = $text.Replace('__HEALTH__', $HealthPath).Replace('__HOST__', $Hostname)
  [IO.File]::WriteAllText($dest, $text, $utf8)
}

$tpl = Join-Path $root 'k8s/templates/service'
New-Item -ItemType Directory -Path $appDir | Out-Null
foreach ($f in 'kustomization.yaml', 'namespace.yaml', 'deployment.yaml', 'service.yaml', 'ingress.yaml', 'secret.example.yaml') {
  Expand-Template (Join-Path $tpl $f) (Join-Path $appDir $f)
}
Expand-Template (Join-Path $tpl 'flux-kustomization.yaml') $fluxFile
Write-Host "created k8s/apps/$Name and k8s/clusters/prod/apps/$Name.yaml"

if (-not $Disabled) {
  $list = Join-Path $root 'k8s/clusters/prod/apps/kustomization.yaml'
  $lines = [System.Collections.Generic.List[string]]([IO.File]::ReadAllLines($list))
  $idx = $lines.IndexOf('resources:')
  if ($idx -lt 0) { throw "No 'resources:' in $list" }
  $lines.Insert($idx + 1, "  - $Name.yaml")
  [IO.File]::WriteAllLines($list, $lines, $utf8)
  Write-Host "enabled in k8s/clusters/prod/apps/kustomization.yaml"
}

if ($Scaffold) {
  if ($Kind -ne 'function') { throw '-Scaffold only applies to -Kind function.' }
  $srcDir = Join-Path $root "apps/$Name"
  if (Test-Path $srcDir) { throw "$srcDir already exists." }
  Copy-Item -Recurse (Join-Path $root 'apps/hello-func') $srcDir -Exclude 'bin', 'obj'
  Get-ChildItem $srcDir -Recurse -Directory -Include bin, obj | Remove-Item -Recurse -Force
  Write-Host "scaffolded apps/$Name from apps/hello-func (rename the project when you replace the code)"
}

$tfvars = Join-Path $root 'infra/tofu/cloudflare/selfhost.auto.tfvars'
$cutover = Select-String -Path $tfvars -Pattern '^\s*cutover\s*=\s*true' -Quiet

Write-Host ''
Write-Host 'Next:'
Write-Host "  1. Review k8s/apps/$Name/deployment.yaml (port $Port, health $HealthPath, env, resources)."
Write-Host "  2. Secrets: copy secret.example.yaml to secret.enc.yaml, fill it, then"
Write-Host "       sops --encrypt --in-place k8s/apps/$Name/secret.enc.yaml"
Write-Host "     and uncomment secret.enc.yaml + envFrom in the manifests."
if ($Scaffold) {
  Write-Host "  3. Push. CI builds apps/$Name, pushes $Image and points the manifest at it; Flux deploys."
} else {
  Write-Host "  3. Publish $Image from its own repo and send a repository_dispatch (README: Images built in another repository)."
}
if ($cutover) {
  Write-Host "  4. https://$Hostname.<domain> works as soon as Flux applies it (wildcard DNS -> tunnel)."
} else {
  Write-Host "  4. Before cutover, add `"$Hostname`" to k8s_hosts in infra/tofu/cloudflare/selfhost.auto.tfvars."
}
Write-Host "  Admin-only? Add `"$Hostname`" to access_protected_hosts in the same file."
