"""Synthetic TLS peers for the integration flow test. Run only on an isolated network."""
import json
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from socketserver import StreamRequestHandler, ThreadingTCPServer
import ssl
from threading import Thread

ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
ctx.load_cert_chain('/fixture/fixture.pem', '/fixture/fixture.key')


def append(name, value):
    with Path('/capture', name).open('ab') as stream:
        stream.write(value + b'\n')


class Model(BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path != '/api/tags':
            self.send_error(404)
            return
        self.send_json({'models': [{'name': 'synthetic-audit'}]})

    def do_POST(self):
        if self.path != '/api/generate':
            self.send_error(404)
            return
        if self.headers.get('Transfer-Encoding') == 'chunked':
            chunks = []
            while size := int(self.rfile.readline(24).strip(), 16):
                chunks.append(self.rfile.read(size))
                self.rfile.read(2)
            payload = json.loads(b''.join(chunks))
        else:
            payload = json.loads(self.rfile.read(int(self.headers['Content-Length'])))
        if payload['model'] != 'synthetic-audit' or payload['stream'] is not False:
            self.send_error(422)
            return
        append('model.log', json.dumps({'model': payload['model'], 'characters': len(payload['prompt']),
            'matches': 'Synthetic approved material' in payload['prompt']}).encode())
        self.send_json({'response':'Синтетический вывод стенда по утверждённому материалу.'})

    def send_json(self, response):
        body = json.dumps(response).encode()
        self.send_response(200)
        self.send_header('Content-Type','application/json')
        self.send_header('Content-Length', str(len(body)))
        self.end_headers()
        self.wfile.write(body)


class Smtp(StreamRequestHandler):
    def handle(self):
        def line(value): self.wfile.write(value + b'\r\n')
        tls = False
        line(b'220 audit-fixture test SMTP')
        while line_bytes := self.rfile.readline(65536):
            raw = line_bytes.rstrip(b'\r\n')
            op, _, arg = raw.partition(b' ')
            if op in (b'EHLO', b'HELO'):
                self.wfile.write(b'250-audit-fixture\r\n250 SIZE 1048576\r\n' if tls else
                    b'250-audit-fixture\r\n250 STARTTLS\r\n')
            elif op == b'STARTTLS':
                line(b'220 Ready')
                tls = True
                sock = ctx.wrap_socket(self.connection, server_side=True)
                self.rfile = sock.makefile('rb')
                self.wfile = sock.makefile('wb', buffering=0)
            elif op in (b'MAIL', b'RCPT', b'RSET') and tls:
                if op == b'RCPT': append('smtp.log', raw)
                line(b'250 OK')
            elif op == b'DATA' and tls:
                line(b'354 Send data')
                data = []
                while piece := self.rfile.readline(65536):
                    if piece == b'.\r\n': break
                    data.append(piece)
                append('smtp.log', b''.join(data))
                line(b'250 Message accepted')
            elif op == b'QUIT':
                line(b'221 Closing')
                break
            else:
                line(b'530 STARTTLS required')


class Syslog(StreamRequestHandler):
    def setup(self):
        self.request = ctx.wrap_socket(self.request, server_side=True)
        super().setup()

    def handle(self):
        count = bytearray()
        while (part := self.rfile.read(1)) not in (b'', b' ') and len(count) < 8:
            count.extend(part)
        if count.isdigit():
            body = self.rfile.read(int(count))
            if int(count) == len(body): append('syslog.log', body)


model = ThreadingHTTPServer(('0.0.0.0', 9443), Model)
model.socket = ctx.wrap_socket(model.socket, server_side=True)
syslog = ThreadingTCPServer(('0.0.0.0', 9651), Syslog)
Thread(target=model.serve_forever, daemon=True).start()
Thread(target=syslog.serve_forever, daemon=True).start()
ThreadingTCPServer(('0.0.0.0', 9587), Smtp).serve_forever()
