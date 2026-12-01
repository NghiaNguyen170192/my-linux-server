#!/usr/bin/env python3
"""Write plaintext Kubernetes Secret manifests from the Compose-era GitHub secrets.

    python3 scripts/import-github-secrets.py <out-dir> [app ...]

Only run by .github/workflows/import-secrets.yml, which encrypts each file with
sops immediately and deletes <out-dir>. Values come from environment variables
named like the existing GitHub secrets. An app is skipped (with a notice) when
any value it needs is missing, so a partial set of secrets still works.

Static names (users, databases) match what the Compose deploy wrote into .env,
so the data copied from Docker volumes keeps working.
"""
import base64
import json
import os
import sys
from pathlib import Path


def env(name: str) -> str:
    return os.environ.get(name, "").strip()


def secret(name: str, data: dict, type_: str = "Opaque") -> dict:
    return {
        "apiVersion": "v1",
        "kind": "Secret",
        "metadata": {"name": name},
        "type": type_,
        "stringData": data,
    }


def dockerhub_pull() -> dict:
    auth = base64.b64encode(f"{env('DOCKERHUB_USERNAME')}:{env('DOCKERHUB_TOKEN')}".encode()).decode()
    cfg = {"auths": {"https://index.docker.io/v1/": {"auth": auth}}}
    return secret("dockerhub-pull", {".dockerconfigjson": json.dumps(cfg)}, "kubernetes.io/dockerconfigjson")


# app -> (required env names, builder returning a list of Secret dicts)
APPS = {
    "data": (
        ["POSTGRES_PASSWORD", "REDIS_PASSWORD", "MINIO_ROOT_PASSWORD", "PGADMIN_DEFAULT_EMAIL", "PGADMIN_DEFAULT_PASSWORD"],
        lambda: [secret("data", {
            "POSTGRES_USER": "airflow",
            "POSTGRES_DB": "airflow",
            "POSTGRES_PASSWORD": env("POSTGRES_PASSWORD"),
            "REDIS_PASSWORD": env("REDIS_PASSWORD"),
            "MINIO_ROOT_USER": "minio",
            "MINIO_ROOT_PASSWORD": env("MINIO_ROOT_PASSWORD"),
            "PGADMIN_DEFAULT_EMAIL": env("PGADMIN_DEFAULT_EMAIL"),
            "PGADMIN_DEFAULT_PASSWORD": env("PGADMIN_DEFAULT_PASSWORD"),
        })],
    ),
    "ghost": (
        ["GHOST_DB_PASSWORD", "GHOST_DB_ROOT_PASSWORD"],
        lambda: [secret("ghost", {
            "GHOST_DB_PASSWORD": env("GHOST_DB_PASSWORD"),
            "GHOST_DB_ROOT_PASSWORD": env("GHOST_DB_ROOT_PASSWORD"),
        })],
    ),
    "n8n": (
        ["N8N_ENCRYPTION_KEY", "N8N_RUNNERS_AUTH_TOKEN"],
        lambda: [secret("n8n", {
            "N8N_ENCRYPTION_KEY": env("N8N_ENCRYPTION_KEY"),
            "N8N_RUNNERS_AUTH_TOKEN": env("N8N_RUNNERS_AUTH_TOKEN"),
        })],
    ),
    "notebooks": (
        ["JUPYTER_TOKEN"],
        lambda: [secret("notebooks", {"JUPYTER_TOKEN": env("JUPYTER_TOKEN")})],
    ),
    "homarr": (
        ["HOMARR_SECRET_ENCRYPTION_KEY"],
        lambda: [secret("homarr", {"SECRET_ENCRYPTION_KEY": env("HOMARR_SECRET_ENCRYPTION_KEY")})],
    ),
    "monitoring": (
        ["GRAFANA_ADMIN_PASSWORD"],
        lambda: [secret("grafana", {
            "GF_SECURITY_ADMIN_USER": "admin",
            "GF_SECURITY_ADMIN_PASSWORD": env("GRAFANA_ADMIN_PASSWORD"),
        })],
    ),
    "keycloak": (
        ["POSTGRES_PASSWORD", "KEYCLOAK_DB_PASSWORD", "KEYCLOAK_ADMIN_PASSWORD"],
        lambda: [secret("keycloak", {
            "PGUSER": "airflow",
            "PGPASSWORD": env("POSTGRES_PASSWORD"),
            "KC_DB_USERNAME": "keycloak",
            "KC_DB_PASSWORD": env("KEYCLOAK_DB_PASSWORD"),
            "KC_BOOTSTRAP_ADMIN_USERNAME": "admin",
            "KC_BOOTSTRAP_ADMIN_PASSWORD": env("KEYCLOAK_ADMIN_PASSWORD"),
        })],
    ),
    "airflow": (
        ["POSTGRES_PASSWORD", "FERNET_KEY", "AIRFLOW_WWW_USER_PASSWORD"],
        lambda: [
            secret("airflow-metadata", {
                "connection": f"postgresql://airflow:{env('POSTGRES_PASSWORD')}@postgres.data.svc.cluster.local:5432/airflow",
            }),
            secret("airflow-fernet", {"fernet-key": env("FERNET_KEY")}),
            secret("airflow-admin", {"password": env("AIRFLOW_WWW_USER_PASSWORD")}),
        ],
    ),
    "beoni": (
        ["POSTGRES_PASSWORD", "BEONI_POSTGRES_PASSWORD", "BEONI_SECRET_KEY", "BEONI_FIRST_SUPERUSER",
         "BEONI_FIRST_SUPERUSER_PASSWORD", "DOCKERHUB_USERNAME", "DOCKERHUB_TOKEN"],
        lambda: [
            secret("beoni", {
                "POSTGRES_USER": "beoni",
                "POSTGRES_PASSWORD": env("BEONI_POSTGRES_PASSWORD"),
                "POSTGRES_DB": "beoni_oms",
                "SECRET_KEY": env("BEONI_SECRET_KEY"),
                "FIRST_SUPERUSER": env("BEONI_FIRST_SUPERUSER"),
                "FIRST_SUPERUSER_PASSWORD": env("BEONI_FIRST_SUPERUSER_PASSWORD"),
            }),
            secret("beoni-db-admin", {"PGUSER": "airflow", "PGPASSWORD": env("POSTGRES_PASSWORD")}),
            dockerhub_pull(),
        ],
    ),
}


def main() -> int:
    if len(sys.argv) < 2:
        print(__doc__)
        return 2
    out = Path(sys.argv[1])
    out.mkdir(parents=True, exist_ok=True)
    wanted = sys.argv[2:] or list(APPS)
    unknown = [a for a in wanted if a not in APPS]
    if unknown:
        print(f"Unknown app(s): {' '.join(unknown)}. Known: {' '.join(APPS)}")
        return 2

    written = 0
    for app in wanted:
        required, build = APPS[app]
        missing = [n for n in required if not env(n)]
        if missing:
            print(f"::notice::skip {app}: GitHub secret(s) not set: {', '.join(missing)}")
            continue
        docs = build()
        for doc in docs:
            for k, v in doc["stringData"].items():
                if "\n" in v or "\r" in v:
                    print(f"{app}: value for {k} has a line break; fix the GitHub secret.")
                    return 1
        # JSON is valid YAML; sops reads it by the .yaml extension.
        text = "\n---\n".join(json.dumps(d, indent=2) for d in docs) + "\n"
        path = out / f"{app}.yaml"
        path.write_text(text)
        os.chmod(path, 0o600)
        written += 1
        print(f"prepared {app} ({len(docs)} secret(s))")
    print(f"{written} app secret file(s) prepared.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
