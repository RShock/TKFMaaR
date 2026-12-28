import os
import sys

from bootstrap import configure_runtime

configure_runtime()

from maa.agent.agent_server import AgentServer
from maa.tasker import Tasker

import stamina  # noqa: F401
import training  # noqa: F401
import recruitment  # noqa: F401
import interaction  # noqa: F401
import dispatch_hours  # noqa: F401
import daily_shop  # noqa: F401
import guild_reward  # noqa: F401
import alchemy  # noqa: F401
import completion  # noqa: F401
import recovery  # noqa: F401
import task_rewards  # noqa: F401
import character_upgrade  # noqa: F401
import character_roster  # noqa: F401
import daily_affairs  # noqa: F401

# Developer builds only. The distributable does not contain the battle module.
BATTLE_ASSIST_ENABLED = False
if BATTLE_ASSIST_ENABLED:
    import battle_assist  # noqa: F401


def main():
    if len(sys.argv) < 2:
        print("Usage: python main.py <socket_id>")
        print("socket_id is provided by AgentIdentifier.")
        sys.exit(1)

    # Match the desktop startup policy. Leaving the native log directory unset
    # keeps the Agent from opening and rotating the frontend's trace file.
    if os.environ.get("TKFM_NATIVE_TRACE") == "1":
        Tasker.set_log_dir("./debug")

    socket_id = sys.argv[-1]

    AgentServer.start_up(socket_id)
    AgentServer.join()
    AgentServer.shut_down()


if __name__ == "__main__":
    main()
