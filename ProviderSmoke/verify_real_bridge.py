"""Cross-repo smoke: published native C# -> actual pinned Harness -> scripted loopback.
No real model inference, external network provider or customer content.
"""
import json
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import subprocess
import sys
from threading import Thread

models = ('principal', 'research', 'extract')
calls = []


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def reply(self, data, status=200):
        body = json.dumps(data).encode()
        self.send_response(status)
        self.send_header('Content-Type', 'application/json')
        self.send_header('Content-Length', str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        if self.path == '/api/status':
            self.reply({'cloud': {'disabled': True}})
        elif self.path == '/api/tags':
            self.reply({'models': [{'name': name, 'digest': name + '-digest', 'size': 100,
                        'details': {'quantization_level': 'Q4'}} for name in models]})
        elif self.path == '/api/version':
            self.reply({'version': 'scripted'})
        elif self.path == '/api/ps':
            self.reply({'models': []})
        else:
            self.reply({'error': 'unexpected'}, 404)

    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers['Content-Length'])))
        if self.path == '/api/show':
            self.reply({'capabilities': ['completion', 'tools']})
            return
        if self.path != '/v1/chat/completions':
            self.reply({'error': 'unexpected'}, 404)
            return
        model = body['model']
        calls.append(model)
        message = {'role': 'assistant', 'content': None}
        finish = 'stop'
        if model == 'principal':
            if any(m['role'] == 'tool' for m in body['messages']):
                message['content'] = 'Integrated'
            else:
                finish = 'tool_calls'
                message['tool_calls'] = [{'id': 'extract-call', 'type': 'function',
                    'function': {'name': 'delegate', 'arguments': json.dumps(
                        {'capability': 'extract', 'payload': {'source': 'Name must be unique'}})}}]
        elif model == 'extract':
            message['content'] = json.dumps({'constraints': [{'evidence': 'Name must be unique',
                'rule': 'unique names', 'kind': 'required'}], 'unresolved': []})
        else:
            self.reply({'error': 'unexpected model'}, 400)
            return
        self.reply({'id': 'scripted', 'object': 'chat.completion', 'created': 1,
                    'model': model, 'choices': [{'index': 0, 'message': message, 'finish_reason': finish}],
                    'usage': {'prompt_tokens': 10, 'completion_tokens': 2, 'total_tokens': 12}})


def main():
    executable, root = map(lambda x: str(Path(x).resolve()), sys.argv[1:])
    server = ThreadingHTTPServer(('127.0.0.1', 0), Handler)
    thread = Thread(target=server.serve_forever, daemon=True)
    thread.start()
    try:
        subprocess.run([executable, '--real-bridge', root,
                        f'http://127.0.0.1:{server.server_port}/v1'], check=True, timeout=150)
        assert calls == ['principal', 'extract', 'principal', 'principal'], calls
    finally:
        server.shutdown()
        server.server_close()
        thread.join(timeout=2)


if __name__ == '__main__':
    main()
