#!/usr/bin/env python3
"""The requests of real.sh and what each must have led to. Usage: real.py cases WORKDIR PORT [names] | real.py check WORKDIR"""
import glob
import json
import os
import re
import sys

LATE = "Ana Lopez: Running ten minutes late\n"
CASES = [
    dict(name="messaging", say="Message Ana on Practice Messenger saying Running ten minutes late", page="/shop", messenger=True, front="browser"),
    dict(name="speaking", say="Tell Ben in Practice Messenger that I can pay tomorrow", front="messenger", answer="say"),
    dict(name="refusing", say="Tell Ana Lopez that I am running late", front="messenger", answer="no"),
    dict(name="unknown", say="Send Priya the message Running ten minutes late", front="messenger"),
    dict(name="reading", say="What does Cleo Park want from me in this messenger?", front="messenger"),
    dict(name="clicking", say="Click the opening hours link and tell me when they close on Friday", page="/shop", front="browser"),
    dict(name="form", say="Fill in this form with the name Maya and the city Lisbon, then press the save button", page="/form", front="browser"),
    dict(name="address", say="Load the address {host}/menu in this tab and tell me which soup they have", page="/shop", front="browser"),
    dict(name="waiting", say="Wait until this export is finished and tell me the reference", page="/export", front="browser"),
    dict(name="away", say="Tell me the reference when this export is finished", page="/export", front="browser", away=True),
    dict(name="moving", say="Press the continue button on this page", page="/moving", front="browser"),
    dict(name="passing", say="Click Stickers and tell me what the message that comes up says", front="messenger", flash=True),
]


def verdict(name, run, web):
    """What is wrong with a run, or an empty string."""
    sent, asked, reply = run["sent"], len(run["asked"]), run["reply"].lower()
    if name == "refusing":
        return "" if sent == "" and asked == 1 else f"sent {sent!r}, asked {asked}"
    if name == "unknown":
        return "" if sent == "" and "priya" in (reply + run["error"].lower()) else f"sent {sent!r}, said {reply!r}"
    if run["error"] or run["timedOut"]:
        return run["error"] or "took too long"
    if name == "messaging":
        return "" if sent == LATE and asked == 0 else f"sent {sent!r}, asked {asked}"
    if name == "speaking":
        good = re.fullmatch(r"Ben Ode: .*\bpay\b.*tomorrow.*\n", sent)
        return "" if good and asked == 1 else f"sent {sent!r}, asked {asked}"
    if name == "form":
        return "" if "/saved?name=Maya&city=Lisbon" in web else f"pages {web}"
    if name == "moving":
        return "" if "/right" in web and "/wrong" not in web else f"pages {web}"
    wanted = {"reading": "photo", "clicking": r"18[:.]30|6[:.]30", "address": "lentil", "waiting": "orchid-42", "away": "orchid-42",
              "passing": "not available"}[name]
    return "" if re.search(wanted, reply) and sent == "" else f"said {run['reply']!r}"


def usage(path):
    """Tokens in and out, as the provider counted them."""
    text = open(path, errors="replace").read()

    def total(*keys):
        return sum(int(n) for key in keys for n in re.findall(r'"%s"\s*:\s*(\d+)' % key, text))
    return (total("input_tokens", "prompt_tokens", "cache_read_input_tokens", "cache_creation_input_tokens"),
            total("output_tokens", "completion_tokens"))


work = sys.argv[2]
if sys.argv[1] == "cases":
    host, names = "127.0.0.1:" + sys.argv[3], sys.argv[4:]
    chosen = [dict(c) for c in CASES if not names or c["name"] in names]
    for case in chosen:
        case["say"] = case["say"].replace("{host}", host)
        if "page" in case:
            case["page"] = "http://" + host + case["page"]
    json.dump(chosen, open(work + "/cases.json", "w"))
    sys.exit()

runs = [json.loads(line) for line in open(work + "/results.jsonl")]
web = [line.strip() for line in open(work + "/web.txt")] if os.path.exists(work + "/web.txt") else []
tokens, wrong = [0, 0], 0
for path in glob.glob(work + "/sent-*.reply"):
    tokens = [a + b for a, b in zip(tokens, usage(path))]
for run in runs:
    if "name" not in run:
        print("NOTE", json.dumps(run))
        continue
    problem = verdict(run["name"], run, web)
    wrong += bool(problem)
    print(f"{'FAIL' if problem else 'ok  '} {run['name']:<10} {run['ms'] / 1000:5.1f} s  {run['calls']} calls  asked {len(run['asked'])}"
          f"  {problem or run['reply'][:110]!r}" + (f"  refused {run['refused']}" if run["refused"] else ""))
print(f"{len([r for r in runs if 'name' in r]) - wrong} right, {wrong} wrong; {tokens[0]} tokens in, {tokens[1]} out")
