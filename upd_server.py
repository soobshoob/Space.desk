import http.server, json, hashlib, os, sys
exe = sys.argv[1]; ver = sys.argv[2]; port = int(sys.argv[3])
class H(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a): pass
    def do_GET(self):
        mode = open('mode.txt').read().strip() if os.path.exists('mode.txt') else 'ok'
        data = open(exe, 'rb').read()
        if self.path == '/latest' and mode.isdigit():
            self.send_response(int(mode)); self.send_header('Content-Length', '0'); self.end_headers(); return
        if self.path == '/latest':
            sha = hashlib.sha256(data).hexdigest()
            if mode == 'badsum': sha = '0' * 64
            v = '1.0.0' if mode == 'old' else ver
            body = json.dumps({'tag_name': 'v' + v, 'assets': [{'name': 'Space.desk-Setup.exe', 'size': len(data), 'digest': 'sha256:' + sha, 'browser_download_url': 'http://127.0.0.1:%d/dl/Space.desk-Setup.exe' % port}]}).encode()
            self.send_response(200); self.send_header('Content-Length', str(len(body))); self.end_headers(); self.wfile.write(body)
        elif self.path.startswith('/dl/'):
            self.send_response(200); self.send_header('Content-Length', str(len(data))); self.end_headers(); self.wfile.write(data)
        else: self.send_response(404); self.end_headers()
http.server.ThreadingHTTPServer(('127.0.0.1', port), H).serve_forever()
