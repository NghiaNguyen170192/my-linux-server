output "tunnel_id" {
  value = cloudflare_zero_trust_tunnel_cloudflared.selfhost.id
}

output "tunnel_cname" {
  value = local.tunnel_target
}

# Read by the infra workflow and handed straight to Ansible, which stores it
# as the cloudflared-token Secret in the cluster. Never printed.
output "tunnel_token" {
  value     = data.cloudflare_zero_trust_tunnel_cloudflared_token.selfhost.token
  sensitive = true
}
