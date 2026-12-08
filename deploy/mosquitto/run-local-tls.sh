#!/usr/bin/env bash
# Starts a real Mosquitto with TLS and a dedicated publisher account, in a temp dir.
# Throwaway CA/cert/password are generated here, live only in that dir, and are never committed.
# Prints the env vars FakeAiPublisher needs. Ctrl-C stops the broker.
set -euo pipefail
MOSQ="${MOSQUITTO_BIN:-$(command -v mosquitto || echo /opt/homebrew/opt/mosquitto/sbin/mosquitto)}"
MPASSWD="${MOSQUITTO_PASSWD_BIN:-$(command -v mosquitto_passwd || echo /opt/homebrew/opt/mosquitto/bin/mosquitto_passwd)}"
HERE="$(cd "$(dirname "$0")" && pwd)"
D="$(mktemp -d -t fakeai-mosq-XXXXXX)"; mkdir -p "$D/certs"
openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj "/CN=fake-test-ca" -keyout "$D/certs/ca.key" -out "$D/certs/ca.pem" 2>/dev/null
openssl req -newkey rsa:2048 -nodes -subj "/CN=localhost" -keyout "$D/certs/server.key" -out "$D/server.csr" 2>/dev/null
printf "subjectAltName=DNS:localhost,IP:127.0.0.1" > "$D/san.ext"
openssl x509 -req -in "$D/server.csr" -CA "$D/certs/ca.pem" -CAkey "$D/certs/ca.key" -CAcreateserial -days 1 -extfile "$D/san.ext" -out "$D/certs/server.pem" 2>/dev/null
PUBPASS="$(openssl rand -hex 12)"
SUBPASS="$(openssl rand -hex 12)"
"$MPASSWD" -b -c "$D/passwd" fake-ai-publisher "$PUBPASS" >/dev/null 2>&1   # mosquitto 2.1.4 prints "Adding password for user" on stdout, which would corrupt the export line below
"$MPASSWD" -b "$D/passwd" vms-consumer "$SUBPASS" >/dev/null 2>&1           # no -c: -c recreates the file and would delete the publisher
# Two accounts, each with exactly one direction. The consumer cannot publish an event and the
# publisher cannot read one back, so a test that passes cannot be passing by using the wrong account.
printf "user fake-ai-publisher\ntopic write eagleeyes/events/#\n\nuser vms-consumer\ntopic read eagleeyes/events/#\n" > "$D/acl"
chmod 600 "$D/acl" "$D/passwd" "$D/certs/ca.key" "$D/certs/server.key"
sed -e "s#@CERT_DIR@#$D/certs#" -e "s#@STATE_DIR@#$D#" "$HERE/mosquitto.conf.template" > "$D/mosquitto.conf"
echo "export FAKEAI_MQTT_USER=fake-ai-publisher FAKEAI_MQTT_PASSWORD=$PUBPASS FAKEAI_MQTT_CA_FILE=$D/certs/ca.pem EventBus__Username=vms-consumer EventBus__Password=$SUBPASS EventBus__CaFile=$D/certs/ca.pem"
echo "temp dir: $D" >&2
exec "$MOSQ" -c "$D/mosquitto.conf"
