#!/bin/sh
# Run on a disposable Linux VM with Docker/Compose installed.
# Usage: TEST_HOST=<private-vm-address> ./prepare-vm.sh <source-checkout> <new-test-directory>
set -eu
source_dir=$(realpath "$1")
test_dir=$(realpath -m "$2")
case "$test_dir/" in "$source_dir/"*) echo 'Test directory must be outside the source tree' >&2; exit 1;; esac
if [ -e "$test_dir" ]; then echo 'Use a new empty test directory' >&2; exit 1; fi
harness_dir=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
mkdir -p "$test_dir/source" "$test_dir/harness"
tar -C "$source_dir" --exclude=.git --exclude=.env --exclude='*.env' --exclude='*.pem' --exclude='*.key' --exclude='*/bin' --exclude='*/obj' \
    --exclude='*/data' --exclude='*/secrets' --exclude=encryption.txt --exclude=.htpasswd \
    --exclude=weather.ini --exclude=secrets.json --exclude=credentials.json \
    -cf - . | tar -C "$test_dir/source" -xf -
for file in Dockerfile.logger Dockerfile.web Dockerfile.real entrypoint.sh settings.json Caddyfile mock-tesla.py e2e.py; do
    cp "$harness_dir/$file" "$test_dir/harness/$file"
done
cp "$harness_dir/compose.yaml" "$test_dir/compose.yaml"
printf 'TEST_HOST=%s\n' "${TEST_HOST:-127.0.0.1}" > "$test_dir/.env"
cd "$test_dir"
openssl req -x509 -newkey rsa:2048 -nodes -keyout harness/mock-tesla.key -out harness/mock-tesla.crt -days 7 \
    -subj /CN=local-fleet-test \
    -addext subjectAltName=DNS:fleet-auth.prd.vn.cloud.tesla.com,DNS:fleet-api.prd.eu.vn.cloud.tesla.com,DNS:auth.tesla.com
chmod 600 harness/mock-tesla.key
docker compose build
docker compose up -d
TEST_HOST=${TEST_HOST:-127.0.0.1} python3 harness/e2e.py
