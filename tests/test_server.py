import json
import re
import sys
from pathlib import Path

import anyio
import pytest
from mcp.client import Client
from mcp.client.stdio import StdioServerParameters

from unity_local_mcp.cli import main, mcp_config
from unity_local_mcp.server import TOOLSETS, create_server, parse_toolsets

ROUTER = Path(__file__).parents[1] / "unity-package" / "Editor" / "CommandRouter.cs"


def run(server, action):
    async def inner():
        async with Client(server) as client:
            return await action(client)

    return anyio.run(inner)


def tools_of(server):
    async def action(client):
        return (await client.list_tools()).tools

    return {t.name: t for t in run(server, action)}


def call(server, name, arguments):
    async def action(client):
        return await client.call_tool(name, arguments)

    result = run(server, action)
    return result.is_error, result.content[0].text


def test_tools_match_the_unity_commands():
    registered = set(re.findall(r'\{ "(\w+)", (?:Read|Write)\(', ROUTER.read_text(encoding="utf-8")))

    assert set(tools_of(create_server())) == registered


def test_read_only_flags_match_unity():
    text = ROUTER.read_text(encoding="utf-8")
    unity_writes = set(re.findall(r'\{ "(\w+)", Write\(', text))
    tools = tools_of(create_server())

    assert {n for n, t in tools.items() if not t.annotations.read_only_hint} == unity_writes


def test_schemas_are_flat_and_compact():
    for tool in tools_of(create_server()).values():
        text = json.dumps(tool.input_schema)
        assert '"title":' not in text, tool.name
        assert "anyOf" not in text, tool.name
        assert "$ref" not in text, tool.name


def test_read_only_mode_hides_everything_that_changes_the_project():
    tools = tools_of(create_server(read_only=True))

    assert set(tools) == {
        "get_editor_state",
        "get_hierarchy",
        "find_objects",
        "get_object",
        "list_assets",
        "read_script",
        "get_console_logs",
    }


def test_toolsets_limit_the_tools():
    tools = tools_of(create_server(toolsets="inspect"))

    assert set(tools) == {"get_editor_state", "get_hierarchy", "find_objects", "get_object"}


def test_parse_toolsets():
    assert parse_toolsets(None) == TOOLSETS
    assert parse_toolsets("all") == TOOLSETS
    assert parse_toolsets(" edit , inspect ") == ("inspect", "edit")
    with pytest.raises(ValueError, match="Unknown toolset"):
        parse_toolsets("edit,nope")


def test_loose_argument_types_are_accepted(unity):
    fake = unity()

    is_error, _ = call(
        create_server(),
        "create_object",
        {"name": "Box", "shape": "cube", "position": [1, 2.5, 3], "scale": {"x": 2, "y": 2, "z": 2}},
    )

    assert not is_error
    command, params = fake.requests[0]
    assert command == "create_object"
    assert params["position"] == "1,2.5,3"
    assert params["scale"] == "2,2,2"


@pytest.mark.parametrize(("value", "sent"), [(5, "5"), (True, "true"), ([0, 1, 0], "0,1,0")])
def test_set_property_accepts_any_value_type(unity, value, sent):
    fake = unity()

    call(create_server(), "set_property", {"target": "A", "component": "B", "property": "c", "value": value})

    assert fake.requests[0][1]["value"] == sent


def test_unknown_argument_is_rejected_with_the_valid_ones(unity):
    fake = unity()

    is_error, text = call(create_server(), "create_object", {"name": "A", "pos": "0,0,0"})

    assert is_error
    assert "pos" in text and "position" in text
    assert fake.requests == []


def test_invalid_argument_error_is_short(unity):
    unity()

    is_error, text = call(create_server(), "create_object", {"shape": "cube"})

    assert is_error
    assert "name: Field required" in text
    assert "pydantic.dev" not in text


def test_unity_errors_reach_the_model():
    is_error, text = call(create_server(), "get_editor_state", {})

    assert is_error
    assert "No running Unity Editor" in text


def test_long_results_are_cut(unity):
    unity(lambda command, params: "x" * 500)

    _, text = call(create_server(max_chars=100), "get_hierarchy", {})

    assert text.startswith("x" * 100 + "\n...(cut off")
    assert len(text) < 200


def test_console_waits_for_compiling_to_finish(unity, monkeypatch):
    monkeypatch.setattr("unity_local_mcp.server.time.sleep", lambda seconds: None)
    replies = iter([{"compiling": True, "text": "old"}, {"compiling": False, "text": "Compiler: fine"}])
    fake = unity(lambda command, params: next(replies))

    _, text = call(create_server(), "get_console_logs", {"level": "error"})

    assert text == "Compiler: fine"
    assert len(fake.requests) == 2


def test_stdio_server_starts_and_lists_tools():
    parameters = StdioServerParameters(
        command=sys.executable, args=["-m", "unity_local_mcp", "--toolsets", "editor"]
    )

    async def action():
        with anyio.fail_after(60):
            async with Client(parameters) as client:
                return [t.name for t in (await client.list_tools()).tools]

    assert sorted(anyio.run(action)) == ["get_console_logs", "save_scene", "set_play_mode"]


def test_config_command_prints_valid_json(capsys):
    assert main(["config"]) == 0
    assert json.loads(capsys.readouterr().out) == mcp_config()


def test_unity_window_offers_the_same_config():
    window = (ROUTER.parent / "BridgeWindow.cs").read_text(encoding="utf-8")

    for argument in mcp_config()["mcpServers"]["unity"]["args"]:
        assert argument in window


def test_package_versions_agree():
    package = json.loads((ROUTER.parents[1] / "package.json").read_text(encoding="utf-8"))
    from unity_local_mcp import __version__

    assert package["version"] == __version__


def test_create_prefab_sends_its_arguments(unity):
    fake = unity()

    is_error, _ = call(create_server(), "create_prefab", {"target": "Enemy", "path": "Assets/Prefabs/Enemy.prefab"})

    assert not is_error
    assert fake.requests == [
        ("create_prefab", {"target": "Enemy", "path": "Assets/Prefabs/Enemy.prefab", "overwrite": False})
    ]
