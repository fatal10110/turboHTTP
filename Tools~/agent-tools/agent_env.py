"""Shared environment of the agent tools (look.py, issue_slice.py, issue_search.py, pr_search.py).

Where the primary checkout, the lanewright run state and the tool caches live, which GitHub
repository the tools query, and how a tool carries a stopping run's STOP signal. The lane
runner itself is the lanewright plugin (`.lanewright/profile.json`); nothing here talks to it
except `stop_banner`, which runs its `stopcheck`.

Environment overrides: LW_STATE (the lanewright state directory, also read by `lw`),
AGENT_TOOLS_REPO (the primary checkout), AGENT_TOOLS_CACHE (the cache directory),
AGENT_TOOLS_GH (the gh binary, for tests).
"""

import os
import subprocess
from pathlib import Path

WORKTREES_DIR = "turboHTTP-worktrees"
GH_REPO = "fatal10110/turboHTTP"


def _repo_root():
    """The primary turboHTTP checkout: $AGENT_TOOLS_REPO, else the checkout holding this script.

    A copy of this script inside a lane worktree (turboHTTP-worktrees/wf-x/Tools~/...)
    still resolves to the primary checkout next to turboHTTP-worktrees/.
    """
    env = os.environ.get("AGENT_TOOLS_REPO")
    if env:
        return Path(env)
    here = Path(__file__).resolve().parents[2]
    if here.parent.name == WORKTREES_DIR:
        return here.parent.parent / "turboHTTP"
    return here


REPO_ROOT = _repo_root()
# lanewright's default state directory for this profile: <worktrees>/.lanewright.
DEFAULT_STATE = str(REPO_ROOT.parent / WORKTREES_DIR / ".lanewright")


def state_dir():
    return Path(os.environ.get("LW_STATE") or DEFAULT_STATE)


def cache_root():
    """Where the GitHub caches live: outside the repository, next to the run state."""
    return Path(os.environ.get("AGENT_TOOLS_CACHE") or (state_dir() / ".cache"))


def gh_binary():
    return os.environ.get("AGENT_TOOLS_GH", "gh")


def _lw_cli(state):
    """The `lw` entry point the resolved profile names (lw profile --write puts it in <state>/profile.json)."""
    import json

    try:
        cli = json.loads((state / "profile.json").read_text()).get("cli")
    except (OSError, ValueError, AttributeError):
        return None
    return cli if isinstance(cli, str) and os.path.exists(cli) else None


def stop_banner(paths):
    """'### STOP ...' when a path lies in a lane worktree of a stopping run, else ''.

    Lets tools an agent runs anyway (look.py) carry the stop signal, so no agent spends a turn
    of its own checking for it. Asks `lw stopcheck` (exit 3 and the banner on stdout); with no
    resolved profile, no node or any other failure it answers '' (no run, nothing to stop).
    """
    state = state_dir()
    cli = _lw_cli(state)
    want = [os.path.realpath(p) for p in paths if p]
    if not cli or not want:
        return ""
    try:
        r = subprocess.run(["node", cli, "--state", str(state), "stopcheck", *want],
                           capture_output=True, text=True, timeout=20)
    except (OSError, subprocess.SubprocessError):
        return ""
    return r.stdout.strip() if r.returncode == 3 else ""
