"""Sub-link list and repeated text of the knowledge base import, against a small local web server. Hidden, no internet.
Usage: python tests/run_links.py <Skippy.exe with dev tools>"""
import http.server, os, subprocess, sys, tempfile, threading

PAGE = ("<html><body><nav><a href='/study/x'>Menu</a></nav><h2>N5</h2><a href='/kanji/%E4%BA%BA'>人</a><a href='/kanji/%E4%B8%80'>一</a>"
        "<h2>N4</h2><a href='/kanji/x'>x</a><a href='/lists/other'>Other</a><a href='https://example.com/'>e</a></body></html>").encode()


WORD = ("<html><body><ul><li>Quick search</li><li>Kanji search</li><li>Word search</li><li>Site search of everything</li></ul>"
        "<h1>Word {0}</h1><div>Strokes:</div><div>{0}</div><p>Word number {0} has a text of its own, long enough to be a page.</p>"
        "<div class='help'>This help text is the same on every page of the site and nobody needs it.</div></body></html>")


class Page(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        body = b"" if self.path == "/robots.txt" else WORD.format(self.path[6:]).encode() if self.path.startswith("/word/") else PAGE
        self.send_response(200)
        self.send_header("Content-Type", "text/html; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, *args):
        pass


web = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Page)
threading.Thread(target=web.serve_forever, daemon=True).start()
with tempfile.TemporaryDirectory() as work:
    out = os.path.join(work, "out.txt")
    env = dict(os.environ, SKIPPY_TEST_PROFILE="links", QT_QPA_PLATFORM="offscreen",
               SKIPPY_TEST_URL=f"http://127.0.0.1:{web.server_port}/lists/kanji")
    code = subprocess.run([os.path.abspath(sys.argv[1]), "--test-windows", out, work, "links"], env=env, timeout=100).returncode
    print(open(out, encoding="utf8").read() if os.path.exists(out) else f"no result, exit {code}")
sys.exit(code)
