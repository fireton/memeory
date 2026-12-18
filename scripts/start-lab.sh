#!/bin/sh
set -eu
umask 077
mkdir -p .local
if [ ! -s .local/postgres-password ]; then
    openssl rand -hex 32 > .local/postgres-password
fi
docker compose up -d --wait postgres
