variable "account_id" {
  description = "Cloudflare account id (GitHub secret CLOUDFLARE_ACCOUNT_ID)."
  type        = string
}

variable "zone_id" {
  description = "Zone id of the domain (GitHub secret CLOUDFLARE_ZONE_ID)."
  type        = string
}

variable "domain" {
  description = "Apex domain, e.g. example.com (GitHub secret DOMAIN)."
  type        = string
}

variable "state_passphrase" {
  description = "Passphrase for OpenTofu state encryption (GitHub secret TOFU_STATE_PASSPHRASE, 32+ chars)."
  type        = string
  sensitive   = true
}

variable "traefik_service" {
  description = "Where cloudflared sends traffic inside the cluster."
  type        = string
  default     = "http://traefik.kube-system.svc.cluster.local:80"
}

variable "k8s_hosts" {
  description = <<-EOT
    Migration phase: labels (one level under the domain) that are served by the
    cluster. Each gets a proxied CNAME to the tunnel, which takes precedence over
    the old wildcard A record that still points at the Docker nginx. An existing
    A record with the same name must be deleted first (or imported).
  EOT
  type        = list(string)
  default     = []
}

variable "cutover" {
  description = <<-EOT
    End state. When true, the apex and the wildcard (*) are CNAMEs to the tunnel,
    so any new Ingress host works with no DNS change. Delete the old apex and *
    A records in Cloudflare before applying (or import them).
  EOT
  type        = bool
  default     = false
}

variable "access_protected_hosts" {
  description = "Labels put behind Cloudflare Access (admin UIs). Empty = Access not managed here."
  type        = list(string)
  default     = []
}

variable "access_emails" {
  description = "Emails allowed through Cloudflare Access (GitHub secret ACCESS_EMAILS as a JSON list)."
  type        = list(string)
  default     = []
  sensitive   = true
}
