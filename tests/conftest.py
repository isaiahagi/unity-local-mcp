import pytest
from fake_unity import FakeUnity


@pytest.fixture(autouse=True)
def isolated_environment(monkeypatch, tmp_path):
    """Never let a test find the developer's real Unity editor."""
    for name in (
        "UNITY_MCP_PORT",
        "UNITY_MCP_TOKEN",
        "UNITY_MCP_PROJECT",
        "UNITY_MCP_TOOLSETS",
        "UNITY_MCP_READ_ONLY",
    ):
        monkeypatch.delenv(name, raising=False)
    monkeypatch.setenv("UNITY_MCP_HOME", str(tmp_path / "home"))


@pytest.fixture
def home(tmp_path):
    return tmp_path / "home"


@pytest.fixture
def unity(home):
    """Start fake editors and close them after the test."""
    started: list[FakeUnity] = []

    def start(handler=None, **options):
        fake = FakeUnity(home, handler, **options)
        started.append(fake)
        return fake

    yield start
    for fake in started:
        fake.close()
