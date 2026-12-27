"""Check task postconditions on one screenshot without performing any action."""

from bootstrap import configure_runtime

configure_runtime()

from maa.agent.agent_server import AgentServer
from maa.custom_recognition import CustomRecognition

from common import param_dict
from maa_ops import check_frame


@AgentServer.custom_recognition("TaskCompletionGuard")
class TaskCompletionGuard(CustomRecognition):
    def analyze(self, context, argv):
        param = param_dict(argv.custom_recognition_param)
        if not isinstance(param, dict):
            return self._miss("invalid_parameters")
        required, absent = param.get("required"), param.get("absent")
        if not isinstance(required, list) or not required or not isinstance(absent, list):
            return self._miss("invalid_parameters")
        if any(not isinstance(name, str) or not name or name == argv.node_name for name in required + absent):
            return self._miss("invalid_node_names")

        evidence = check_frame(context, argv.image, required=required, absent=absent, check_enabled=True)
        if not evidence.passed:
            return self._miss(evidence.reason, evidence.checks, evidence.node)
        if evidence.box is None:
            return self._miss("missing_page_box", evidence.checks)
        return CustomRecognition.AnalyzeResult(box=evidence.box, detail={"complete": True, "checks": evidence.checks})

    @staticmethod
    def _miss(reason, checks=None, node=None):
        return CustomRecognition.AnalyzeResult(
            box=None,
            detail={"complete": False, "reason": reason, "node": node, "checks": checks or []},
        )
