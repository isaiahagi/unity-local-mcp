"""Minimal HTTP clients for the local model servers.

Ollama uses its native /api/chat endpoint so the context length can be set per
request. LM Studio (and anything else OpenAI-compatible) uses /chat/completions.
"""

from __future__ import annotations

import json
import urllib.error
import urllib.request
from dataclasses import dataclass, field
from typing import Any

# Model servers are local or on the LAN, so never route requests through a proxy.
_OPENER = urllib.request.build_opener(urllib.request.ProxyHandler({}))


class ProviderError(Exception):
    """The model server could not be used."""


@dataclass
class ToolCall:
    id: str
    name: str
    arguments: dict[str, Any] = field(default_factory=dict)
    error: str | None = None


@dataclass
class Reply:
    content: str
    tool_calls: list[ToolCall]
    message: dict[str, Any]
    """The assistant message to append to the history."""


def _parse_arguments(raw: Any) -> tuple[dict[str, Any], str | None]:
    if raw in (None, ""):
        return {}, None
    if isinstance(raw, str):
        try:
            raw = json.loads(raw)
        except ValueError:
            return {}, "The tool arguments were not valid JSON. Call the tool again with a JSON object."
    if not isinstance(raw, dict):
        return {}, "The tool arguments must be a JSON object."
    return raw, None


class Provider:
    name = ""
    default_url = ""

    def __init__(self, url: str | None = None, *, api_key: str | None = None, timeout: float = 600.0) -> None:
        self.url = (url or self.default_url).rstrip("/")
        self.api_key = api_key
        self.timeout = timeout

    def _request(self, path: str, payload: dict[str, Any] | None = None, timeout: float | None = None) -> Any:
        url = self.url + path
        headers = {"Content-Type": "application/json"}
        if self.api_key:
            headers["Authorization"] = f"Bearer {self.api_key}"
        data = None if payload is None else json.dumps(payload).encode("utf-8")
        request = urllib.request.Request(url, data=data, headers=headers)
        try:
            with _OPENER.open(request, timeout=timeout or self.timeout) as response:
                return json.load(response)
        except urllib.error.HTTPError as error:
            body = error.read().decode("utf-8", errors="replace")[:500]
            raise ProviderError(f"{self.name} returned HTTP {error.code}: {body}") from None
        except TimeoutError:
            raise ProviderError(f"{self.name} did not reply in time. Try a smaller model.") from None
        except urllib.error.URLError as error:
            raise ProviderError(f"Cannot reach {self.name} at {self.url} ({error.reason}). Is it running?") from None
        except (OSError, ValueError) as error:
            raise ProviderError(f"{self.name} sent an unusable reply: {error}") from None

    def list_models(self, timeout: float = 10.0) -> list[str]:
        raise NotImplementedError

    def supports_tools(self, model: str, timeout: float = 10.0) -> bool | None:
        """Whether the model can call tools, or None when the server cannot say."""
        return None

    def chat(self, model: str, messages: list[dict[str, Any]], tools: list[dict[str, Any]]) -> Reply:
        raise NotImplementedError

    def tool_result(self, call: ToolCall, content: str) -> dict[str, Any]:
        raise NotImplementedError


class OllamaProvider(Provider):
    name = "Ollama"
    default_url = "http://127.0.0.1:11434"

    def __init__(self, url: str | None = None, *, num_ctx: int = 8192, think: bool | None = None, **kwargs: Any) -> None:
        super().__init__(url, **kwargs)
        self.num_ctx = num_ctx
        self.think = think

    def list_models(self, timeout: float = 10.0) -> list[str]:
        data = self._request("/api/tags", timeout=timeout)
        return [m["name"] for m in data.get("models", [])]

    def supports_tools(self, model: str, timeout: float = 10.0) -> bool | None:
        try:
            data = self._request("/api/show", {"model": model}, timeout=timeout)
        except ProviderError:
            return None  # the chat request will report what is wrong
        capabilities = data.get("capabilities")
        return None if capabilities is None else "tools" in capabilities

    def chat(self, model: str, messages: list[dict[str, Any]], tools: list[dict[str, Any]]) -> Reply:
        payload: dict[str, Any] = {
            "model": model,
            "messages": messages,
            "tools": tools,
            "stream": False,
            "options": {"num_ctx": self.num_ctx},
        }
        if self.think is not None:
            payload["think"] = self.think
        data = self._request("/api/chat", payload)
        message = data.get("message") or {}
        calls = []
        for index, raw in enumerate(message.get("tool_calls") or []):
            function = raw.get("function") or {}
            arguments, error = _parse_arguments(function.get("arguments"))
            calls.append(ToolCall(str(raw.get("id") or f"call_{index}"), str(function.get("name", "")), arguments, error))
        history = {"role": "assistant", "content": message.get("content") or ""}
        for key in ("thinking", "tool_calls"):
            if message.get(key):
                history[key] = message[key]
        return Reply(history["content"], calls, history)

    def tool_result(self, call: ToolCall, content: str) -> dict[str, Any]:
        return {"role": "tool", "tool_name": call.name, "content": content}


class LMStudioProvider(Provider):
    name = "LM Studio"
    default_url = "http://127.0.0.1:1234/v1"

    def list_models(self, timeout: float = 10.0) -> list[str]:
        data = self._request("/models", timeout=timeout)
        return [m["id"] for m in data.get("data", []) if "embed" not in m["id"].lower()]

    def chat(self, model: str, messages: list[dict[str, Any]], tools: list[dict[str, Any]]) -> Reply:
        data = self._request(
            "/chat/completions",
            {"model": model, "messages": messages, "tools": tools, "stream": False},
        )
        try:
            message = data["choices"][0]["message"]
        except (KeyError, IndexError, TypeError):
            raise ProviderError(f"{self.name} reply had no message: {json.dumps(data)[:500]}") from None
        calls = []
        raw_calls = []
        for index, raw in enumerate(message.get("tool_calls") or []):
            function = raw.get("function") or {}
            arguments, error = _parse_arguments(function.get("arguments"))
            call_id = str(raw.get("id") or f"call_{index}")
            calls.append(ToolCall(call_id, str(function.get("name", "")), arguments, error))
            raw_calls.append(
                {
                    "id": call_id,
                    "type": "function",
                    "function": {
                        "name": function.get("name", ""),
                        # Re-serialised so a malformed string never poisons the history.
                        "arguments": json.dumps(arguments),
                    },
                }
            )
        history: dict[str, Any] = {"role": "assistant", "content": message.get("content") or ""}
        if raw_calls:
            history["tool_calls"] = raw_calls
        return Reply(history["content"], calls, history)

    def tool_result(self, call: ToolCall, content: str) -> dict[str, Any]:
        return {"role": "tool", "tool_call_id": call.id, "content": content}


PROVIDERS: dict[str, type[Provider]] = {"ollama": OllamaProvider, "lmstudio": LMStudioProvider}
