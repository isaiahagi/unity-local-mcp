"""Minimal HTTP clients for the local model servers.

Ollama uses its native /api/chat endpoint so the context length can be set per
request. LM Studio (and anything else OpenAI-compatible) uses /chat/completions.
Both can stream, so text appears while a slow machine is still generating it.
"""

from __future__ import annotations

import contextlib
import http.client
import json
import urllib.error
import urllib.request
from collections.abc import Callable, Iterator
from dataclasses import dataclass, field
from typing import Any

# Model servers are local or on the LAN, so never route requests through a proxy.
_OPENER = urllib.request.build_opener(urllib.request.ProxyHandler({}))

OnText = Callable[[str], None]
"""Receives each piece of reply text as the model produces it."""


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

    @contextlib.contextmanager
    def _response(
        self, path: str, payload: dict[str, Any] | None = None, timeout: float | None = None
    ) -> Iterator[http.client.HTTPResponse]:
        """Open a request. Failures while connecting or reading become ProviderError."""
        url = self.url + path
        headers = {"Content-Type": "application/json"}
        if self.api_key:
            headers["Authorization"] = f"Bearer {self.api_key}"
        data = None if payload is None else json.dumps(payload).encode("utf-8")
        request = urllib.request.Request(url, data=data, headers=headers)
        try:
            with _OPENER.open(request, timeout=timeout or self.timeout) as response:
                yield response
        except urllib.error.HTTPError as error:
            body = error.read().decode("utf-8", errors="replace")[:500]
            raise ProviderError(f"{self.name} returned HTTP {error.code}: {body}") from None
        except TimeoutError:
            raise ProviderError(f"{self.name} did not reply in time. Try a smaller model or a longer --timeout.") from None
        except urllib.error.URLError as error:
            raise ProviderError(f"Cannot reach {self.name} at {self.url} ({error.reason}). Is it running?") from None
        except (OSError, ValueError, http.client.HTTPException) as error:
            raise ProviderError(f"{self.name} sent an unusable reply: {error}") from None

    def _request(self, path: str, payload: dict[str, Any] | None = None, timeout: float | None = None) -> Any:
        with self._response(path, payload, timeout) as response:
            return json.load(response)

    def _cut_off(self) -> ProviderError:
        return ProviderError(f"{self.name} stopped before finishing its reply. Try again.")

    def list_models(self, timeout: float = 10.0) -> list[str]:
        raise NotImplementedError

    def supports_tools(self, model: str, timeout: float = 10.0) -> bool | None:
        """Whether the model can call tools, or None when the server cannot say."""
        return None

    def chat(
        self,
        model: str,
        messages: list[dict[str, Any]],
        tools: list[dict[str, Any]],
        on_text: OnText | None = None,
    ) -> Reply:
        """Ask for the next assistant message. Passing on_text streams the reply."""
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

    def chat(
        self,
        model: str,
        messages: list[dict[str, Any]],
        tools: list[dict[str, Any]],
        on_text: OnText | None = None,
    ) -> Reply:
        payload: dict[str, Any] = {
            "model": model,
            "messages": messages,
            "tools": tools,
            "stream": on_text is not None,
            "options": {"num_ctx": self.num_ctx},
        }
        if self.think is not None:
            payload["think"] = self.think
        if on_text is None:
            message = self._request("/api/chat", payload).get("message") or {}
        else:
            message = self._stream(payload, on_text)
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

    def _stream(self, payload: dict[str, Any], on_text: OnText) -> dict[str, Any]:
        """Join the one-JSON-object-per-line chunks into a single message."""
        content: list[str] = []
        thinking: list[str] = []
        tool_calls: list[dict[str, Any]] = []
        done = False
        with self._response("/api/chat", payload) as response:
            for line in response:
                if not line.strip():
                    continue
                chunk = json.loads(line)
                if chunk.get("error"):
                    raise ProviderError(f"{self.name}: {chunk['error']}")
                part = chunk.get("message") or {}
                if part.get("content"):
                    content.append(part["content"])
                    on_text(part["content"])
                if part.get("thinking"):
                    thinking.append(part["thinking"])
                tool_calls.extend(part.get("tool_calls") or [])
                if chunk.get("done"):
                    done = True
                    break
        if not done:
            raise self._cut_off()
        return {"content": "".join(content), "thinking": "".join(thinking), "tool_calls": tool_calls}

    def tool_result(self, call: ToolCall, content: str) -> dict[str, Any]:
        return {"role": "tool", "tool_name": call.name, "content": content}


class LMStudioProvider(Provider):
    name = "LM Studio"
    default_url = "http://127.0.0.1:1234/v1"

    def list_models(self, timeout: float = 10.0) -> list[str]:
        data = self._request("/models", timeout=timeout)
        return [m["id"] for m in data.get("data", []) if "embed" not in m["id"].lower()]

    def chat(
        self,
        model: str,
        messages: list[dict[str, Any]],
        tools: list[dict[str, Any]],
        on_text: OnText | None = None,
    ) -> Reply:
        payload = {"model": model, "messages": messages, "tools": tools, "stream": on_text is not None}
        if on_text is None:
            data = self._request("/chat/completions", payload)
            try:
                message = data["choices"][0]["message"]
            except (KeyError, IndexError, TypeError):
                raise ProviderError(f"{self.name} reply had no message: {json.dumps(data)[:500]}") from None
        else:
            message = self._stream(payload, on_text)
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

    def _stream(self, payload: dict[str, Any], on_text: OnText) -> dict[str, Any]:
        """Join server-sent events into a single message.

        Tool calls arrive in pieces: the name once, then the argument text in
        fragments, matched to their call by index.
        """
        content: list[str] = []
        calls: dict[int, dict[str, Any]] = {}
        done = False
        with self._response("/chat/completions", payload) as response:
            for line in response:
                line = line.strip()
                if not line.startswith(b"data:"):
                    continue  # blank separators and comments
                data = line[len(b"data:") :].strip()
                if data == b"[DONE]":
                    done = True
                    break
                chunk = json.loads(data)
                if chunk.get("error"):
                    raise ProviderError(f"{self.name}: {json.dumps(chunk['error'])[:500]}")
                for choice in chunk.get("choices") or []:
                    delta = choice.get("delta") or {}
                    if delta.get("content"):
                        content.append(delta["content"])
                        on_text(delta["content"])
                    for part in delta.get("tool_calls") or []:
                        index = part.get("index")
                        if index is None:  # some servers omit it: a new id starts a new call
                            index = len(calls) if part.get("id") or not calls else max(calls)
                        call = calls.setdefault(index, {"id": "", "function": {"name": "", "arguments": ""}})
                        if part.get("id"):
                            call["id"] = part["id"]
                        function = part.get("function") or {}
                        if function.get("name"):
                            call["function"]["name"] = function["name"]
                        arguments = function.get("arguments")
                        if isinstance(arguments, str):
                            call["function"]["arguments"] += arguments
                        elif arguments is not None:
                            call["function"]["arguments"] = arguments
                    if choice.get("finish_reason"):
                        done = True
        if not done:
            raise self._cut_off()
        return {"content": "".join(content), "tool_calls": [calls[i] for i in sorted(calls)]}

    def tool_result(self, call: ToolCall, content: str) -> dict[str, Any]:
        return {"role": "tool", "tool_call_id": call.id, "content": content}


PROVIDERS: dict[str, type[Provider]] = {"ollama": OllamaProvider, "lmstudio": LMStudioProvider}
