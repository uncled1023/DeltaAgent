"""A small client for Delta's API: pairing with a one-time code, and asking."""

from __future__ import annotations

import asyncio

import aiohttp

from .const import ASK_TIMEOUT, DEVICE_KIND, DEVICE_NAME, SOURCE


class DeltaError(Exception):
    """Delta couldn't be reached or answered with an error."""


class DeltaAuthError(DeltaError):
    """Delta refused the token or the pairing code."""


class DeltaClient:
    """Talks to Delta with this Home Assistant's own device token."""

    def __init__(self, session: aiohttp.ClientSession, url: str, token: str | None = None) -> None:
        self._session = session
        self._url = url.rstrip("/")
        self._token = token

    async def pair(self, code: str) -> str:
        """Trade a one-time code from Delta's website (Settings, Pair a new device) for a device token."""
        try:
            async with self._session.post(
                f"{self._url}/api/pair",
                json={"code": code.strip(), "name": DEVICE_NAME, "kind": DEVICE_KIND},
                timeout=aiohttp.ClientTimeout(total=15),
            ) as response:
                if response.status in (400, 401, 429):
                    raise DeltaAuthError(await _error(response))
                response.raise_for_status()
                body = await response.json()
        except (aiohttp.ClientError, asyncio.TimeoutError) as err:
            raise DeltaError(str(err)) from err
        token = body.get("token")
        if not token:
            raise DeltaAuthError("Delta didn't return a token")
        return token

    async def me(self) -> dict:
        """Who this token is (checks it still works)."""
        return await self._request("get", "/api/me", None, 15)

    async def ask(self, text: str, area: str | None, body: str | None = None, body_name: str | None = None) -> str:
        """Asks Delta. Its reply is written to be read aloud: a few short plain sentences.

        body is which voice device (or app user) this came from: Delta treats whoever asks there as a guest until its owner
        claims that one from a device of their own.
        """
        answer = await self._request(
            "post",
            "/api/ask",
            {"text": text, "source": SOURCE, "area": area, "body": body, "bodyName": body_name},
            ASK_TIMEOUT,
        )
        return (answer.get("reply") or "").strip()

    async def _request(self, method: str, path: str, json: dict | None, timeout: int) -> dict:
        try:
            async with self._session.request(
                method,
                f"{self._url}{path}",
                json=json,
                headers={"Authorization": f"Bearer {self._token}"},
                timeout=aiohttp.ClientTimeout(total=timeout),
            ) as response:
                if response.status == 401:
                    raise DeltaAuthError("Delta no longer accepts this Home Assistant's token")
                if response.status >= 400:
                    raise DeltaError(await _error(response))
                return await response.json()
        except (aiohttp.ClientError, asyncio.TimeoutError) as err:
            raise DeltaError(str(err) or type(err).__name__) from err


async def _error(response: aiohttp.ClientResponse) -> str:
    try:
        body = await response.json()
        return str(body.get("error") or f"HTTP {response.status}")
    except (aiohttp.ContentTypeError, ValueError):
        return f"HTTP {response.status}"
