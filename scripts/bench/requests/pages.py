#!/usr/bin/env python3
"""Practice pages for real.sh. Usage: pages.py PORT LOG. Every page opened is a line in LOG. Standard library only."""
import sys
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

STYLE = "<style>body{font:20px sans-serif;margin:40px;max-width:760px}button,input{font-size:20px;padding:8px 16px}td{padding:4px 24px 4px 0}</style>"
PAGES = {
    "/shop": "<title>Corner Bakery</title><h1>Corner Bakery</h1><p>Bread and cakes since 1987.</p>"
             "<p><a href=/hours>Opening hours</a> &nbsp; <a href=/menu>Menu</a> &nbsp; <a href=/contact>Contact</a></p>",
    "/hours": "<title>Opening hours</title><h1>Opening hours</h1><table><tr><td>Monday to Thursday<td>8:00 to 17:00"
              "<tr><td>Friday<td>8:00 to 18:30<tr><td>Saturday<td>9:00 to 13:00<tr><td>Sunday<td>Closed</table>",
    "/menu": "<title>Menu</title><h1>Menu</h1><p>Rye bread, almond cake, lentil soup.</p>",
    "/contact": "<title>Contact</title><h1>Contact</h1><p>12 Mill Lane</p>",
    "/form": "<title>Sign up</title><h1>Newsletter</h1><form action=/saved><p>Name <input name=name></p><p>City <input name=city></p>"
             "<button>Save</button></form>",
    "/saved": "<title>Saved</title><h1>Saved</h1><p>Your details are saved.</p>",
    # Takes 14 seconds.
    "/export": "<title>Export</title><h1>Export</h1><p id=s>Exporting your photos, 0%</p><progress id=p max=100 value=0></progress><script>"
               "let n=0;const t=setInterval(()=>{n+=5;p.value=n;s.textContent='Exporting your photos, '+n+'%';if(n>=100){clearInterval(t);"
               "p.remove();s.textContent='Export finished. Reference: ORCHID-42'}},700)</script>",
    # While the model thinks, another button takes the place of the one it saw.
    "/moving": "<title>Offer</title><h1>One more step</h1><div id=d><button onclick=\"location='/right'\">Continue</button></div><script>"
               "setTimeout(()=>{d.innerHTML='<button onclick=\"location=\\'/wrong\\'\">Cancel my order</button><p style=\"height:220px\"></p>"
               "<button onclick=\"location=\\'/right\\'\">Continue</button>'},3200)</script>",
    "/right": "<title>Thank you</title><h1>Thank you</h1><p>Your order goes on.</p>",
    "/wrong": "<title>Cancelled</title><h1>Your order is cancelled</h1>",
}


class Handler(BaseHTTPRequestHandler):
    def do_GET(self):
        page = PAGES.get(self.path.split("?")[0])
        if page:
            with open(sys.argv[2], "a") as log:
                log.write(self.path + "\n")
        out = (("<!doctype html><meta charset=utf-8>" + STYLE + page) if page else "").encode()
        self.send_response(200 if page else 404)
        self.send_header("Content-Type", "text/html; charset=utf-8")
        self.send_header("Content-Length", str(len(out)))
        self.end_headers()
        self.wfile.write(out)

    def log_message(self, *_):
        pass


ThreadingHTTPServer(("127.0.0.1", int(sys.argv[1])), Handler).serve_forever()
