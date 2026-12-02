# Cloudflare side of the cluster: one remotely managed tunnel, its routing,
# DNS records that point at it, and (optionally) Access in front of admin UIs.
#
# Why a tunnel instead of cert-manager + open ports: Cloudflare already proxies
# the domain, so TLS terminates at the edge either way. The tunnel removes the
# origin certificate, the renewal cron and the Cloudflare IP allow-list, and the
# server needs no inbound 80/443 at all.

resource "random_bytes" "tunnel_secret" {
  length = 32
}

resource "cloudflare_zero_trust_tunnel_cloudflared" "selfhost" {
  account_id    = var.account_id
  name          = "selfhost-k3s"
  config_src    = "cloudflare"
  tunnel_secret = random_bytes.tunnel_secret.base64
}

data "cloudflare_zero_trust_tunnel_cloudflared_token" "selfhost" {
  account_id = var.account_id
  tunnel_id  = cloudflare_zero_trust_tunnel_cloudflared.selfhost.id
}

# Everything for the domain goes to Traefik; Traefik picks the app by Host.
# Only hostnames whose DNS points at the tunnel actually arrive here.
resource "cloudflare_zero_trust_tunnel_cloudflared_config" "selfhost" {
  account_id = var.account_id
  tunnel_id  = cloudflare_zero_trust_tunnel_cloudflared.selfhost.id

  config = {
    ingress = [
      {
        hostname = var.domain
        service  = var.traefik_service
      },
      {
        hostname = "*.${var.domain}"
        service  = var.traefik_service
      },
      {
        service = "http_status:404"
      },
    ]
  }
}

locals {
  tunnel_target = "${cloudflare_zero_trust_tunnel_cloudflared.selfhost.id}.cfargotunnel.com"

  dns_names = toset(concat(
    [for h in var.k8s_hosts : "${h}.${var.domain}"],
    var.cutover ? [var.domain, "*.${var.domain}"] : [],
  ))
}

resource "cloudflare_dns_record" "tunnel" {
  for_each = local.dns_names

  zone_id = var.zone_id
  name    = each.value
  type    = "CNAME"
  content = local.tunnel_target
  proxied = true
  ttl     = 1
  comment = "k3s tunnel (managed by infra/tofu/cloudflare)"
}

# --- Cloudflare Access for admin hostnames ---------------------------------

resource "cloudflare_zero_trust_access_policy" "admins" {
  count = length(var.access_protected_hosts) > 0 ? 1 : 0

  account_id       = var.account_id
  name             = "selfhost admins"
  decision         = "allow"
  session_duration = "24h"
  include          = [for e in var.access_emails : { email = { email = e } }]
}

resource "cloudflare_zero_trust_access_application" "admin" {
  for_each = toset(var.access_protected_hosts)

  account_id       = var.account_id
  name             = "selfhost ${each.value}"
  domain           = "${each.value}.${var.domain}"
  type             = "self_hosted"
  session_duration = "24h"

  policies = [{
    id         = cloudflare_zero_trust_access_policy.admins[0].id
    precedence = 1
  }]
}

# Cloudflare Web Analytics (privacy-friendly, no cookies). With auto_install on a
# proxied zone, Cloudflare injects its beacon into HTML responses itself, so the
# apps need no script tag or token. Covers every proxied host; the dashboard
# (Analytics & Logs -> Web Analytics) can filter by host.
resource "cloudflare_web_analytics_site" "zone" {
  account_id   = var.account_id
  zone_tag     = var.zone_id
  auto_install = true
}
