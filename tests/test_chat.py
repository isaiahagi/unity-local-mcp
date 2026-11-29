import json
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

import anyio
import pytest
from mcp.client import Client

from unity_local_mcp.chat import (
    DECLINED,
    Approver,
    Session,
    VisibleText,
    choose_model,
    context_limits,
    trim_history,
)
from unity_local_mcp.cli import main
from unity_local_mcp.providers import LMStudioProvider, OllamaProvider, ProviderError, ToolCall
from unity_local_mcp.server import create_server


@pytest.fixture
def model_server():
    """An HTTP server that answers each POST with the next scripted reply."""
    started = []

    def start(replies, models=None, capabilities=None):
        received = []
        queue = list(replies)
        capable = {"capabilities": ["completion", "tools"]}

        class Handler(BaseHTTPRequestHandler):
            def log_message(self, *args):
                pass

            def send(self, body, status=200):
                raw = isinstance(body, bytes)  # a scripted stream, sent as written
                data = body if raw else json.dumps(body).encode()
                self.send_response(status)
                self.send_header("Content-Type", "text/event-stream" if raw else "application/json")
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                self.wfile.write(data)

            def do_GET(self):
                self.send(models or {})

            def do_POST(self):
                length = int(self.headers["Content-Length"])
                body = json.loads(self.rfile.read(length))
                if self.path == "/api/show":
                    self.send((capabilities or {}).get(body["model"], capable))
                    return
                received.append((self.path, body, dict(self.headers)))
                if queue:
                    self.send(queue.pop(0))
                else:
                    self.send({"error": "no more replies"}, 500)

        server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        threading.Thread(target=server.serve_forever, daemon=True).start()
        started.append(server)
        return f"http://127.0.0.1:{server.server_address[1]}", received

    yield start
    for server in started:
        server.shutdown()
        server.server_close()


def ollama_call(name, arguments):
    return {"message": {"role": "assistant", "content": "", "tool_calls": [{"function": {"name": name, "arguments": arguments}}]}}


def ollama_text(text):
    return {"message": {"role": "assistant", "content": text}}


def ask(provider, prompt="do it", approve=lambda call: True, **options):
    async def inner():
        async with Client(create_server()) as client:
            session = Session(client, provider, "m", approve=approve, output=lambda line: None, **options)
            await session.load_tools()
            return await session.ask(prompt), session

    return anyio.run(inner)


def test_ollama_tool_round_trip(model_server, unity):
    fake = unity(lambda command, params: {"created": "Box"})
    url, received = model_server([ollama_call("create_object", {"name": "Box"}), ollama_text("Made a box.")])

    answer, session = ask(OllamaProvider(url, num_ctx=4096))

    assert answer == "Made a box."
    assert fake.requests[0][0] == "create_object"
    path, first, _ = received[0]
    assert path == "/api/chat"
    assert first["options"] == {"num_ctx": 4096}
    assert "think" not in first
    assert len(first["tools"]) == 17
    assert received[1][1]["messages"][-1] == {
        "role": "tool",
        "tool_name": "create_object",
        "content": '{"created":"Box"}',
    }


def test_lmstudio_tool_round_trip(model_server, unity):
    unity(lambda command, params: "Scene: Main")
    call = {"id": "abc", "type": "function", "function": {"name": "get_hierarchy", "arguments": '{"depth": 2}'}}
    url, received = model_server(
        [
            {"choices": [{"message": {"role": "assistant", "content": None, "tool_calls": [call]}}]},
            {"choices": [{"message": {"role": "assistant", "content": "<think>hm</think>One scene."}}]},
        ]
    )

    answer, _ = ask(LMStudioProvider(url + "/v1", api_key="key"))

    assert answer == "One scene."
    path, _, headers = received[0]
    assert path == "/v1/chat/completions"
    assert headers["Authorization"] == "Bearer key"
    messages = received[1][1]["messages"]
    assert messages[-1] == {"role": "tool", "tool_call_id": "abc", "content": "Scene: Main"}
    assert messages[-2]["tool_calls"][0]["id"] == "abc"
    assert json.loads(messages[-2]["tool_calls"][0]["function"]["arguments"]) == {"depth": 2}


def test_declined_change_never_reaches_unity(model_server, unity):
    fake = unity()
    url, received = model_server([ollama_call("delete_object", {"target": "Player"}), ollama_text("Okay.")])

    ask(OllamaProvider(url), approve=lambda call: False)

    assert fake.requests == []
    assert received[1][1]["messages"][-1]["content"] == DECLINED


def test_reading_needs_no_approval(model_server, unity):
    fake = unity(lambda command, params: "empty")
    url, _ = model_server([ollama_call("get_hierarchy", {}), ollama_text("Empty.")])

    def refuse(call):
        raise AssertionError("read-only tools must not ask")

    ask(OllamaProvider(url), approve=refuse)

    assert [command for command, _ in fake.requests] == ["get_hierarchy"]


def test_bad_arguments_and_unknown_tools_are_reported_to_the_model(model_server, unity):
    fake = unity()
    url, received = model_server(
        [ollama_call("create_object", "{broken"), ollama_call("make_magic", {}), ollama_text("Sorry.")]
    )

    ask(OllamaProvider(url))

    assert fake.requests == []
    assert "not valid JSON" in received[1][1]["messages"][-1]["content"]
    assert "There is no tool named 'make_magic'" in received[2][1]["messages"][-1]["content"]


def test_runaway_tool_loop_stops(model_server, unity):
    unity(lambda command, params: "same")
    url, received = model_server([ollama_call("get_hierarchy", {})] * 5)

    answer, _ = ask(OllamaProvider(url), max_steps=3)

    assert "stopped after 3" in answer
    assert len(received) == 3


def test_provider_errors_are_readable(model_server):
    url, _ = model_server([])

    with pytest.raises(ProviderError, match="HTTP 500"):
        OllamaProvider(url).chat("m", [], [])
    with pytest.raises(ProviderError, match="Cannot reach Ollama"):
        OllamaProvider("http://127.0.0.1:1").list_models(timeout=5)


def test_model_lists(model_server):
    url, _ = model_server([], models={"models": [{"name": "qwen3:4b"}]})
    assert OllamaProvider(url).list_models() == ["qwen3:4b"]

    url, _ = model_server([], models={"data": [{"id": "qwen"}, {"id": "text-embedding-nomic"}]})
    assert LMStudioProvider(url).list_models() == ["qwen"]
    assert choose_model(LMStudioProvider(url), None) == "qwen"


def test_choose_model_asks_when_there_are_several(model_server):
    url, _ = model_server([], models={"models": [{"name": "a"}, {"name": "b"}]})

    assert choose_model(OllamaProvider(url), None, read=lambda prompt: "2") == "b"
    for bad in ("0", "9", "x"):
        with pytest.raises(ProviderError, match="No model selected"):
            choose_model(OllamaProvider(url), None, read=lambda prompt, answer=bad: answer)


def ndjson(*chunks):
    return b"".join(json.dumps(chunk).encode() + b"\n" for chunk in chunks)


def events(*chunks, done=True):
    body = b"".join(b"data: " + json.dumps(chunk).encode() + b"\n\n" for chunk in chunks)
    return b": comment\n\n" + body + (b"data: [DONE]\n\n" if done else b"")


def delta(finish=None, **fields):
    return {"choices": [{"index": 0, "delta": fields, "finish_reason": finish}]}


def piece(text="", **message):
    return {"message": {"role": "assistant", "content": text, **message}, "done": False}


def test_ollama_stream_is_joined(model_server):
    call = {"function": {"name": "get_hierarchy", "arguments": {"depth": 2}}}
    url, received = model_server(
        [ndjson(piece(thinking="hm "), piece("Look"), piece("ing."), piece(tool_calls=[call]), {"done": True})]
    )
    heard = []

    reply = OllamaProvider(url).chat("m", [], [], on_text=heard.append)

    assert received[0][1]["stream"] is True
    assert heard == ["Look", "ing."]
    assert reply.content == "Looking."
    assert [(c.name, c.arguments) for c in reply.tool_calls] == [("get_hierarchy", {"depth": 2})]
    assert reply.message == {"role": "assistant", "content": "Looking.", "thinking": "hm ", "tool_calls": [call]}


def test_ollama_stream_problems_are_reported(model_server):
    url, _ = model_server([ndjson(piece("half")), ndjson({"error": "out of memory"})])

    with pytest.raises(ProviderError, match="stopped before finishing"):
        OllamaProvider(url).chat("m", [], [], on_text=lambda text: None)
    with pytest.raises(ProviderError, match="out of memory"):
        OllamaProvider(url).chat("m", [], [], on_text=lambda text: None)


def test_lmstudio_stream_joins_fragmented_tool_calls(model_server):
    first = {"index": 0, "id": "a", "type": "function", "function": {"name": "get_object", "arguments": ""}}
    second = {"index": 1, "id": "b", "type": "function", "function": {"name": "get_hierarchy", "arguments": "{}"}}
    url, received = model_server(
        [
            events(
                delta(role="assistant", content="On "),
                delta(content="it."),
                delta(tool_calls=[first]),
                delta(tool_calls=[{"index": 0, "function": {"arguments": '{"target":'}}]),
                delta(tool_calls=[{"index": 0, "function": {"arguments": '"Cube"}'}}, second]),
                delta(finish="tool_calls"),
            )
        ]
    )
    heard = []

    reply = LMStudioProvider(url + "/v1").chat("m", [], [], on_text=heard.append)

    assert received[0][1]["stream"] is True
    assert "".join(heard) == "On it."
    assert [(c.id, c.name, c.arguments) for c in reply.tool_calls] == [
        ("a", "get_object", {"target": "Cube"}),
        ("b", "get_hierarchy", {}),
    ]
    assert [c["id"] for c in reply.message["tool_calls"]] == ["a", "b"]


def test_lmstudio_stream_without_indexes(model_server):
    url, _ = model_server(
        [
            events(
                delta(tool_calls=[{"id": "a", "function": {"name": "get_object", "arguments": '{"target":'}}]),
                delta(tool_calls=[{"function": {"arguments": '"A"}'}}]),
                delta(tool_calls=[{"id": "b", "function": {"name": "save_scene", "arguments": "{}"}}]),
            )
        ]
    )

    reply = LMStudioProvider(url + "/v1").chat("m", [], [], on_text=lambda text: None)

    assert [(c.name, c.arguments) for c in reply.tool_calls] == [("get_object", {"target": "A"}), ("save_scene", {})]


def test_lmstudio_stream_end_markers(model_server):
    url, _ = model_server([events(delta(content="ok", finish="stop"), done=False), events(delta(content="half"), done=False)])
    provider = LMStudioProvider(url + "/v1")

    assert provider.chat("m", [], [], on_text=lambda text: None).content == "ok"
    with pytest.raises(ProviderError, match="stopped before finishing"):
        provider.chat("m", [], [], on_text=lambda text: None)


@pytest.mark.parametrize("size", [1, 3, 7, 1000])
def test_streamed_thinking_is_hidden_however_it_is_split(size):
    text = "<think>secret < plan</think>\n\nVisible <b> text <thi"
    written = []
    visible = VisibleText(written.append)

    for start in range(0, len(text), size):
        visible.feed(text[start : start + size])
    visible.close()

    assert "".join(written) == "Visible <b> text <thi\n"


def test_nothing_is_written_for_a_reply_that_is_only_thinking():
    written = []
    visible = VisibleText(written.append)
    visible.feed("<think>unfinished")
    visible.close()

    assert written == []
    assert visible.shown is False


def test_streamed_answer_is_shown_once(model_server, unity):
    unity(lambda command, params: "Scene: Main")
    call = {"function": {"name": "get_hierarchy", "arguments": {}}}
    url, _ = model_server(
        [
            ndjson(piece("Checking."), piece(tool_calls=[call]), {"done": True}),
            ndjson(piece("One "), piece("scene."), {"done": True}),
        ]
    )
    lines, streamed = [], []

    async def inner():
        async with Client(create_server()) as client:
            session = Session(
                client, OllamaProvider(url), "m", approve=lambda c: True, output=lines.append, stream=streamed.append
            )
            await session.load_tools()
            return await session.ask("look"), session

    answer, session = anyio.run(inner)

    assert answer == "One scene."
    assert session.answer_shown is True
    assert "".join(streamed) == "Checking.\nOne scene.\n"
    assert "Checking." not in lines


@pytest.mark.parametrize("flags", [[], ["--no-stream"]])
def test_command_line_prints_the_answer_once(model_server, capsys, flags):
    body = piece("All done.")
    reply = {**body, "done": True} if flags else ndjson(body, {"done": True})
    url, received = model_server([reply])

    code = main(["chat", "--model", "m", "--url", url, "--prompt", "hi", *flags])

    assert code == 0
    assert received[0][1]["stream"] is not bool(flags)
    assert capsys.readouterr().out.count("All done.") == 1


NO_TOOLS = {"capabilities": ["completion", "vision"]}


def test_ollama_tool_support(model_server):
    url, _ = model_server([], capabilities={"plain": NO_TOOLS, "old-server": {}})
    provider = OllamaProvider(url)

    assert provider.supports_tools("qwen") is True
    assert provider.supports_tools("plain") is False
    assert provider.supports_tools("old-server") is None
    assert LMStudioProvider(url).supports_tools("anything") is None
    assert OllamaProvider("http://127.0.0.1:1").supports_tools("x", timeout=5) is None


def test_picker_hides_models_without_tool_support(model_server, capsys):
    models = {"models": [{"name": "plain"}, {"name": "a"}, {"name": "b"}]}
    url, _ = model_server([], models=models, capabilities={"plain": NO_TOOLS})

    assert choose_model(OllamaProvider(url), None, read=lambda prompt: "1") == "a"
    shown = capsys.readouterr().out
    assert "1. a" in shown
    assert "not shown, no tool support: plain" in shown


def test_requested_model_without_tools_is_explained(model_server):
    models = {"models": [{"name": "plain"}, {"name": "qwen"}]}
    url, _ = model_server([], models=models, capabilities={"plain": NO_TOOLS})

    with pytest.raises(ProviderError, match="plain cannot call tools.*Try one of: qwen"):
        choose_model(OllamaProvider(url), "plain")


def test_no_capable_model_says_what_to_download(model_server):
    url, _ = model_server([], models={"models": [{"name": "plain"}]}, capabilities={"plain": NO_TOOLS})

    with pytest.raises(ProviderError, match="None of your Ollama models can call tools"):
        choose_model(OllamaProvider(url), None)


def test_doctor_separates_models_without_tools(model_server, monkeypatch, capsys):
    models = {"models": [{"name": "plain"}, {"name": "qwen"}]}
    url, _ = model_server([], models=models, capabilities={"plain": NO_TOOLS})
    monkeypatch.setattr(OllamaProvider, "default_url", url)
    monkeypatch.setattr(LMStudioProvider, "default_url", "http://127.0.0.1:1/v1")

    main(["doctor"])

    out = capsys.readouterr().out
    assert "1 model(s) to use: qwen" in out
    assert "no tool support: plain" in out


def test_approver():
    answers = iter(["", "y", "a"])
    approver = Approver(read=lambda prompt: next(answers))
    delete = ToolCall("1", "delete_object", {"target": "A"})

    assert approver(delete) is False
    assert approver(delete) is True
    assert approver(delete) is True  # answered "always"
    assert approver(delete) is True  # no further question
    assert Approver(auto=True)(delete) is True


def test_approver_declines_without_a_keyboard():
    def closed(prompt):
        raise EOFError

    assert Approver(read=closed)(ToolCall("1", "save_scene")) is False


def test_trim_history_removes_old_results_then_old_turns():
    messages = [{"role": "system", "content": "s"}]
    for turn in range(3):
        messages.append({"role": "user", "content": f"u{turn}"})
        messages.append({"role": "assistant", "content": ""})
        messages.append({"role": "tool", "content": "r" * 1000})

    trim_history(messages, budget=1600, keep_results=1)

    assert messages[0]["role"] == "system"
    assert messages[-1]["content"] == "r" * 1000
    assert sum(len(json.dumps(m)) for m in messages) <= 1600
    assert [m["content"] for m in messages if m["role"] == "user"][-1] == "u2"


def test_trim_history_keeps_the_current_turn_even_when_too_large():
    messages = [{"role": "system", "content": "s"}, {"role": "user", "content": "u" * 5000}]

    trim_history(messages, budget=100)

    assert len(messages) == 2


def test_trim_history_keeps_only_the_newest_result_when_one_turn_is_too_large():
    messages = [{"role": "system", "content": "s"}, {"role": "user", "content": "u"}]
    messages += [{"role": "tool", "content": str(n) * 1000} for n in range(4)]

    trim_history(messages, budget=1500)

    assert messages[-1]["content"] == "3" * 1000
    assert all("removed" in m["content"] for m in messages[2:-1])


@pytest.mark.parametrize("num_ctx", [4096, 8192, 32768])
def test_context_limits_fit_the_context(num_ctx):
    result_chars, history_chars = context_limits(num_ctx)

    assert 1500 <= result_chars <= 8000
    assert result_chars < history_chars
    assert history_chars / 3 + 2500 <= num_ctx
