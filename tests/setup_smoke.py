"""Destructive test for a fresh, disposable local Veldisk install."""
import http.client
import json
import os
from pathlib import Path
import secrets
import sys

host, port, *args = sys.argv[1:]
code = (Path(args[0]).read_text() if args else sys.stdin.readline()).strip()
assert len(code) >= 20
password = secrets.token_urlsafe(27)
cookie = ''


def request(op, body=None, expected=200):
    global cookie
    headers = {'Host': host, 'Origin': 'https://' + host, 'X-Space': '1',
               'Content-Type': 'application/json', 'X-Space-Language': 'en'}
    if cookie:
        headers['Cookie'] = cookie
    httpc = http.client.HTTPConnection('127.0.0.1', int(port), timeout=80)
    httpc.request('GET' if body is None else 'POST', '/_space/api/' + op,
                  None if body is None else json.dumps(body).encode(), headers)
    res = httpc.getresponse()
    raw = res.read()
    if res.status != expected:
        desc = ''
        try:
            desc = json.loads(raw).get('error', '')
        except ValueError:
            pass
        raise RuntimeError(f'{op}: {res.status}, expected {expected}: {desc}'.
                           replace(password, '***').replace(code, '***'))
    if res.getheader('Set-Cookie'):
        cookie = res.getheader('Set-Cookie').split(';')[0]
    httpc.close()
    print(op, res.status, flush=True)
    return json.loads(raw)


request('setup-check', {'code': secrets.token_urlsafe(24)}, 403)
pre = request('setup-check', {'code': code})
form = {'code': code, 'password': password, 'cloud': 'Self-host test'}
request('setup', form)
request('setup', dict(form, password=secrets.token_urlsafe(24)), 403)
assert request('brand')['cloud'] == 'Self-host test'
auth = {'username': pre['username'], 'password': password}
assert request('login', auth)['owner']
assert cookie
fid = pre['folderId']
request('shared-edit', {'folderId': fid, 'expectedName': pre['name'],
                        'expectedGiB': pre['gib'], 'name': 'Team files', 'gib': 10})
request('logout', {})
profile = request('login', auth)
assert profile['folders'][0]['name'] == 'Team files'
assert profile['capacityBytes'] == 10 << 30
inv = request('invite', {'label': 'Test guest', 'limit': 1, 'days': 7,
                         'grants': {fid: 'read'}})
assert inv['token']
request('inspect', {'token': inv['token']})
assert request('server-health')['quota'] == 10 << 30
if os.getenv('VELDISK_TEST_DELTA') == '1':
    from delta_smoke import verify_delta
    profile = request('login', dict(auth, username=auth['username'].upper(), remember='yes'))
    assert profile['displayName'] == auth['username'].upper()
    assert request('profile')['username'] == auth['username']
    request('name-case', {'displayName': auth['username'].title()})
    assert request('profile')['displayName'] == auth['username'].title()
    assert fid in request('autoswarm', {'folderId': fid, 'enabled': True})['enabled']
    verify_delta('127.0.0.1', int(port), host, pre['username'], password, '/Team files', auto=True)
    assert fid not in request('autoswarm', {'folderId': fid, 'enabled': False})['enabled']
    request('logout-all', {})
    request('profile', expected=401)
request('logout', {})
print('Owner setup, replay, login, quota, invite and health checks passed')
