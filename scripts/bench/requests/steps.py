#!/usr/bin/env python3
"""A stand-in model that plays fixed steps, for running whole requests against real windows with no model and no key.

Usage: steps.py PORT. The request's last word picks the script. A step such as {"press": "Ana"} is answered as a click on the
listed control whose name starts with those words, as a model would choose it from the list. Standard library only.
"""

import json
import re
import sys
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

THINKING = 0.4  # a fast model's time to its first action, so windows have time to change under it
SLOW = {"passing": 2.5, "overtaken": 2.5}  # a slower one, for what happens while it thinks


def key(name, message=None):
    return {"action": "key", "text": name, **({"message": message} if message else {})}


def words(text, message=None):
    return {"action": "type", "text": text, **({"message": message} if message else {})}


def go(page="practice"):
    return [key("cmd+l"), words("127.0.0.1:%s/%s" % (sys.argv[1], page)), key("return")]


GO = go()
FIND = [key("cmd+f", "Find Ana’s chat to send the message"), words("Ana", "Search for Ana to send her the message"),
        key("return", "Open the chat with Ana to send the message")]
SAY = [words("Running ten minutes late", "Type the message to send"), key("return", "Send the message")]
OPEN = [{"action": "open", "text": "Practice Messenger"}]

# Lists inside a script are actions the model returns together. A step marked "once" can't run and is offered one time.
SCRIPTS = {
    "search": GO,
    "together": [GO],
    "submitting": GO[:2] + [key("return", "Submit the address")],
    "messaging": OPEN + FIND + SAY,
    "chaining": OPEN + [FIND, SAY],
    "clicking": OPEN + [{"press": "Ben Ode", "message": "Open Ben’s chat to send the message"}] + SAY,
    "missing": OPEN + [{"action": "click", "control": 48, "once": True}, {"press": "Stickers"}, {"press": "Cleo Park"}] + SAY,
    "refusing": OPEN + FIND + SAY,
    "speaking": OPEN + FIND + SAY,
    "yielding": OPEN + FIND + SAY,
    "waiting": go("practice?later=3000") + [{"action": "wait", "seconds": 20, "message": "Waiting for the page"}],
    "away": go("practice?later=3000") + [{"action": "wait", "seconds": 20, "message": "Waiting for the page"}],
    "quiet": go() + [{"action": "wait", "seconds": 2, "message": "Waiting for the page"}],
    "overtaken": [go("practice?later=1200")],
    "passing": OPEN + [{"press": "Stickers"}, key("cmd+f")],
}
offered = set()
asked = {}  # requests per script
pictures = {}  # the most pictures one request of a script carried


def named(text):
    found = re.search(r"User request: [^\n]*?\b(%s)\b" % "|".join(SCRIPTS), text)
    return found.group(1) if found else "search"


def answer(body):
    """The next step after those the request says have run, so a step that was set aside is offered again."""
    text = "\n".join(strings(body))
    name = named(text)
    asked[name] = asked.get(name, 0) + 1
    pictures[name] = max(pictures.get(name, 0), len(re.findall(r"data:image/jpeg;base64,", text)))
    ran = re.search(r"Already executed this turn: (\[.*?\])\n", text)
    ran = json.loads(ran.group(1)) if ran else []
    # A step the person interrupted is chosen again. Here it is always the shortcut that opens the search field.
    done = len([step for step in ran if "The user took over" not in (step.get("message") or "")])
    for entry in SCRIPTS[name]:
        group = entry if isinstance(entry, list) else [entry]
        if group[0].get("once"):
            if name in offered:
                continue
            if done == 0:
                offered.add(name)
                return {k: v for k, v in group[0].items() if k != "once"}
        if done >= len(group):
            done -= len(group)
            continue
        left = [choose(step, text) for step in group[done:]]
        return left[0] if len(left) == 1 else {"steps": left}
    waits = [step.get("message") for step in ran if step["action"] == "wait"]
    return {"action": "done", "message": "Finished, asked %d, pictures %d, %s" % (asked[name], pictures[name], waits)}


def choose(step, text):
    step = dict(step)
    if "press" in step:
        wanted = step.pop("press")
        listed = re.search(r'^(\d+) \w+ "%s' % re.escape(wanted), text, re.MULTILINE)
        if not listed:
            return {"action": "done", "message": "No control is called " + wanted}
        step.update(action="click", control=int(listed.group(1)))
    return step


def strings(node):
    if isinstance(node, str):
        yield node
    elif isinstance(node, dict):
        for value in node.values():
            yield from strings(value)
    elif isinstance(node, list):
        for value in node:
            yield from strings(value)


class Handler(BaseHTTPRequestHandler):
    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers.get("Content-Length", 0))) or b"{}")
        time.sleep(SLOW.get(named("\n".join(strings(body))), THINKING))
        message = {"role": "assistant", "content": json.dumps(answer(body))}
        out = json.dumps({"choices": [{"message": message, "finish_reason": "stop"}]}).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(out)))
        self.end_headers()
        self.wfile.write(out)

    def do_GET(self):
        """The page the browser requests open, so they need no network."""
        page = b"<title>Practice page</title><h1>Practice page</h1>" if self.path.startswith("/practice") else b""
        if "later=" in self.path:  # it turns into another page a while after it opened
            page += b"<script>setTimeout(()=>{document.body.style.background='#123a6b';document.body.innerHTML='<h1>Ready</h1>'},%d)</script>" % int(self.path.split("later=")[1])
        self.send_response(200 if page else 404)
        self.send_header("Content-Type", "text/html")
        self.send_header("Content-Length", str(len(page)))
        self.end_headers()
        if self.command == "GET":
            self.wfile.write(page)

    do_HEAD = do_GET

    def log_message(self, *_):
        pass


ThreadingHTTPServer(("127.0.0.1", int(sys.argv[1])), Handler).serve_forever()
