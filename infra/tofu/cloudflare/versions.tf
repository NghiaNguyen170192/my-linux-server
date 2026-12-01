terraform {
  required_version = ">= 1.8.0"

  required_providers {
    cloudflare = {
      source  = "cloudflare/cloudflare"
      version = "~> 5.0"
    }
    random = {
      source  = "hashicorp/random"
      version = "~> 3.6"
    }
  }

  # State lives in a private Cloudflare R2 bucket (S3 API). Bucket name and
  # endpoint are passed at init time so the account id is not in git:
  #   tofu init -backend-config="bucket=selfhost-tofu-state" \
  #             -backend-config="endpoints={s3=\"https://<ACCOUNT_ID>.r2.cloudflarestorage.com\"}"
  # Credentials: AWS_ACCESS_KEY_ID / AWS_SECRET_ACCESS_KEY = an R2 API token.
  backend "s3" {
    key                         = "selfhost/cloudflare.tfstate"
    region                      = "auto"
    skip_credentials_validation = true
    skip_region_validation      = true
    skip_requesting_account_id  = true
    skip_metadata_api_check     = true
    skip_s3_checksum            = true
    use_path_style              = true
  }

  # OpenTofu encrypts state client-side, so the tunnel secret in state is
  # unreadable even to someone with bucket access. The passphrase comes from
  # TF_VAR_state_passphrase (GitHub secret TOFU_STATE_PASSPHRASE). Lose it and
  # the state is unrecoverable: keep a copy in your password manager.
  encryption {
    key_provider "pbkdf2" "main" {
      passphrase = var.state_passphrase
    }
    method "aes_gcm" "main" {
      keys = key_provider.pbkdf2.main
    }
    state {
      method   = method.aes_gcm.main
      enforced = true
    }
    plan {
      method   = method.aes_gcm.main
      enforced = true
    }
  }
}

provider "cloudflare" {
  # Reads CLOUDFLARE_API_TOKEN from the environment.
}
