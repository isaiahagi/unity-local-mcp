"""The MCP server: a small tool set designed for local models.

Local models have small context windows and are less precise tool callers than
hosted ones, so this server keeps schemas flat and short, accepts loosely typed
arguments, truncates large results and writes errors that say what to do next.
"""

from __future__ import annotations

import inspect
import json
import time
from collections.abc import Callable, Iterable
from typing import Annotated, Any, Literal

from mcp.server.mcpserver import MCPServer
from mcp.server.mcpserver.exceptions import ToolError
from mcp.types import ToolAnnotations
from pydantic import BeforeValidator, Field, ValidationError

from . import __version__
from .bridge import BridgeError, UnityBridge

TOOLSETS = ("inspect", "edit", "scripts", "editor")
DEFAULT_MAX_CHARS = 8000
COMPILE_WAIT_SECONDS = 30.0

INSTRUCTIONS = (
    "These tools control the user's open Unity Editor. "
    "Look before you edit: use get_hierarchy or find_objects to learn exact object paths. "
    "Refer to an object by its path, like 'Parent/Child'. Vectors are text like '0,1,0'. "
    "After write_script, call get_console_logs to check for compile errors."
)


def _as_text(value: Any) -> Any:
    """Accept numbers, booleans, lists and {x,y,z} objects where text is expected."""
    if isinstance(value, bool):
        return "true" if value else "false"
    if isinstance(value, (int, float)):
        return str(value)
    if isinstance(value, (list, tuple)):
        return ",".join(str(_as_text(item)) for item in value)
    if isinstance(value, dict):
        for keys in (("x", "y", "z", "w"), ("r", "g", "b", "a")):
            if keys[0] in value:
                return ",".join(str(_as_text(value[key])) for key in keys if key in value)
    if value is None:
        return ""
    return value


Text = Annotated[str, BeforeValidator(_as_text)]
Vector = Annotated[str, BeforeValidator(_as_text), Field(description="'x,y,z'")]

Shape = Literal[
    "empty",
    "cube",
    "sphere",
    "capsule",
    "cylinder",
    "plane",
    "quad",
    "camera",
    "directional_light",
    "point_light",
    "spot_light",
]


def _compact_schema(node: Any) -> Any:
    """Drop schema noise that costs context without helping the model."""
    if isinstance(node, list):
        return [_compact_schema(item) for item in node]
    if not isinstance(node, dict):
        return node

    options = node.get("anyOf")
    if isinstance(options, list):
        real = [o for o in options if o != {"type": "null"}]
        if len(real) == 1 and len(options) == 2:
            node = {**{k: v for k, v in node.items() if k != "anyOf"}, **real[0]}

    compact: dict[str, Any] = {}
    for key, value in node.items():
        if key == "title" and isinstance(value, str):
            continue
        if key == "default" and value in (None, ""):
            continue
        if key == "properties":
            compact[key] = {name: _compact_schema(schema) for name, schema in value.items()}
        else:
            compact[key] = _compact_schema(value)
    return compact


class _UnityMCPServer(MCPServer):
    """MCPServer with compact schemas and argument errors a small model can act on."""

    def __init__(self, **kwargs: Any) -> None:
        super().__init__(**kwargs)
        self.parameter_names: dict[str, list[str]] = {}

    async def list_tools(self):
        tools = await super().list_tools()
        return [t.model_copy(update={"input_schema": _compact_schema(t.input_schema)}) for t in tools]

    async def call_tool(self, name, arguments, context=None):
        valid = self.parameter_names.get(name)
        if valid is not None:
            unknown = sorted(set(arguments) - set(valid))
            if unknown:
                raise ToolError(
                    f"Unknown argument(s) for {name}: {', '.join(unknown)}. "
                    f"Valid arguments: {', '.join(valid) or 'none'}."
                )
        try:
            return await super().call_tool(name, arguments, context)
        except ToolError as error:
            cause = error.__cause__
            if isinstance(cause, ValidationError):
                problems = "; ".join(
                    f"{'.'.join(str(part) for part in item['loc'])}: {item['msg']}" for item in cause.errors()
                )
                raise ToolError(f"Invalid arguments for {name}: {problems}") from cause
            raise


def parse_toolsets(value: str | Iterable[str] | None) -> tuple[str, ...]:
    if value is None:
        return TOOLSETS
    names = value.split(",") if isinstance(value, str) else list(value)
    names = [n.strip().lower() for n in names if n.strip()]
    if not names or "all" in names:
        return TOOLSETS
    unknown = [n for n in names if n not in TOOLSETS]
    if unknown:
        raise ValueError(f"Unknown toolset(s): {', '.join(unknown)}. Choose from: {', '.join(TOOLSETS)}.")
    return tuple(n for n in TOOLSETS if n in names)


def create_server(
    bridge: UnityBridge | None = None,
    *,
    toolsets: str | Iterable[str] | None = None,
    read_only: bool = False,
    max_chars: int = DEFAULT_MAX_CHARS,
) -> MCPServer:
    """Build the server with only the requested tools registered."""
    unity = bridge or UnityBridge()
    selected = parse_toolsets(toolsets)
    server = _UnityMCPServer(
        name="unity-local-mcp",
        version=__version__,
        instructions=INSTRUCTIONS,
        log_level="WARNING",
    )

    def tool(toolset: str, *, writes: bool = False, destructive: bool = False) -> Callable:
        def register(function: Callable) -> Callable:
            if toolset in selected and not (writes and read_only):
                server.add_tool(
                    function,
                    description=inspect.cleandoc(function.__doc__ or ""),
                    annotations=ToolAnnotations(
                        read_only_hint=not writes,
                        destructive_hint=destructive,
                        open_world_hint=False,
                    ),
                    structured_output=False,
                )
                server.parameter_names[function.__name__] = list(inspect.signature(function).parameters)
            return function

        return register

    def send(command: str, params: dict[str, Any] | None = None, *, reads: bool = False) -> Any:
        try:
            return unity.call(command, params, read_only=reads)
        except BridgeError as error:
            raise ToolError(str(error)) from error

    def render(result: Any) -> str:
        if isinstance(result, str):
            text = result
        else:
            text = json.dumps(result, separators=(",", ":"), ensure_ascii=False)
        if len(text) > max_chars:
            text = text[:max_chars] + "\n...(cut off. Ask for less: smaller depth, limit or max_lines.)"
        return text

    def read(command: str, **params: Any) -> str:
        return render(send(command, params, reads=True))

    def write(command: str, **params: Any) -> str:
        return render(send(command, params))

    # -- inspect -------------------------------------------------------------

    @tool("inspect")
    def get_editor_state() -> str:
        """Unity version, open scene, play mode, compile status and selected objects."""
        return read("get_editor_state")

    @tool("inspect")
    def get_hierarchy(parent: str = "", depth: int = 3, limit: int = 100) -> str:
        """Tree of GameObjects in the open scene. Set parent to see only its children."""
        return read("get_hierarchy", parent=parent, depth=depth, limit=limit)

    @tool("inspect")
    def find_objects(name: str = "", component: str = "", tag: str = "", limit: int = 50) -> str:
        """Search scene objects by part of a name, component type and/or tag."""
        return read("find_objects", name=name, component=component, tag=tag, limit=limit)

    @tool("inspect")
    def get_object(target: str, component: str = "") -> str:
        """One object's transform and components. Set component to list its property names and values."""
        return read("get_object", target=target, component=component)

    # -- edit ----------------------------------------------------------------

    @tool("edit", writes=True)
    def create_object(
        name: str,
        shape: Shape = "empty",
        prefab: Annotated[str, Field(description="Prefab asset path; replaces shape")] = "",
        parent: str = "",
        position: Vector = "",
        rotation: Vector = "",
        scale: Vector = "",
        color: Annotated[Text, Field(description="Name or #RRGGBB")] = "",
    ) -> str:
        """Create a GameObject. position, rotation and scale are relative to the parent."""
        return write(
            "create_object",
            name=name,
            shape=shape,
            prefab=prefab,
            parent=parent,
            position=position,
            rotation=rotation,
            scale=scale,
            color=color,
        )

    @tool("edit", writes=True)
    def update_object(
        target: str,
        new_name: str = "",
        parent: Annotated[str, Field(description="New parent; '/' for scene root")] = "",
        position: Vector = "",
        rotation: Vector = "",
        scale: Vector = "",
        active: bool | None = None,
        tag: str = "",
    ) -> str:
        """Rename, move, rotate, scale, reparent, enable/disable or tag an object. Only set what changes."""
        return write(
            "update_object",
            target=target,
            new_name=new_name,
            parent=parent,
            position=position,
            rotation=rotation,
            scale=scale,
            active=active,
            tag=tag,
        )

    @tool("edit", writes=True, destructive=True)
    def delete_object(target: str) -> str:
        """Delete an object and its children (undo with Ctrl+Z in Unity)."""
        return write("delete_object", target=target)

    @tool("edit", writes=True)
    def add_component(target: str, component: str) -> str:
        """Add a component, e.g. Rigidbody, AudioSource or your own script class name."""
        return write("add_component", target=target, component=component)

    @tool("edit", writes=True, destructive=True)
    def remove_component(target: str, component: str) -> str:
        """Remove a component from an object."""
        return write("remove_component", target=target, component=component)

    @tool("edit", writes=True)
    def set_property(
        target: str,
        component: str,
        property: str,
        value: Annotated[Text, Field(description="Number, true/false, text, 'x,y,z', enum name or asset/object path")],
    ) -> str:
        """Set one component property, e.g. component=Rigidbody property=mass value=5."""
        return write("set_property", target=target, component=component, property=property, value=value)

    @tool("edit", writes=True)
    def set_color(target: str, color: Annotated[Text, Field(description="Name or #RRGGBB")]) -> str:
        """Change the color of an object, sprite or light."""
        return write("set_color", target=target, color=color)

    @tool("edit", writes=True, destructive=True)
    def create_prefab(
        target: str,
        path: Annotated[str, Field(description="e.g. Assets/Prefabs/Enemy.prefab")],
        overwrite: bool = False,
    ) -> str:
        """Save a scene object as a prefab file and link the object to it."""
        return write("create_prefab", target=target, path=path, overwrite=overwrite)

    # -- scripts -------------------------------------------------------------

    @tool("scripts")
    def list_assets(
        query: str = "",
        type: Annotated[str, Field(description="e.g. Prefab, Material, Scene, Script")] = "",
        folder: str = "Assets",
        limit: int = 50,
    ) -> str:
        """Search project files by name and type."""
        return read("list_assets", query=query, type=type, folder=folder, limit=limit)

    @tool("scripts")
    def read_script(path: str, start_line: int = 1, max_lines: int = 200) -> str:
        """Read a text file such as Assets/Scripts/Player.cs."""
        return read("read_script", path=path, start_line=start_line, max_lines=max_lines)

    @tool("scripts", writes=True, destructive=True)
    def write_script(path: str, contents: str, overwrite: bool = False) -> str:
        """Create a C# file under Assets/. Send the whole file. Set overwrite=true to replace one."""
        return write("write_script", path=path, contents=contents, overwrite=overwrite)

    # -- editor --------------------------------------------------------------

    @tool("editor")
    def get_console_logs(level: Literal["all", "warning", "error"] = "all", limit: int = 20) -> str:
        """Recent Console messages and compile errors. Waits for compiling to finish."""
        deadline = time.monotonic() + COMPILE_WAIT_SECONDS
        while True:
            result = send("get_console_logs", {"level": level, "limit": limit}, reads=True)
            if not isinstance(result, dict):
                return render(result)
            if not result.get("compiling"):
                return render(str(result.get("text", "")))
            if time.monotonic() >= deadline:
                return render("Unity is still compiling. Call get_console_logs again.\n" + str(result.get("text", "")))
            time.sleep(1.0)

    @tool("editor", writes=True)
    def set_play_mode(action: Literal["play", "stop", "pause", "unpause"]) -> str:
        """Start, stop or pause Play mode."""
        return write("set_play_mode", action=action)

    @tool("editor", writes=True)
    def save_scene(
        path: Annotated[str, Field(description="Only for a new scene, e.g. Assets/Scenes/Main.unity")] = "",
    ) -> str:
        """Save the open scene."""
        return write("save_scene", path=path)

    return server
