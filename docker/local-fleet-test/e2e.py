"""Runs only on the disposable VM, against fake Tesla credentials."""
import hashlib
import http.cookiejar
import json
import os
import re
import subprocess
import time
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
HOST = os.environ.get('TEST_HOST', '127.0.0.1')
BASE = f'http://{HOST}:8888/admin/'
CALLBACK = f'http://{HOST}:8934/tesla/auth/callback'
BACKEND = 'http://172.30.146.11:5000/'
VIN1, VIN2 = 'TEST0000000000001', 'TEST0000000000002'

class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args): return None
jar = http.cookiejar.CookieJar()
browser = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(jar), NoRedirect())

def check(test, message):
    if not test: raise AssertionError(message)

def request(url, data=None):
    body = None if data is None else urllib.parse.urlencode(data).encode()
    req = urllib.request.Request(url, body)
    try: response = browser.open(req, timeout=15)
    except urllib.error.HTTPError as error: response = error
    return response.status, response.read().decode(), response.headers

def page(car_id): return request(BASE + 'password_local.php?id=' + str(car_id))
def csrf(body):
    match = re.search(r'name="csrf" value="([a-f0-9]+)"', body)
    check(match is not None, 'Missing CSRF token')
    return match.group(1)

def start(car_id):
    status, body, _ = page(car_id)
    check(status == 200 and 'Sign in with Tesla' in body, 'Login page unavailable')
    status, body, headers = request(BASE + 'password_local.php?id=' + str(car_id), {'action': 'login', 'csrf': csrf(body)})
    check(status == 303, 'Login did not redirect to Tesla')
    location = headers.get('Location', '')
    check(location.startswith('https://auth.tesla.com/oauth2/v3/authorize?'), 'Unexpected authorization URL')
    query = urllib.parse.parse_qs(urllib.parse.urlsplit(location).query)
    check(query['client_id'] == ['test-client'], 'Wrong test client')
    check('offline_access' in query['scope'][0], 'Refresh scope missing')
    return query['state'][0]

def complete(state, code='test-code'):
    status, body, headers = request(CALLBACK + '?' + urllib.parse.urlencode({'state': state, 'code': code}))
    check(status == 302 and headers.get('Location', '').startswith(BASE + 'password_local.php?id='), 'Callback did not return to admin')
    check('access_token' not in body + headers.get('Location', ''), 'Token exposed by callback')

def authorize(car_id):
    state = start(car_id)
    complete(state)
    status, body, _ = page(car_id)
    check(status == 200 and VIN1 in body and VIN2 in body, 'Authorized vehicle list missing')
    check('fake-refresh-' not in body and 'access_token' not in body, 'Token exposed in markup')
    return state, csrf(body)

def save(car_id, token, vin, free=False):
    data = {'action': 'save', 'csrf': token, 'vin': vin}
    if free: data['freesuc'] = 'on'
    return request(BASE + 'password_local.php?id=' + str(car_id), data)

def sql(query):
    command = ['sudo', '-n', 'docker', 'compose', 'exec', '-T', 'database', 'mysql', '-uroot', '-plocal-test-only', '-N', '-B', 'teslalogger', '-e', query]
    result = subprocess.run(command, cwd=ROOT, check=True, capture_output=True, text=True)
    return result.stdout.strip()

def fingerprint(car_id):
    return sql(f'SELECT SHA2(CONCAT(tesla_token, refresh_token),256) FROM cars WHERE id={int(car_id)}')

def stats():
    with urllib.request.urlopen('http://172.30.146.10:9080/stats', timeout=5) as response:
        return json.load(response)

def wait_ready(seconds=300):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        try:
            status, body, _ = page(-1)
            if status == 200 and 'TeslaLogger is unavailable' not in body and 'request failed' not in body:
                req = urllib.request.Request(BACKEND + 'localfleet/config', b'{}', {'Content-Type': 'application/json'})
                with urllib.request.urlopen(req, timeout=5) as response:
                    if json.load(response).get('enabled'): return
        except Exception: pass
        time.sleep(2)
    raise AssertionError('Logger did not become ready')

def main():
    wait_ready()
    check(sql('SELECT COUNT(*) FROM cars') == '0', 'Requires empty disposable test database')
    print('READY: source-built Logger, PHP, Caddy and isolated DB', flush=True)
    status, body, _ = request(BASE + 'password.php?id=-1')
    check(status == 200 and 'password_local.php?id=-1' in body, 'Local Telemetry entry link missing')
    status, body, _ = request(BASE + 'password_local.php?id=-1', {'action': 'login', 'csrf': 'invalid'})
    check('Page expired' in body, 'CSRF rejection missing')
    state, token = authorize(-1)
    status, _, headers = save(-1, token, VIN1, True)
    check(status == 303 and headers.get('Location') == 'password_local.php?id=1', 'First vehicle save failed')
    check(sql("SELECT COUNT(*) FROM cars WHERE tesla_token LIKE 'encrypted:%' AND refresh_token LIKE 'encrypted:%'") == '1', 'Initial pair is not encrypted')
    check(sql('SELECT freesuc FROM cars WHERE id=1') == '1', 'Free charging setting missing')
    count = stats()['code_exchanges']
    status, _, _ = request(CALLBACK + '?' + urllib.parse.urlencode({'state': state, 'code': 'replay'}))
    check(status == 400 and stats()['code_exchanges'] == count, 'Replayed callback exchanged code')
    _, token = authorize(-1)
    status, body, _ = save(-1, token, VIN1)
    check(status == 200 and 'already exists' in body and sql('SELECT COUNT(*) FROM cars') == '1', 'Duplicate VIN accepted')
    status, _, headers = save(-1, token, VIN2)
    check(status == 303 and headers.get('Location') == 'password_local.php?id=2', 'Second selected vehicle save failed')
    before = fingerprint(1)
    second = fingerprint(2)
    _, token = authorize(1)
    status, body, _ = save(1, token, VIN2)
    check('does not match' in body and fingerprint(1) == before, 'Wrong VIN changed existing credentials')
    status, _, _ = save(1, token, VIN1, True)
    check(status == 303 and fingerprint(1) != before and fingerprint(2) == second, 'Renewal did not isolate the selected vehicle')
    check(sql('SELECT COUNT(*) FROM cars') == '2', 'Unexpected automatic vehicle insertion')
    denied_state = start(-1)
    complete(denied_state, 'denied-code')
    _, body, _ = page(-1)
    check('login or vehicle lookup failed' in body, 'Failed Tesla exchange not shown')
    for path in ('/localfleet/config', '/admin/password.php', '/login'):
        status, _, _ = request(f'http://{HOST}:8934' + path)
        check(status == 404, 'Caddy exposed a private route')
    print('PASS: new/second vehicle, renewal, wrong/duplicate VIN, callback replay, CSRF, denied exchange and public route isolation', flush=True)
    first = fingerprint(1)
    previous_refreshes = stats()['refresh_exchanges']
    subprocess.run(['sudo', '-n', 'docker', 'compose', 'stop', 'teslalogger'], cwd=ROOT, check=True, capture_output=True)
    sql('UPDATE cars SET tesla_token_expire=UTC_TIMESTAMP() - INTERVAL 30 MINUTE WHERE id=1')
    subprocess.run(['sudo', '-n', 'docker', 'compose', 'start', 'teslalogger'], cwd=ROOT, check=True, capture_output=True)
    wait_ready()
    deadline = time.monotonic() + 150
    while stats()['refresh_exchanges'] <= previous_refreshes and time.monotonic() < deadline:
        time.sleep(2)
    check(stats()['refresh_exchanges'] > previous_refreshes, 'Actual Logger refresh was not observed')
    check(fingerprint(1) != first, 'Rotated pair was not persisted')
    check(fingerprint(2) == second, 'Other vehicle token pair changed during refresh')
    check(sql("SELECT COUNT(*) FROM cars WHERE tesla_token LIKE 'encrypted:%' AND refresh_token LIKE 'encrypted:%'") == '2', 'Encryption lost during refresh')
    check(stats()['invalid_refresh'] == 0, 'A refresh token was reused')
    print('PASS: process restart, actual background refresh over TLS, persisted encrypted rotated pair, unrelated vehicle unchanged', flush=True)
    report = {'result': 'passed', 'fake_tesla': True, 'real_credentials_used': False, 'vehicles': 2, 'mock_stats': stats()}
    (ROOT / 'e2e-result.json').write_text(json.dumps(report, indent=2))
    print(json.dumps(report), flush=True)

if __name__ == '__main__': main()
