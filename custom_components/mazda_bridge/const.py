"""Normalized transport constants; no Mazda API knowledge."""

DOMAIN = "mazda_bridge"
PREFIX = "mazda/v1"
CONF_BRIDGE_ID = "bridge_id"
MANIFEST_TIMEOUT = 10
COMMAND_TIMEOUT = 120
PLATFORMS = [
    "sensor",
    "binary_sensor",
    "lock",
    "climate",
    "number",
    "button",
    "device_tracker",
]
COMMANDS = {
    "refresh",
    "lock",
    "unlock",
    "climate/start",
    "climate/stop",
    "charging/start",
    "charging/stop",
    "charge-limit",
}
