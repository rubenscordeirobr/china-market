#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
[ -f .env ] || { cp .env.example .env; echo ">> .env criado a partir de .env.example — revise as senhas"; }
docker compose --profile infra up -d
docker compose ps
echo "RabbitMQ: http://localhost:${RABBITMQ_MGMT_PORT:-15672}  Seq: http://localhost:${SEQ_UI_PORT:-8081}"
