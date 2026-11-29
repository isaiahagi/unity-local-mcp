import pytest
from fake_unity import DROP, UnityError, write_instance

from unity_local_mcp.bridge import BridgeError, UnityBridge, UnityUnavailable, discover


def test_discover_orders_newest_first_and_ignores_broken_files(home):
    write_instance(home, 1001, "a", name="Old", started_at=1)
    write_instance(home, 1002, "b", name="New", started_at=2)
    (home / "instances" / "broken.json").write_text("{not json", encoding="utf-8")

    assert [i.project_name for i in discover()] == ["New", "Old"]


def test_discover_filters_by_name_or_path(home):
    write_instance(home, 1001, "a", name="Alpha")
    write_instance(home, 1002, "b", name="Beta")

    assert [i.project_name for i in discover("beta")] == ["Beta"]
    assert [i.project_name for i in discover("C:\\Projects\\Alpha")] == ["Alpha"]
    assert discover("Gamma") == []


def test_environment_overrides_discovery(monkeypatch):
    monkeypatch.setenv("UNITY_MCP_PORT", "4321")
    monkeypatch.setenv("UNITY_MCP_TOKEN", "t")

    assert [(i.port, i.token) for i in discover()] == [(4321, "t")]


def test_call_sends_parameters_and_returns_result(unity):
    fake = unity(lambda command, params: {"echo": params["text"]})

    result = UnityBridge().call("say", {"text": "héllo\nworld 🎮"})

    assert result == {"echo": "héllo\nworld 🎮"}
    assert fake.requests == [("say", {"text": "héllo\nworld 🎮"})]


def test_no_editor_explains_what_to_do():
    with pytest.raises(UnityUnavailable, match="No running Unity Editor"):
        UnityBridge(wait=0).call("ping")


def test_unreachable_editor_gives_up_after_waiting(home):
    write_instance(home, 1, "a")

    with pytest.raises(UnityUnavailable, match="not answering"):
        UnityBridge(wait=0).call("ping")


def test_stale_token_falls_through_to_the_next_editor(unity, home):
    live = unity(lambda command, params: "live", name="Live", started_at=1)
    # A newer entry whose port now belongs to an editor with another token.
    write_instance(home, live.port, "stale-token", name="Stale", started_at=2)

    assert UnityBridge().call("ping") == "live"
    assert len(live.requests) == 1


def test_command_errors_are_passed_on(unity):
    def handler(command, params):
        raise UnityError("No object 'X'.")

    unity(handler)

    with pytest.raises(BridgeError, match="No object 'X'"):
        UnityBridge().call("get_object")


def test_retry_reply_is_sent_again(unity):
    attempts = []

    def handler(command, params):
        attempts.append(command)
        if len(attempts) == 1:
            raise UnityError("Unity is reloading.", retry=True)
        return "done"

    unity(handler)

    assert UnityBridge().call("create_object") == "done"
    assert len(attempts) == 2


def test_dropped_write_is_never_sent_twice(unity):
    fake = unity(lambda command, params: DROP)

    with pytest.raises(BridgeError, match="may or may not have run"):
        UnityBridge().call("create_object")

    assert len(fake.requests) == 1


def test_dropped_read_is_retried(unity):
    replies = iter([DROP, "ok"])
    fake = unity(lambda command, params: next(replies))

    assert UnityBridge().call("get_hierarchy", read_only=True) == "ok"
    assert len(fake.requests) == 2
