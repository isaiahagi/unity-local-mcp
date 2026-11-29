"""A stand-in for the Unity bridge that speaks the same wire protocol."""

from __future__ import annotations

import json
import socketserver
import threading
from collections.abc import Callable
from pathlib import Path
from typing import Any

DROP = object()
"""Return this from a handler to close the connection without replying."""


class UnityError(Exception):
    def __init__(self, message: str, retry: bool = False) -> None:
        super().__init__(message)
        self.retry = retry


class FakeUnity:
    def __init__(
        self,
        home: Path,
        handler: Callable[[str, dict[str, Any]], Any] | None = None,
        *,
        name: str = "Demo",
        token: str = "secret",
        started_at: int = 1000,
    ) -> None:
        self.handler = handler or (lambda command, params: {"command": command})
        self.token = token
        self.requests: list[tuple[str, dict[str, Any]]] = []
        fake = self

        class Handler(socketserver.StreamRequestHandler):
            def handle(self) -> None:
                request = json.loads(self.rfile.readline())
                if request["token"] != fake.token:
                    self.reply({"ok": False, "error": "unauthorized"})
                    return
                fake.requests.append((request["command"], request["params"]))
                try:
                    result = fake.handler(request["command"], request["params"])
                except UnityError as error:
                    self.reply({"ok": False, "error": str(error), "retry": error.retry})
                    return
                if result is not DROP:
                    self.reply({"ok": True, "result": result})

            def reply(self, body: dict[str, Any]) -> None:
                self.wfile.write((json.dumps(body) + "\n").encode("utf-8"))

        self.server = socketserver.ThreadingTCPServer(("127.0.0.1", 0), Handler)
        self.server.daemon_threads = True
        self.port = self.server.server_address[1]
        write_instance(home, self.port, token, name=name, started_at=started_at)
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)
        self.thread.start()

    def close(self) -> None:
        self.server.shutdown()
        self.server.server_close()


def write_instance(home: Path, port: int, token: str, *, name: str = "Demo", started_at: int = 1000) -> None:
    folder = home / "instances"
    folder.mkdir(parents=True, exist_ok=True)
    (folder / f"{name}-{port}.json").write_text(
        json.dumps(
            {
                "protocol": 1,
                "port": port,
                "token": token,
                "projectName": name,
                "projectPath": f"C:/Projects/{name}",
                "unityVersion": "6000.0.0f1",
                "startedAt": started_at,
            }
        ),
        encoding="utf-8",
    )
