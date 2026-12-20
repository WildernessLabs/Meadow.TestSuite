#!/bin/sh
# Creates the dynamic-security database (with the admin account the LocalCloud server
# uses) on first start, then runs the broker.
set -e

DYNSEC=/mosquitto/data/dynamic-security.json
if [ ! -f "$DYNSEC" ]; then
  echo "Initialising dynamic security with admin user '$MQTT_ADMIN_USER'"
  mosquitto_ctrl dynsec init "$DYNSEC" "$MQTT_ADMIN_USER" "$MQTT_ADMIN_PASSWORD"
  chown mosquitto:mosquitto "$DYNSEC" 2>/dev/null || true
fi

exec /usr/sbin/mosquitto -c /mosquitto/config/mosquitto.conf
