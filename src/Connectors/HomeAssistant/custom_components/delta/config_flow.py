"""Pairing Home Assistant with Delta: its address and a one-time code from Delta's website."""

from __future__ import annotations

from collections.abc import Mapping
from typing import Any

import voluptuous as vol

from homeassistant.config_entries import ConfigFlow, ConfigFlowResult
from homeassistant.helpers.aiohttp_client import async_get_clientsession

from .api import DeltaAuthError, DeltaClient, DeltaError
from .const import CONF_CODE, CONF_TOKEN, CONF_URL, DOMAIN


class DeltaConfigFlow(ConfigFlow, domain=DOMAIN):
    VERSION = 1

    async def async_step_user(self, user_input: dict[str, Any] | None = None) -> ConfigFlowResult:
        errors: dict[str, str] = {}
        if user_input is not None:
            url = user_input[CONF_URL].strip().rstrip("/")
            token, error = await self._pair(url, user_input[CONF_CODE])
            if token:
                await self.async_set_unique_id(DOMAIN)
                self._abort_if_unique_id_configured()
                return self.async_create_entry(title="Delta", data={CONF_URL: url, CONF_TOKEN: token})
            errors["base"] = error
        return self.async_show_form(
            step_id="user",
            data_schema=vol.Schema(
                {
                    # No address of its own: what was typed, else empty (like http://192.168.1.20:5180).
                    vol.Required(CONF_URL, description={"suggested_value": (user_input or {}).get(CONF_URL)}): str,
                    vol.Required(CONF_CODE): str,
                }
            ),
            errors=errors,
        )

    async def async_step_reauth(self, entry_data: Mapping[str, Any]) -> ConfigFlowResult:
        """Delta stopped accepting the token (removed on the website): pair again with a new code."""
        return await self.async_step_reauth_confirm()

    async def async_step_reauth_confirm(self, user_input: dict[str, Any] | None = None) -> ConfigFlowResult:
        errors: dict[str, str] = {}
        entry = self._get_reauth_entry()
        if user_input is not None:
            token, error = await self._pair(entry.data[CONF_URL], user_input[CONF_CODE])
            if token:
                return self.async_update_reload_and_abort(entry, data={**entry.data, CONF_TOKEN: token})
            errors["base"] = error
        return self.async_show_form(
            step_id="reauth_confirm", data_schema=vol.Schema({vol.Required(CONF_CODE): str}), errors=errors
        )

    async def _pair(self, url: str, code: str) -> tuple[str | None, str]:
        try:
            return await DeltaClient(async_get_clientsession(self.hass), url).pair(code), ""
        except DeltaAuthError:
            return None, "invalid_code"
        except DeltaError:
            return None, "cannot_connect"
