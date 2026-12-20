"""Delta as a conversation agent: what's said to Assist goes to Delta, and its reply is spoken."""

from __future__ import annotations

from homeassistant.components import conversation
from homeassistant.components.intent import async_device_supports_timers
from homeassistant.const import MATCH_ALL
from homeassistant.core import HomeAssistant
from homeassistant.helpers import area_registry as ar
from homeassistant.helpers import device_registry as dr
from homeassistant.helpers import entity_registry as er
from homeassistant.helpers import intent
from homeassistant.helpers.device_registry import DeviceEntryType, DeviceInfo
from homeassistant.helpers.entity_platform import AddConfigEntryEntitiesCallback

from . import DeltaConfigEntry
from .api import DeltaAuthError, DeltaError
from .const import DOMAIN

# Timers are the voice device's own: it counts down and rings there, whoever set it, so Delta isn't asked.
TIMER_INTENTS = {
    intent.INTENT_START_TIMER,
    intent.INTENT_CANCEL_TIMER,
    intent.INTENT_CANCEL_ALL_TIMERS,
    intent.INTENT_INCREASE_TIMER,
    intent.INTENT_DECREASE_TIMER,
    intent.INTENT_PAUSE_TIMER,
    intent.INTENT_UNPAUSE_TIMER,
    intent.INTENT_TIMER_STATUS,
}


async def async_setup_entry(
    hass: HomeAssistant, entry: DeltaConfigEntry, async_add_entities: AddConfigEntryEntitiesCallback
) -> None:
    async_add_entities([DeltaConversationEntity(entry)])


class DeltaConversationEntity(conversation.ConversationEntity):
    """Hands each request to Delta, with the voice device and the room it was spoken in."""

    _attr_has_entity_name = True
    _attr_name = None
    _attr_supported_features = conversation.ConversationEntityFeature(0)

    def __init__(self, entry: DeltaConfigEntry) -> None:
        self._entry = entry
        self._attr_unique_id = entry.entry_id
        self._attr_device_info = DeviceInfo(
            identifiers={(DOMAIN, entry.entry_id)},
            name="Delta",
            manufacturer="Delta",
            model="Personal assistant",
            entry_type=DeviceEntryType.SERVICE,
        )

    @property
    def supported_languages(self) -> list[str] | str:
        return MATCH_ALL

    async def _async_handle_message(
        self, user_input: conversation.ConversationInput, chat_log: conversation.ChatLog
    ) -> conversation.ConversationResult:
        if (timer := await self._async_timer(user_input, chat_log)) is not None:
            return timer
        response = intent.IntentResponse(language=user_input.language)
        body, body_name = await _async_body(self.hass, user_input)
        try:
            reply = await self._entry.runtime_data.ask(
                user_input.text, _area_name(self.hass, user_input), body, body_name
            )
        except DeltaAuthError:
            self._entry.async_start_reauth(self.hass)
            response.async_set_error(
                intent.IntentResponseErrorCode.UNKNOWN,
                "Delta isn't paired with Home Assistant anymore. Pair it again under Settings, Devices and services, Delta.",
            )
            return conversation.ConversationResult(response=response, conversation_id=chat_log.conversation_id)
        except DeltaError:
            response.async_set_error(intent.IntentResponseErrorCode.UNKNOWN, "I can't reach Delta right now.")
            return conversation.ConversationResult(response=response, conversation_id=chat_log.conversation_id)

        reply = reply or "Done."
        chat_log.async_add_assistant_content_without_tools(
            conversation.AssistantContent(agent_id=user_input.agent_id, content=reply)
        )
        response.async_set_speech(reply)
        return conversation.ConversationResult(
            response=response,
            conversation_id=chat_log.conversation_id,
            # A question back ("Which lights?") keeps a voice device listening for the answer.
            continue_conversation=reply.rstrip().endswith("?"),
        )

    async def _async_timer(
        self, user_input: conversation.ConversationInput, chat_log: conversation.ChatLog
    ) -> conversation.ConversationResult | None:
        """A timer, kept by the voice device itself; None for anything else, or a device that has none."""
        if not user_input.device_id or not async_device_supports_timers(self.hass, user_input.device_id):
            return None
        response = await conversation.async_handle_intents(
            self.hass,
            user_input,
            chat_log,
            intent_filter=lambda result: result.intent.name not in TIMER_INTENTS,
        )
        if response is None:
            return None
        speech = response.speech.get("plain", {}).get("speech", "")
        chat_log.async_add_assistant_content_without_tools(
            conversation.AssistantContent(agent_id=user_input.agent_id, content=speech)
        )
        return conversation.ConversationResult(response=response, conversation_id=chat_log.conversation_id)


async def _async_body(
    hass: HomeAssistant, user_input: conversation.ConversationInput
) -> tuple[str | None, str | None]:
    """Which voice device this came from and its name, so Delta can tell them apart; from the app, which user's."""
    if satellite_id := getattr(user_input, "satellite_id", None):
        state = hass.states.get(satellite_id)
        return satellite_id, state.name if state else None
    if user_input.device_id:
        device = dr.async_get(hass).async_get(user_input.device_id)
        return user_input.device_id, (device.name_by_user or device.name) if device else None
    if user_input.context.user_id:
        user = await hass.auth.async_get_user(user_input.context.user_id)
        name = user.name if user else None
        return f"user.{user_input.context.user_id}", f"Home Assistant app ({name})" if name else "Home Assistant app"
    return None, None


def _area_name(hass: HomeAssistant, user_input: conversation.ConversationInput) -> str | None:
    """The area of the voice device (its satellite entity, or the device itself) the request came from, if it has one."""
    devices = dr.async_get(hass)
    area_id = None
    if satellite_id := getattr(user_input, "satellite_id", None):
        if entity := er.async_get(hass).async_get(satellite_id):
            area_id = entity.area_id
            if not area_id and entity.device_id and (device := devices.async_get(entity.device_id)):
                area_id = device.area_id
    if not area_id and user_input.device_id and (device := devices.async_get(user_input.device_id)):
        area_id = device.area_id
    if area_id and (area := ar.async_get(hass).async_get_area(area_id)):
        return area.name
    return None
