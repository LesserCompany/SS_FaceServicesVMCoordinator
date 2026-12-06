#!/bin/bash

set -e

BASE_DIR="/home/claudiodenner2/deepface_service"

cd "$BASE_DIR"

#transformando metadados inseridos na vm em variavel de ambiente.
# export LETSPIC_SERVELESS_POSTGRES_AURORA_WRITER=$(curl -s \
#   -H "Metadata-Flavor: Google" \
#   "http://metadata.google.internal/computeMetadata/v1/instance/attributes/LETSPIC_SERVELESS_POSTGRES_AURORA_WRITER")

# export LETSPIC_SERVELESS_POSTGRES_AURORA_READER=$(curl -s \
#   -H "Metadata-Flavor: Google" \
#   "http://metadata.google.internal/computeMetadata/v1/instance/attributes/LETSPIC_SERVELESS_POSTGRES_AURORA_READER")

#deprecated
# export LETSPIC_SERVELESS_POSTGRES_AURORA_WRITER="$(/usr/bin/gcloud secrets versions access latest --secret=LETSPIC_SERVELESS_POSTGRES_AURORA_WRITER)"
#deprecated
# export LETSPIC_SERVELESS_POSTGRES_AURORA_READER="$(/usr/bin/gcloud secrets versions access latest --secret=LETSPIC_SERVELESS_POSTGRES_AURORA_READER)"

export LETSPIC_GCLOUD_SERVICE_ACCOUNT_JSON="$(/usr/bin/gcloud secrets versions access latest --secret=LETSPIC_GCLOUD_SERVICE_ACCOUNT_JSON)"
export LETSPIC_SERVELESS_POSTGRES_CLOUDSQL="$(/usr/bin/gcloud secrets versions access latest --secret=LETSPIC_SERVELESS_POSTGRES_CLOUDSQL)"


echo "Secrets carregados."


echo "====================================="
echo "Iniciando atualização"
date
echo "====================================="

# Para todos os containers em execução
docker stop $(docker ps -q) 2>/dev/null || true

# Remove todos os containers
docker rm $(docker ps -aq) 2>/dev/null || true

# Atualiza as imagens
docker compose pull

# Sobe os containers
docker compose up -d

# Remove imagens não utilizadas
docker image prune -f

echo "====================================="
echo "Atualização concluída"
date
echo "====================================="
