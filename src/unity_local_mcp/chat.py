"""A terminal chat that connects a local model to the Unity tools.

Ollama does not host MCP servers itself, so this module is the MCP host: it hands
the server's tools to the model, runs the calls the model asks for (after asking
you), and feeds the results back.
"""

from __future__ import annotations

import functools
import json
import re
import time
from collections.abc import Callable
from typing import Any

import anyio
from mcp.client import Client
from mcp.server.mcpserver import MCPServer

from .providers import Provider, ProviderError, ToolCall
from .server import DEFAULT_MAX_CHARS

SYSTEM_PROMPT = (
    "You control the user's open Unity Editor through tools. "
    "Use the tools to do what the user asks instead of describing how. "
    "Inspect before you change things and never invent object paths. "
    "Only report success when a tool result confirms it. "
    "When finished, answer with a short summary of what changed."
)
DECLINED = "The user declined this action. Do not try it again; ask what they want instead."
_THINK_BLOCK = re.compile(r"<think>.*?</think>", re.DOTALL)

Approve = Callable[[ToolCall], bool]
Output = Callable[[str], None]


def to_function_tools(mcp_tools: list[Any]) -> list[dict[str, Any]]:
    """Convert MCP tool definitions to the format both model servers accept."""
    return [
        {
            "type": "function",
            "function": {"name": t.name, "description": t.description or "", "parameters": t.input_schema},
        }
        for t in mcp_tools
    ]


def context_limits(num_ctx: int) -> tuple[int, int]:
    """Characters allowed for one tool result and for the history, given a context length.

    Assumes about three characters per token and sets aside 2500 tokens for the
    tool definitions and the reply.
    """
    return min(DEFAULT_MAX_CHARS, max(1500, num_ctx // 2)), max(3000, (num_ctx - 2500) * 3)


def trim_history(messages: list[dict[str, Any]], budget: int, keep_results: int = 4) -> None:
    """Keep the history inside the model's context, in place.

    Old tool results are blanked first, then whole old turns are dropped, then all
    but the newest result. The system prompt and the latest user turn always stay.
    """

    def size() -> int:
        return sum(len(json.dumps(m, ensure_ascii=False)) for m in messages)

    def blank_results(keep: int) -> None:
        results = [m for m in messages if m.get("role") == "tool"]
        for message in results[: max(len(results) - keep, 0)]:
            message["content"] = "(older result removed to save context)"

    if size() <= budget:
        return
    blank_results(keep_results)
    while size() > budget:
        turns = [i for i, m in enumerate(messages) if m.get("role") == "user"]
        if len(turns) < 2:
            break
        del messages[turns[0] : turns[1]]
    if size() > budget:
        blank_results(1)


def _short(text: str, limit: int = 160) -> str:
    text = " ".join(text.split())
    return text if len(text) <= limit else text[: limit - 3] + "..."


def describe(call: ToolCall) -> str:
    arguments = " ".join(
        f"{key}={_short(str(value), 60)}" for key, value in call.arguments.items() if value not in ("", None)
    )
    return f"{call.name} {arguments}".rstrip()


class VisibleText:
    """Shows streamed text while hiding <think> blocks, even when a tag is split between pieces."""

    OPEN = "<think>"
    CLOSE = "</think>"

    def __init__(self, write: Output) -> None:
        self.write = write
        self.shown = False
        self._pending = ""
        self._thinking = False

    def feed(self, piece: str) -> None:
        self._pending += piece
        while True:
            tag = self.CLOSE if self._thinking else self.OPEN
            found = self._pending.find(tag)
            if found < 0:
                break
            if not self._thinking:
                self._emit(self._pending[:found])
            self._pending = self._pending[found + len(tag) :]
            self._thinking = not self._thinking
        # Hold back an ending that could be the start of the next tag.
        held = next((n for n in range(len(tag) - 1, 0, -1) if self._pending.endswith(tag[:n])), 0)
        ready = self._pending[: len(self._pending) - held]
        self._pending = self._pending[len(ready) :]
        if not self._thinking:
            self._emit(ready)

    def close(self) -> None:
        """Show anything held back and end the line."""
        if not self._thinking:
            self._emit(self._pending)
        self._pending = ""
        if self.shown:
            self.write("\n")

    def _emit(self, text: str) -> None:
        if not self.shown:
            text = text.lstrip()
        if text:
            self.shown = True
            self.write(text)


class Session:
    def __init__(
        self,
        client: Client,
        provider: Provider,
        model: str,
        *,
        approve: Approve,
        output: Output = print,
        stream: Output | None = None,
        max_steps: int = 12,
        history_budget: int = 20000,
    ) -> None:
        """output prints whole lines. stream, if given, writes reply text as it arrives."""
        self.client = client
        self.provider = provider
        self.model = model
        self.approve = approve
        self.output = output
        self.stream = stream
        self.answer_shown = False
        self.max_steps = max_steps
        self.history_budget = history_budget
        self.tools: list[dict[str, Any]] = []
        self.read_only_tools: set[str] = set()
        self.known_tools: set[str] = set()
        self.reset()

    def reset(self) -> None:
        self.messages: list[dict[str, Any]] = [{"role": "system", "content": SYSTEM_PROMPT}]

    async def load_tools(self) -> None:
        listed = (await self.client.list_tools()).tools
        self.tools = to_function_tools(listed)
        self.known_tools = {t.name for t in listed}
        self.read_only_tools = {t.name for t in listed if t.annotations and t.annotations.read_only_hint}

    async def ask(self, prompt: str) -> str:
        """Run one user turn, including any tool calls, and return the final answer.

        answer_shown tells the caller whether that answer was already streamed.
        """
        self.messages.append({"role": "user", "content": prompt})
        self.answer_shown = False
        for _ in range(self.max_steps):
            trim_history(self.messages, self.history_budget)
            # Without a GPU one step can take minutes, so say what is happening.
            self.output("  .. waiting for the model")
            started = time.monotonic()
            visible = VisibleText(self.stream) if self.stream else None
            try:
                reply = await anyio.to_thread.run_sync(
                    functools.partial(
                        self.provider.chat,
                        self.model,
                        list(self.messages),
                        self.tools,
                        on_text=visible.feed if visible else None,
                    )
                )
            finally:
                if visible:
                    visible.close()
            self.output(f"  .. replied in {time.monotonic() - started:.0f}s")
            self.messages.append(reply.message)
            text = _THINK_BLOCK.sub("", reply.content).strip()
            streamed = bool(visible and visible.shown)
            if not reply.tool_calls:
                self.answer_shown = streamed
                return text or "(the model returned an empty reply)"
            if text and not streamed:
                self.output(text)
            for call in reply.tool_calls:
                result = await self._run(call)
                self.messages.append(self.provider.tool_result(call, result))
        return f"(stopped after {self.max_steps} model steps. Say 'continue' to keep going.)"

    async def _run(self, call: ToolCall) -> str:
        self.output(f"  -> {describe(call)}")
        if call.error:
            self.output(f"     error: {call.error}")
            return call.error
        if call.name not in self.known_tools:
            result = f"There is no tool named '{call.name}'. Available: {', '.join(sorted(self.known_tools))}."
            self.output("     error: unknown tool")
            return result
        if call.name not in self.read_only_tools and not self.approve(call):
            self.output("     declined")
            return DECLINED
        response = await self.client.call_tool(call.name, call.arguments)
        result = "\n".join(block.text for block in response.content if block.type == "text") or "(no output)"
        self.output(f"     {'error' if response.is_error else 'ok'}: {_short(result)}")
        return result


class Approver:
    """Asks before any tool that changes the project."""

    def __init__(self, auto: bool = False, read: Callable[[str], str] = input) -> None:
        self.auto = auto
        self.read = read
        self.always: set[str] = set()

    def __call__(self, call: ToolCall) -> bool:
        if self.auto or call.name in self.always:
            return True
        if call.name == "write_script":
            print(f"--- {call.arguments.get('path', '?')} ---")
            print(call.arguments.get("contents", ""))
            print("--- end of file ---")
        try:
            answer = self.read(f"     Allow {call.name}? [y]es / [N]o / [a]lways for this tool: ")
        except EOFError:
            return False
        answer = answer.strip().lower()
        if answer in ("a", "always"):
            self.always.add(call.name)
            return True
        return answer in ("y", "yes")


def split_by_tool_support(provider: Provider, models: list[str]) -> tuple[list[str], list[str]]:
    """Models that may call tools, and models that definitely cannot."""
    without = [name for name in models if provider.supports_tools(name) is False]
    return [name for name in models if name not in without], without


def choose_model(provider: Provider, requested: str | None, read: Callable[[str], str] = input) -> str:
    if requested:
        if provider.supports_tools(requested) is False:
            capable, _ = split_by_tool_support(provider, provider.list_models())
            hint = f" Try one of: {', '.join(capable)}." if capable else ""
            raise ProviderError(f"{requested} cannot call tools, so it cannot control Unity.{hint}")
        return requested
    installed = provider.list_models()
    if not installed:
        raise ProviderError(f"{provider.name} has no models. Download one first.")
    models, without = split_by_tool_support(provider, installed)
    if not models:
        raise ProviderError(
            f"None of your {provider.name} models can call tools. Download one that can, such as qwen3:4b-instruct."
        )
    if len(models) == 1:
        return models[0]
    print(f"{provider.name} models:")
    for number, name in enumerate(models, 1):
        print(f"  {number}. {name}")
    if without:
        print(f"  (not shown, no tool support: {', '.join(without)})")
    try:
        answer = read("Pick a number: ").strip()
        index = int(answer) - 1
        if index < 0:
            raise ValueError
        return models[index]
    except (EOFError, ValueError, IndexError):
        raise ProviderError("No model selected. Pass one with --model.") from None


def _write(text: str) -> None:
    print(text, end="", flush=True)


async def run_chat(
    server: MCPServer,
    provider: Provider,
    model: str,
    *,
    prompt: str | None = None,
    auto_approve: bool = False,
    max_steps: int = 12,
    history_budget: int = 20000,
    stream: bool = True,
) -> int:
    async with Client(server) as client:
        session = Session(
            client,
            provider,
            model,
            approve=Approver(auto_approve),
            stream=_write if stream else None,
            max_steps=max_steps,
            history_budget=history_budget,
        )
        await session.load_tools()

        if prompt is not None:
            try:
                answer = await session.ask(prompt)
            except ProviderError as error:
                print(f"error: {error}")
                return 1
            if not session.answer_shown:
                print(answer)
            return 0

        print(f"{provider.name} / {model} with {len(session.tools)} Unity tools.")
        status = await client.call_tool("get_editor_state", {}) if "get_editor_state" in session.known_tools else None
        if status is not None:
            text = " ".join(block.text for block in status.content if block.type == "text")
            print(f"Unity: {_short(text, 300)}")
        print("Type a request. /reset clears the conversation, /exit quits.")

        while True:
            try:
                line = input("\nyou> ").strip()
            except (EOFError, KeyboardInterrupt):
                print()
                return 0
            if not line:
                continue
            if line in ("/exit", "/quit"):
                return 0
            if line == "/reset":
                session.reset()
                print("Conversation cleared.")
                continue
            try:
                answer = await session.ask(line)
            except ProviderError as error:
                print(f"error: {error}")
                continue
            if not session.answer_shown:
                print(f"\n{answer}")
