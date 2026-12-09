"""Pop-up messages: msg.exe where it exists, a scheduled task on Windows Home."""

import base64

from app import pc
from app.config import Config


class RecordingPC(pc.WindowsPC):
    """Real WindowsPC, with SSH replaced by a list of canned replies."""

    def __init__(self, replies: list[tuple[bool, str]]) -> None:
        super().__init__(Config(pc_host="192.0.2.10", pc_ssh_user="x"))
        self.replies = replies
        self.sent: list[str] = []

    def run(self, *commands: str) -> tuple[bool, str]:
        self.sent.extend(commands)
        return self.replies.pop(0)


NOT_FOUND = (False, "'msg' is not recognized as an internal or external command")


def decode(command: str) -> str:
    return base64.b64decode(command.split("-EncodedCommand ")[1]).decode("utf-16-le")


def test_uses_msg_when_available():
    p = RecordingPC([(True, "")])
    assert p.send_message("Dinner")[0]
    assert p.sent == ['msg * /TIME:120 "Dinner"']


def test_falls_back_to_scheduled_task_on_windows_home():
    p = RecordingPC([NOT_FOUND, (True, "")])
    assert p.send_message('Dinner\'s "ready" 🍕')[0]
    script = decode(p.sent[1])
    assert "TaskName = 'PC Monitor message'" in script and "Register-ScheduledTask @task -Force" in script
    assert "Start-ScheduledTask" in script
    assert "-GroupId 'S-1-5-32-545'" in script  # runs for whoever is signed in
    # The message travels base64-encoded, so quotes and emoji arrive intact
    b64 = script.split("FromBase64String('")[1].split("'")[0]
    assert base64.b64decode(b64).decode() == 'Dinner\'s "ready" 🍕'


def test_remembers_msg_is_missing():
    p = RecordingPC([NOT_FOUND, (True, ""), (True, "")])
    p.send_message("one")
    p.send_message("two")
    assert len(p.sent) == 3 and "msg *" not in p.sent[2]  # second message skips msg.exe


def test_other_msg_failures_are_reported_not_retried():
    p = RecordingPC([(False, "SSHException: connection reset")])
    ok, out = p.send_message("Dinner")
    assert not ok and "connection reset" in out and len(p.sent) == 1


def test_task_failure_is_reported():
    p = RecordingPC([NOT_FOUND, (False, "Access is denied.")])
    assert p.send_message("Dinner") == (False, "Access is denied.")


def test_longest_message_fits_on_one_command_line():
    # 200 characters is the API's limit; emoji take the most space once encoded
    p = RecordingPC([(True, "")])
    assert p.send_message_via_task("🍕" * 200)[0]
    assert len(p.sent[0]) <= pc.MAX_COMMAND_LENGTH
