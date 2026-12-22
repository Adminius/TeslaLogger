"""VM-only fake Tesla HTTPS server. Never use with real tokens or secrets."""
import base64
import json
import ssl
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlsplit

LOCK = threading.Lock()
STATS = {'code_exchanges': 0, 'refresh_exchanges': 0, 'vehicle_requests': 0, 'invalid_refresh': 0}
REFRESH = set()
CARS = [{'id': i, 'id_s': str(i), 'vehicle_id': i, 'vin': f'TEST000000000000{i}',
         'display_name': f'VM Test {i}', 'state': 'asleep', 'access_type': 'OWNER',
         'in_service': False, 'option_codes': ''} for i in (1, 2)]

def issue():
    seq = STATS['code_exchanges'] + STATS['refresh_exchanges']
    def enc(data): return base64.urlsafe_b64encode(json.dumps(data).encode()).decode().rstrip('=')
    access = enc({'alg': 'none', 'typ': 'JWT'}) + '.' + enc({'sub': 'vm-test-account', 'aud': 'test-client', 'exp': int(time.time()) + 3600, 'seq': seq}) + '.not-a-real-signature'
    refresh = 'fake-refresh-vm-' + str(seq)
    REFRESH.add(refresh)
    return {'access_token': access, 'refresh_token': refresh, 'expires_in': 3600, 'token_type': 'Bearer'}

class Handler(BaseHTTPRequestHandler):
    def log_message(self, *args): pass
    def send(self, status, value):
        body = json.dumps(value).encode()
        self.send_response(status)
        self.send_header('Content-Type', 'application/json')
        self.send_header('Content-Length', str(len(body)))
        self.end_headers()
        self.wfile.write(body)
    def do_POST(self):
        body = self.rfile.read(int(self.headers.get('Content-Length', '0')))
        form = parse_qs(body.decode())
        with LOCK:
            if self.path == '/oauth2/v3/token':
                grant = form.get('grant_type', [''])[0]
                if form.get('client_id') != ['test-client']: return self.send(401, {'error': 'invalid_client'})
                if grant == 'authorization_code' and form.get('client_secret') == ['test-secret']:
                    if form.get('code') == ['denied-code']: return self.send(400, {'error': 'invalid_auth_code'})
                    STATS['code_exchanges'] += 1
                    return self.send(200, issue())
                if grant == 'refresh_token':
                    refresh = form.get('refresh_token', [''])[0]
                    if refresh not in REFRESH:
                        STATS['invalid_refresh'] += 1
                        return self.send(401, {'error': 'login_required'})
                    REFRESH.remove(refresh)
                    STATS['refresh_exchanges'] += 1
                    return self.send(200, issue())
            self.send(404, {'error': 'unsupported_test_request'})
    def do_GET(self):
        path = urlsplit(self.path).path
        with LOCK:
            if path == '/stats': return self.send(200, STATS)
            if path == '/api/1/users/region': return self.send(200, {'response': {'fleet_api_base_url': 'https://fleet-api.prd.eu.vn.cloud.tesla.com'}})
            if path == '/api/1/vehicles':
                STATS['vehicle_requests'] += 1
                return self.send(200, {'response': CARS, 'count': len(CARS)})
            if path.startswith('/api/1/vehicles/'):
                return self.send(200, {'response': CARS[0]})
            self.send(404, {'error': 'unsupported_test_request'})

context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
context.load_cert_chain('/harness/mock-tesla.crt', '/harness/mock-tesla.key')
secure = ThreadingHTTPServer(('0.0.0.0', 443), Handler)
secure.socket = context.wrap_socket(secure.socket, server_side=True)
threading.Thread(target=secure.serve_forever, daemon=True).start()
print('Mock Tesla HTTPS ready; only fake credentials accepted', flush=True)
ThreadingHTTPServer(('0.0.0.0', 9080), Handler).serve_forever()
