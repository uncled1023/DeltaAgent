"""Delta as Home Assistant's conversation agent.

Assist (voice devices, the app's Assist button, the conversation API) sends what was said to Delta, the user's own
assistant on the home server, and speaks its reply. Delta controls the house through Home Assistant's own Assist tools,
so this integration holds no Home Assistant credentials of Delta's; it holds only its own revocable Delta device token,
from pairing with a one-time code on Delta's website.
"""

from __future__ import annotations

from homeassistant.config_entries import ConfigEntry
from homeassistant.const import Platform
from homeassistant.core import HomeAssistant
from homeassistant.exceptions import ConfigEntryAuthFailed, ConfigEntryNotReady
from homeassistant.helpers.aiohttp_client import async_get_clientsession

from .api import DeltaAuthError, DeltaClient, DeltaError
from .const import CONF_TOKEN, CONF_URL

PLATFORMS = [Platform.CONVERSATION]

type DeltaConfigEntry = ConfigEntry[DeltaClient]


async def async_setup_entry(hass: HomeAssistant, entry: DeltaConfigEntry) -> bool:
    client = DeltaClient(async_get_clientsession(hass), entry.data[CONF_URL], entry.data[CONF_TOKEN])
    try:
        await client.me()
    except DeltaAuthError as err:
        raise ConfigEntryAuthFailed(str(err)) from err
    except DeltaError as err:
        raise ConfigEntryNotReady(f"Delta isn't reachable: {err}") from err
    entry.runtime_data = client
    await hass.config_entries.async_forward_entry_setups(entry, PLATFORMS)
    return True


async def async_unload_entry(hass: HomeAssistant, entry: DeltaConfigEntry) -> bool:
    return await hass.config_entries.async_unload_platforms(entry, PLATFORMS)
