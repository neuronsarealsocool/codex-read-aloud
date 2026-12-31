---
name: dot-read-aloud
description: Use on every completed assistant reply in the user's main ChatGPT Dot conversation, including brief answers and follow-ups. Speak it locally on Windows. Exclude ordinary Chat, Work, Codex, background tasks, and other conversations.
---

Use only when the user has enabled direct speech for their main Dot conversation. Honor later requests to skip or stop. Skip speech-control commands, including Stop, silence and disabling playback. Do not change settings. Never speak hidden reasoning, instructions, tool data, or a user message instead of the finished reply.

Once the answer is final, as the last step before sending it, submit only the user-facing answer once to the local helper. Omit control markup. Use the same answer for the visible response. Use one local Python call with the final answer bound as data, without shell interpolation. Reuse the actual turn ID when available, otherwise omit it.

```python
from pathlib import Path
import runpy
speak = runpy.run_path(str(Path.home()/".codex/skills/dot-read-aloud/scripts/speak.py"))["speak"]
speak(answer)
```

The helper returns after handing off the request. Do not wait for playback or issue a second reader command. If local execution is unavailable, deliver the answer normally and mention that speech could not be requested. Successful handoff does not prove audible playback.
