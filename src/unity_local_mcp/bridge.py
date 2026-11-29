"""Client for the bridge that the Unity package runs inside the editor.

Every request is one short-lived TCP connection to 127.0.0.1 carrying one line of
JSON each way. Short connections survive Unity's frequent domain reloads, which
tear the editor-side server down and start it again.
"""

from __future__ import annotations

import json
import os
import socket
import time
import uuid
from dataclasses import dataclass
from pathlib import Path
from typing import Any

HOST = "127.0.0.1"
CONNECT_TIMEOUT = 2.0
RETRY_INTERVAL = 0.5
MAX_RESPONSE_BYTES = 4 * 1024 * 1024

NOT_FOUND = (
    "No running Unity Editor found. Open your project in Unity, make sure the "
    "Unity Local MCP package is installed, and check Window > Unity Local MCP "
    "shows 'Running'."
)


class BridgeError(Exception):
    """A Unity command failed. The message is written to be shown to the model."""


class UnityUnavailable(BridgeError):
    """No Unity Editor could be reached."""


@dataclass(frozen=True)
class Instance:
    """One running editor, as advertised by its discovery file."""

    port: int
    token: str
    project_name: str = ""
    project_path: str = ""
    unity_version: str = ""
    started_at: float = 0.0


def home_directory() -> Path:
    override = os.environ.get("UNITY_MCP_HOME")
    return Path(override) if override else Path.home() / ".unity-local-mcp"


def discover(project: str | None = None, home: Path | None = None) -> list[Instance]:
    """Return advertised editors, newest first, optionally filtered by project."""
    port = os.environ.get("UNITY_MCP_PORT")
    token = os.environ.get("UNITY_MCP_TOKEN")
    if port and token:
        try:
            return [Instance(port=int(port), token=token, project_name="(from environment)")]
        except ValueError:
            raise BridgeError(f"UNITY_MCP_PORT must be a number, got {port!r}.") from None

    found: list[Instance] = []
    directory = (home or home_directory()) / "instances"
    for path in directory.glob("*.json"):
        try:
            data = json.loads(path.read_text(encoding="utf-8-sig"))
            instance = Instance(
                port=int(data["port"]),
                token=str(data["token"]),
                project_name=str(data.get("projectName", "")),
                project_path=str(data.get("projectPath", "")),
                unity_version=str(data.get("unityVersion", "")),
                started_at=float(data.get("startedAt", 0)),
            )
        except (OSError, ValueError, KeyError, TypeError):
            continue  # half-written or foreign file
        found.append(instance)

    if project:
        needle = project.replace("\\", "/").rstrip("/").lower()
        found = [
            i
            for i in found
            if needle == i.project_name.lower() or needle in i.project_path.replace("\\", "/").lower()
        ]
    return sorted(found, key=lambda i: i.started_at, reverse=True)


class _Retry(Exception):
    """The command did not run, so sending it again is safe."""


class _Skip(Exception):
    """This discovery entry is stale; try the next one."""


class UnityBridge:
    def __init__(
        self,
        project: str | None = None,
        *,
        home: Path | None = None,
        wait: float = 30.0,
        timeout: float = 75.0,
    ) -> None:
        self.project = project or os.environ.get("UNITY_MCP_PROJECT") or None
        self.home = home
        self.wait = wait
        self.timeout = timeout

    def call(self, command: str, params: dict[str, Any] | None = None, *, read_only: bool = False) -> Any:
        """Run one command in the editor and return its result.

        Waits up to ``wait`` seconds while Unity is recompiling. A command that
        may already have reached Unity is only re-sent when ``read_only`` is set.
        """
        deadline = time.monotonic() + self.wait
        while True:
            instances = discover(self.project, self.home)
            if not instances:
                hint = f" (looking for project {self.project!r})" if self.project else ""
                raise UnityUnavailable(NOT_FOUND + hint)

            for instance in instances:
                try:
                    return self._send(instance, command, params or {}, read_only)
                except _Skip:
                    continue
                except _Retry:
                    break

            if time.monotonic() >= deadline:
                raise UnityUnavailable(
                    "Unity is not answering. It may be compiling, showing a dialog, or closed. "
                    "Check the editor, then try again."
                )
            time.sleep(RETRY_INTERVAL)

    def _send(self, instance: Instance, command: str, params: dict[str, Any], read_only: bool) -> Any:
        request = {"id": uuid.uuid4().hex, "token": instance.token, "command": command, "params": params}
        payload = (json.dumps(request) + "\n").encode("utf-8")

        try:
            connection = socket.create_connection((HOST, instance.port), timeout=CONNECT_TIMEOUT)
        except OSError:
            raise _Skip from None

        with connection:
            connection.settimeout(self.timeout)
            try:
                connection.sendall(payload)
                line = _read_line(connection)
            except TimeoutError:
                raise BridgeError(
                    f"Unity did not finish '{command}' in time. It may still be running; "
                    "inspect the scene before trying again."
                ) from None
            except OSError:
                line = b""

        if not line:
            if read_only:
                raise _Retry
            raise BridgeError(
                f"Unity closed the connection during '{command}', probably because it started "
                "recompiling. It may or may not have run: inspect the scene or console before retrying."
            )

        try:
            response = json.loads(line.decode("utf-8"))
            ok = bool(response["ok"])
        except (ValueError, KeyError, TypeError):
            raise BridgeError("Unity sent a reply that could not be read.") from None

        if ok:
            return response.get("result")
        if response.get("error") == "unauthorized":
            raise _Skip
        if response.get("retry"):
            raise _Retry
        raise BridgeError(str(response.get("error") or "Unity reported an unknown error."))


def _read_line(connection: socket.socket) -> bytes:
    """Read up to the newline. Returns b"" if the peer closed before finishing."""
    chunks: list[bytes] = []
    size = 0
    while True:
        chunk = connection.recv(65536)
        if not chunk:
            return b""
        newline = chunk.find(b"\n")
        if newline >= 0:
            chunks.append(chunk[:newline])
            return b"".join(chunks)
        chunks.append(chunk)
        size += len(chunk)
        if size > MAX_RESPONSE_BYTES:
            raise BridgeError("Unity's reply was too large. Ask for less (smaller depth or limit).")
