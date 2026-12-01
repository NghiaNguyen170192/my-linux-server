#!/usr/bin/env python3
"""Clear old DNS records for the hostnames OpenTofu is about to point at the tunnel.

During the Compose -> k3s migration a hostname usually already has an A record
or a CNAME to the apex (the old Docker nginx). Cloudflare refuses a second
record of the same name, so the tunnel CNAME cannot be created next to it.
This script deletes those old A/AAAA/CNAME records for exactly the names in
selfhost.auto.tfvars (k8s_hosts, plus apex and * when cutover = true), right
before `tofu apply`. Records OpenTofu manages (comment "k3s tunnel ...") and
any other record types (MX, TXT, ...) are left alone.

Env: CLOUDFLARE_API_TOKEN, TF_VAR_zone_id, TF_VAR_domain.
  python3 scripts/cf-free-hostnames.py infra/tofu/cloudflare/selfhost.auto.tfvars [--dry-run]
"""
import json
import os
import re
import sys
import urllib.parse
import urllib.request

API = "https://api.cloudflare.com/client/v4"
MANAGED = "k3s tunnel (managed by infra/tofu/cloudflare)"


def tfvars_names(path, domain):
    text = open(path, encoding="utf-8").read()
    text = re.sub(r"#.*", "", text)
    hosts = []
    m = re.search(r"k8s_hosts\s*=\s*\[(.*?)\]", text, re.S)
    if m:
        hosts = re.findall(r'"([^"]+)"', m.group(1))
    cutover = re.search(r"cutover\s*=\s*true", text) is not None
    names = [f"{h}.{domain}" for h in hosts]
    if cutover:
        names += [domain, f"*.{domain}"]
    return names


def call(method, path, token):
    req = urllib.request.Request(API + path, method=method,
                                 headers={"Authorization": f"Bearer {token}",
                                          "Content-Type": "application/json"})
    with urllib.request.urlopen(req, timeout=30) as r:
        body = json.load(r)
    if not body.get("success"):
        raise SystemExit(f"Cloudflare API error: {body.get('errors')}")
    return body


def main():
    args = [a for a in sys.argv[1:] if not a.startswith("--")]
    dry = "--dry-run" in sys.argv
    token = os.environ["CLOUDFLARE_API_TOKEN"]
    zone = os.environ["TF_VAR_zone_id"]
    domain = os.environ["TF_VAR_domain"]
    for name in tfvars_names(args[0], domain):
        q = urllib.parse.urlencode({"name.exact": name, "per_page": 100})
        for rec in call("GET", f"/zones/{zone}/dns_records?{q}", token)["result"]:
            if rec["type"] not in ("A", "AAAA", "CNAME"):
                continue
            if (rec.get("comment") or "") == MANAGED:
                continue
            print(f"{'would delete' if dry else 'delete'} {rec['type']} {rec['name']} -> {rec['content']}")
            if not dry:
                call("DELETE", f"/zones/{zone}/dns_records/{rec['id']}", token)


if __name__ == "__main__":
    main()
