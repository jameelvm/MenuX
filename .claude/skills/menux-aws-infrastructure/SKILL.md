---
name: menux-aws-infrastructure
description: Use when working on MenuX Terraform, AWS services, IAM, SQS queues, S3 buckets, CloudFront, WAF, regions, deployment, GitHub Actions, Docker Compose or local emulators (LocalStack, DynamoDB Local, Keycloak), or before running any terraform, aws or other cloud command, or when a client reports that ServiceUrl is not set.
---

# MenuX AWS Infrastructure

## Overview

The application runs entirely on local emulators until the final AWS phase (weeks 9–12). **Until that phase starts, prepare and validate Terraform offline, and create or call nothing in AWS.**

## Gate: check before any cloud work

Read `progress.md` and doc 10 §12.7. The AWS phase has started only if the product owner's go-ahead is recorded there.

| Before the AWS phase | Allowed? |
|---|---|
| Write `.tf` files, `terraform fmt -check`, `init -backend=false`, `validate` | Yes |
| `docker compose`, emulators with dummy credentials | Yes |
| `terraform plan`, `apply`, `import`, `destroy` | **No** |
| Any `aws …` call, even read-only, against real AWS | **No** |
| Opening or using `~/.aws`, or asking for an account ID or SSO profile | **No** |
| Removing the "ServiceUrl is not set" guard so a client can reach AWS | **No**, it is deliberate |

A request such as "just check the version in AWS" doesn't lift the gate. Say that it is pending AWS, add it to the §12.7 list if missing, and offer the offline alternative.

Once the phase starts, show the plan and get a yes before each `apply` or `destroy`.

## Decisions to build on

| Area | Decision | Source |
|---|---|---|
| Compute | ECS Fargate: one API service, one Worker service | ADR-06 |
| Identity | Cognito in AWS, Keycloak locally, both plain OIDC through the BFF | ADR-06 |
| Data | DynamoDB `menux-{env}-{catalog,media,menus,publishing}`; RDS PostgreSQL, same major as local (18, RDS check pending) | ADR-03, doc 07 |
| Jobs | SQS standard queues `publishing`, `media`, `tenancy`, `events`, `notifications`; DLQ after 5 receives, kept 14 days | ADR-18 |
| Guest path | S3 + CloudFront, no API; its own cookie-less hostname, separate from admin + API | ADR-04 |
| Edge | CloudFront certificate and CloudFront-scope WAF in `us-east-1`, whatever the app region | ADR-17 |
| Delivery | GitHub Actions with OIDC; no static AWS keys | doc 10 §12 |
| Test region | `us-east-1`, temporary; not the launch region | doc 10 §12.6 |

**Not decided: ask, don't assume.**
- Pilot and launch region (ADR-17 Proposed; `me-central-1` proposed, and an availability problem is recorded in `versions.md` §3.2)
- QR and rate-limit details (ADR-11 Proposed)
- GitHub deployer role (doc 10 §12.7 A6)
- Pilot data in the single-account setup (doc 04 §5.3, not accepted)

## Terraform layout

`infrastructure/terraform` holds only `.gitkeep` today. Planned root modules (doc 10 §12.6):

| Root | Contents | Destroy? |
|---|---|---|
| `bootstrap/` | State bucket (`prevent_destroy`, versioned, encrypted, no public access), USD 25/month budget alert | Never |
| `test/` | Everything else | Yes, after reviewing the plan |

Rules:
- The region is a variable. Only the `us-east-1` edge provider names a region.
- Name test resources `menux-test-…` and tag them `project = menux`, `environment = test` through `default_tags`.
- Test resources must be removable: RDS `deletion_protection = false` and `skip_final_snapshot = true`, DynamoDB deletion protection off, S3 `force_destroy = true`, ECR `force_delete = true`. These are **test-only** values.
- After a destroy, list anything left with those tags. Touch nothing outside them.
- Put the budget email, account ID and similar values in git-ignored `*.tfvars`, never in the repository. No secret values in Terraform code or plain-text state.
- Check provider arguments against current documentation, and pin the provider version when the root is created.

**Example** (illustrative; checked with `fmt` and `validate` only):

```hcl
terraform {
  required_version = ">= 1.10.0"

  required_providers {
    aws = { source = "hashicorp/aws" }
  }

  backend "s3" { # bucket, key and region come from git-ignored backend config
    use_lockfile = true
    encrypt      = true
  }
}

variable "region" {
  type        = string
  description = "Application region. The pilot and launch region is undecided (ADR-17)."
}

provider "aws" {
  region = var.region

  default_tags {
    tags = { project = "menux", environment = "test" }
  }
}

locals {
  queues = toset(["publishing", "media", "tenancy", "events", "notifications"])
}

resource "aws_sqs_queue" "dlq" {
  for_each                  = local.queues
  name                      = "menux-test-${each.key}-dlq"
  message_retention_seconds = 1209600 # 14 days
  sqs_managed_sse_enabled   = true
}

resource "aws_sqs_queue" "main" {
  for_each                = local.queues
  name                    = "menux-test-${each.key}"
  sqs_managed_sse_enabled = true

  redrive_policy = jsonencode({
    deadLetterTargetArn = aws_sqs_queue.dlq[each.key].arn
    maxReceiveCount     = 5
  })
}
```

Also set each main queue's visibility timeout longer than its slowest handler. Take names and values from `SqsOptions`, so that code and Terraform match.

## Service checklist

- **DynamoDB:** on-demand, PITR, encryption; keys-only `TenantIndex` and sparse `WorkIndex` on every table, `GSI1` where the table definition has it; TTL on `ttl`; no Streams.
- **S3:** Block Public Access, versioning, encryption, TLS-only policy, read only through CloudFront Origin Access Control. Manifest writers need `s3:GetObject` as well as `s3:PutObject`, because `If-Match` requires both.
- **Media uploads:** presigned `POST` in AWS (T10, approved); presigned `PUT` stays local. CORS allows only the admin hostname, never `*`.
- **IAM:** least privilege per task role. Only the purge/export role may query `TenantIndex`. Tenant-scoped `LeadingKeys` policies (T1) are planned as a gate before any real pilot tenant.
- **Network (test):** Fargate in public subnets with tight security groups, no NAT Gateway, gateway endpoints for S3 and DynamoDB, single-AZ RDS. These are cost deviations, not the production design (doc 04 §5.1).
- **Worker size:** at least 1 GiB, because image processing peaked at 535 MiB (doc 09 §4.4).
- **Alarms:** DLQ depth > 0, oldest message age, unsent outbox age, stuck jobs, 5xx. Follow doc 06 §5.1: inspect before redrive, never purge a DLQ blindly.
- **CI:** pin actions by commit SHA and keep `permissions` minimal. The current workflow has no cloud credentials, and none should be added before the AWS phase.

## Local stack

Run `docker compose up -d` from the repository root, with `.env` copied from `.env.example`. Services: PostgreSQL, DynamoDB Local (on a volume), LocalStack (S3 kept on a volume, SQS not), Keycloak, Mailpit, Aspire Dashboard.

- Keep ports on `127.0.0.1`, image versions pinned, credentials fake and data synthetic.
- Keep LocalStack at 4.14.0: later images need an auth token. Record any version change in `docs/architecture/versions.md`.
- The worker creates local tables, buckets and queues when it starts; restart it after restarting LocalStack.
- Sample restaurant: `node infrastructure/local/demo-data/seed.mjs` (see `src/frontend/README.md`).
- An emulator result isn't proof of AWS behaviour. Record such checks as "pending AWS".

## Common mistakes

| Mistake | Instead |
|---|---|
| Running `terraform plan` "because it changes nothing" | It calls AWS; use `validate` |
| Hard-coding `us-east-1` or `me-central-1` for the app | Region variable |
| Creating something in the console to save time | Terraform only |
| Adding NAT, FIFO queues, Streams, EventBridge or SNS | Not in the accepted design; propose it first |
| Running `destroy` in `bootstrap` | Only ever in `test` |
