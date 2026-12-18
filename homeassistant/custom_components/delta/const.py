"""Constants for the Delta integration."""

DOMAIN = "delta"

CONF_URL = "url"
CONF_CODE = "code"
CONF_TOKEN = "token"

# What Delta records as the source of a question, and the device kind it pairs as.
SOURCE = "assist"
DEVICE_KIND = "homeassistant"
DEVICE_NAME = "Home Assistant"

# Delta can take a while on a question that needs several tools.
ASK_TIMEOUT = 90
