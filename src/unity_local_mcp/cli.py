"""Command line entry point: serve (default), chat, doctor and config."""

from __future__ import annotations

import argparse
import json
import os
import sys

import anyio

from . import REPOSITORY_URL, __version__
from .bridge import BridgeError, UnityBridge
from .providers import PROVIDERS, ProviderError
from .server import TOOLSETS, create_server, parse_toolsets

COMMANDS = ("serve", "chat", "doctor", "config")


def _env_flag(name: str) -> bool:
    return os.environ.get(name, "").strip().lower() in ("1", "true", "yes", "on")


def _add_server_options(parser: argparse.ArgumentParser) -> None:
    parser.add_argument(
        "--toolsets",
        default=os.environ.get("UNITY_MCP_TOOLSETS"),
        help=f"comma-separated subset of: {','.join(TOOLSETS)} (default: all)",
    )
    parser.add_argument(
        "--read-only",
        action="store_true",
        default=_env_flag("UNITY_MCP_READ_ONLY"),
        help="expose only tools that cannot change the project",
    )
    parser.add_argument("--project", help="Unity project name or path, when several editors are open")


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="unity-local-mcp",
        description="Connect local AI models to the Unity Editor.",
    )
    parser.add_argument("--version", action="version", version=f"%(prog)s {__version__}")
    commands = parser.add_subparsers(dest="command", required=True)

    serve = commands.add_parser("serve", help="run the MCP server over stdio (default; used by LM Studio)")
    _add_server_options(serve)

    chat = commands.add_parser("chat", help="chat with a local model that can use the Unity tools")
    _add_server_options(chat)
    chat.add_argument("--provider", choices=sorted(PROVIDERS), default="ollama")
    chat.add_argument("--model", help="model name (you are asked if omitted)")
    chat.add_argument("--url", help="model server URL")
    chat.add_argument("--api-key", default=os.environ.get("LM_API_TOKEN"), help="LM Studio API token, if enabled")
    chat.add_argument(
        "--num-ctx",
        type=int,
        default=8192,
        help="context length in tokens (default: 8192). Sent to Ollama; for LM Studio, match the app's setting",
    )
    chat.add_argument("--think", action=argparse.BooleanOptionalAction, default=None, help="Ollama thinking mode")
    chat.add_argument("--max-steps", type=int, default=12, help="model steps allowed per request")
    chat.add_argument(
        "--timeout",
        type=float,
        default=600.0,
        help="longest silence from the model server in seconds; raise it on slow machines (default: 600)",
    )
    chat.add_argument(
        "--no-stream",
        dest="stream",
        action="store_false",
        help="wait for whole replies instead of showing text as it is generated",
    )
    chat.add_argument("--prompt", help="run one request and exit")
    chat.add_argument("--yes", action="store_true", help="approve every change without asking")

    doctor = commands.add_parser("doctor", help="check the connection to Unity, Ollama and LM Studio")
    doctor.add_argument("--project")

    commands.add_parser("config", help="print the mcp.json entry for LM Studio")
    return parser


def mcp_config() -> dict:
    return {
        "mcpServers": {
            "unity": {
                "command": "uvx",
                "args": ["--from", f"git+{REPOSITORY_URL}", "unity-local-mcp"],
            }
        }
    }


def doctor(project: str | None) -> int:
    from .chat import split_by_tool_support

    unity_ok = False
    try:
        state = UnityBridge(project, wait=3.0).call("get_editor_state", read_only=True)
        unity_ok = True
        print(f"Unity      ok    {state.get('project')} (Unity {state.get('unity')}), scene: {state.get('scene')}")
    except BridgeError as error:
        print(f"Unity      FAIL  {error}")

    for provider_type in PROVIDERS.values():
        api_key = os.environ.get("LM_API_TOKEN") if provider_type.name == "LM Studio" else None
        provider = provider_type(api_key=api_key)
        try:
            models = provider.list_models(timeout=3.0)
        except ProviderError as error:
            print(f"{provider.name:<10} --    {error}")
            continue
        capable, without = split_by_tool_support(provider, models)
        print(f"{provider.name:<10} ok    {len(capable)} model(s) to use: {_listed(capable) or 'none'}")
        if without:
            print(f"{'':<16}no tool support: {_listed(without)}")
    return 0 if unity_ok else 1


def _listed(names: list[str]) -> str:
    return ", ".join(names[:8]) + (" ..." if len(names) > 8 else "")


def main(argv: list[str] | None = None) -> int:
    argv = list(sys.argv[1:] if argv is None else argv)
    # With no command, behave as the MCP server so mcp.json needs no extra arguments.
    if not argv or (argv[0].startswith("-") and argv[0] not in ("-h", "--help", "--version")):
        argv.insert(0, "serve")
    parser = build_parser()
    args = parser.parse_args(argv)

    if args.command == "config":
        print(json.dumps(mcp_config(), indent=2))
        return 0

    # Model output can hold characters a redirected Windows console cannot encode.
    if args.command != "serve":
        for stream in (sys.stdout, sys.stderr):
            if hasattr(stream, "reconfigure"):
                stream.reconfigure(errors="replace")

    if args.command == "doctor":
        return doctor(args.project)

    try:
        toolsets = parse_toolsets(args.toolsets)
    except ValueError as error:
        parser.error(str(error))
    bridge = UnityBridge(args.project)
    if args.command == "serve":
        create_server(bridge, toolsets=toolsets, read_only=args.read_only).run("stdio")
        return 0

    from .chat import choose_model, context_limits, run_chat

    max_chars, history_budget = context_limits(args.num_ctx)
    server = create_server(bridge, toolsets=toolsets, read_only=args.read_only, max_chars=max_chars)

    options: dict = {"api_key": args.api_key if args.provider == "lmstudio" else None, "timeout": args.timeout}
    if args.provider == "ollama":
        options.update(num_ctx=args.num_ctx, think=args.think)
    provider = PROVIDERS[args.provider](args.url, **options)
    try:
        model = choose_model(provider, args.model)
    except ProviderError as error:
        print(f"error: {error}")
        return 1

    async def start() -> int:
        return await run_chat(
            server,
            provider,
            model,
            prompt=args.prompt,
            auto_approve=args.yes,
            max_steps=args.max_steps,
            history_budget=history_budget,
            stream=args.stream,
        )

    try:
        return anyio.run(start)
    except KeyboardInterrupt:
        return 130
