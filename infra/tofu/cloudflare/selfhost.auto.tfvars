# Non-secret settings, committed. Secrets (account/zone id, domain, emails,
# state passphrase) come from GitHub secrets as TF_VAR_* in the infra workflow.

# Migration phase: hosts already served by the cluster. Add a label here when
# its app moves from Compose to k8s; the infra workflow removes its old record.
k8s_hosts = [
  "hello",
  "beoni",
  "beoni-api",
  "pgadmin",
  "redisinsight",
  "n8n",
  "notebooks",
  "grafana",
  "homarr",
  "www",
]

# Flip to true once every Compose service has moved: apex and * then point at
# the tunnel and new services need no DNS change at all.
cutover = true

# Admin UIs behind Cloudflare Access. Leave empty while Access apps are still
# managed by hand in the dashboard (or import them first; see README).
access_protected_hosts = []
# access_protected_hosts = [
#   "airflow", "minio", "pgadmin", "homarr", "grafana", "status", "keycloak",
#   "redisinsight", "notebooks", "n8n", "komga",
# ]
