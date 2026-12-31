"""Hand off one completed Dot reply to the local reader without blocking on speech."""
import json
import os
from pathlib import Path
import subprocess
import uuid


def speak(answer, turn_id=None):
    if not isinstance(answer, str) or not answer.strip():
        return False
    data = Path(os.environ["LOCALAPPDATA"]) / "CodexReadAloud"
    settings = data / "settings.json"
    if settings.exists() and not json.loads(settings.read_text("utf-8-sig")).get("enabled", True):
        return False
    reader = Path.home() / ".codex/plugins/read-aloud/scripts/reader.ps1"
    if not reader.is_file():
        reader = data / "companion/scripts/reader.ps1"
    if not reader.is_file():
        raise FileNotFoundError("Local Read Aloud reader missing")
    payload = json.dumps(dict(hook_event_name="Stop", session_id="Dot",
        turn_id=str(turn_id or uuid.uuid4()), last_assistant_message=answer),
        ensure_ascii=False).encode("utf-8")
    exe = Path(os.environ["SystemRoot"]) / "System32/WindowsPowerShell/v1.0/powershell.exe"
    proc = subprocess.Popen([str(exe), "-NoProfile", "-NonInteractive", "-ExecutionPolicy",
        "Bypass", "-File", str(reader), "-Mode", "Hook"], stdin=subprocess.PIPE,
        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
        creationflags=subprocess.CREATE_NO_WINDOW)
    with proc.stdin:
        proc.stdin.write(payload)
    return True
