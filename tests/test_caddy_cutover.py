"""Test a real Caddy reload on loopback with a request held open on the old API."""
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import socket
import subprocess
import sys
import tempfile
import threading
import time
from urllib.request import urlopen


ROOT = Path(__file__).resolve().parents[1]
ARTIFACTS = ROOT / '.artifacts'
STARTED = threading.Event()
RELEASE = threading.Event()


class Backend(BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path == '/in-progress':
            STARTED.set()
            RELEASE.wait(15)
        payload = self.server.slot.encode('ascii')
        self.send_response(200)
        self.send_header('Content-Length', str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)

    def log_message(self, *_):
        pass


def local_port():
    with socket.socket() as listener:
        listener.bind(('127.0.0.1', 0))
        return listener.getsockname()[1]


def read(address, path):
    with urlopen('http://' + address + path, timeout=18) as response:
        return response.read().decode('ascii')


def ready(address):
    deadline = time.monotonic() + 10
    while time.monotonic() < deadline:
        try:
            if read(address, '/health/ready') == 'blue':
                return
        except OSError:
            time.sleep(.1)
    raise RuntimeError('Local proxy did not become ready.')


def main():
    caddy = str(Path(sys.argv[1]).resolve())
    ARTIFACTS.mkdir(exist_ok=True)
    fixture = Path(tempfile.mkdtemp(prefix='caddy-cutover-', dir=ARTIFACTS))
    proxy = f'127.0.0.1:{local_port()}'
    admin = f'127.0.0.1:{local_port()}'
    source = (ROOT / 'deploy/gateway/Caddyfile').read_text(encoding='utf8')
    env = dict(os.environ, XDG_DATA_HOME=str(fixture / 'data'), XDG_CONFIG_HOME=str(fixture / 'config'))
    with ExitStack() as lifecycle, ThreadPoolExecutor(max_workers=2) as pool:
        ports = {}
        for slot in ('blue', 'green'):
            backend = lifecycle.enter_context(ThreadingHTTPServer(('127.0.0.1', 0), Backend))
            backend.slot = slot
            lifecycle.callback(backend.shutdown)
            threading.Thread(target=backend.serve_forever, daemon=True).start()
            ports[slot] = backend.server_port

        def config(slot):
            path = fixture / f'{slot}.caddy'
            body = source.replace('{$RR_DOMAIN}', f'http://{proxy}')
            body = body.replace('api:8080', f'127.0.0.1:{ports[slot]}')
            path.write_text(f'{{\n admin {admin}\n}}\n' + body, encoding='utf8')
            return path

        blue, green = config('blue'), config('green')
        with (fixture / 'caddy.log').open('wb') as log:
            running = subprocess.Popen([caddy, 'run', '--config', str(blue), '--adapter', 'caddyfile'],
                                       stdout=log, stderr=subprocess.STDOUT, env=env)
            try:
                ready(proxy)
                slow = pool.submit(read, proxy, '/in-progress')
                if not STARTED.wait(8):
                    raise RuntimeError('The original backend did not receive the in-flight request.')
                subprocess.run([caddy, 'reload', '--address', admin, '--config', str(green), '--adapter', 'caddyfile'],
                               stdout=log, stderr=subprocess.STDOUT, timeout=10, check=True, env=env)
                if read(proxy, '/health/ready') != 'green' or slow.done():
                    raise RuntimeError('Cutover interrupted the original request or did not route new traffic.')
                RELEASE.set()
                if slow.result(timeout=5) != 'blue':
                    raise RuntimeError('The in-flight request did not complete on the original backend.')
                subprocess.run([caddy, 'reload', '--address', admin, '--config', str(blue), '--adapter', 'caddyfile'],
                               stdout=log, stderr=subprocess.STDOUT, timeout=10, check=True, env=env)
                if read(proxy, '/health/ready') != 'blue':
                    raise RuntimeError('Rollback did not restore the original backend.')
            finally:
                RELEASE.set()
                running.terminate()
                running.wait(timeout=10)
    report = {'realCaddy': True, 'loopbackOnly': True, 'inFlightRequestCompleted': True,
              'newRequestsReachedCandidate': True, 'rollbackRestoredOriginal': True, 'artifacts': str(fixture)}
    (ARTIFACTS / 'caddy-cutover-checks.json').write_text(json.dumps(report, indent=2), encoding='utf8')
    print('PASS actual Caddy cutover, active request completion, and rollback on loopback.')


if __name__ == '__main__':
    main()
