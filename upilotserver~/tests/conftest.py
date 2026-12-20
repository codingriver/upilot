"""Never let Server tests observe the developer's shared user settings."""
from pathlib import Path
import os
import tempfile

import pytest

# Module imports load config before fixtures run, so isolate collection as well.
_collection_home = tempfile.TemporaryDirectory(prefix="upilot-user-settings-tests-")
_original_home_environment = {key: os.environ.get(key) for key in ("HOME", "USERPROFILE")}
for _key in _original_home_environment:
    os.environ[_key] = _collection_home.name

from upilot_mcp import user_settings  # noqa: E402 -- home isolation must precede package import.


_original_settings_path = user_settings._user_settings_path
user_settings._user_settings_path = lambda: Path(_collection_home.name) / "settings.json"


@pytest.fixture(autouse=True)
def user_settings_file(tmp_path, monkeypatch):
    home = tmp_path / "user"
    path = home / ".upilot" / "settings.json"
    path.parent.mkdir(parents=True)
    # Subprocess-based config tests must be isolated before importing config too.
    monkeypatch.setenv("USERPROFILE", str(home))
    monkeypatch.setenv("HOME", str(home))
    monkeypatch.setattr(user_settings, "_user_settings_path", lambda: path)
    user_settings._diagnostics.flush()
    user_settings._failed_paths.clear()
    yield path
    user_settings._diagnostics.flush()
    user_settings._failed_paths.clear()


def pytest_unconfigure(config):
    user_settings._user_settings_path = _original_settings_path
    for key, value in _original_home_environment.items():
        if value is None:
            os.environ.pop(key, None)
        else:
            os.environ[key] = value
    _collection_home.cleanup()
