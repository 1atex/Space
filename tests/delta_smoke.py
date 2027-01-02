"""Exercise the actual v2 endpoint on a disposable install with an empty folder."""
import base64
import hashlib
import http.client
import json
import secrets
import time
from urllib.parse import quote


def verify_delta(ip, port, host, user, password, folder, auto=False):
    def b64(data):
        return base64.b64encode(data).decode('ascii')

    path = folder + '/delta-' + secrets.token_hex(8) + '.bin'
    headers = {'Host': host, 'Authorization': 'Basic ' + b64((user + ':' + password).encode())}
    block = 2 << 20
    length = 8 * block

    def request(method, url, fields, body, expected):
        conn = http.client.HTTPConnection(ip, port, timeout=60)
        try:
            conn.request(method, url, body, {**headers, **fields})
            res = conn.getresponse()
            assert res.status in expected, (method, url, res.status, expected)
            return res.status, res.headers, res.read()
        finally:
            conn.close()

    def upload(ids, overwrite):
        session = secrets.token_hex(24)
        sent = 0
        checksum = hashlib.sha256()

        def stage(op, extra=None, data=b'', expected=(200,)):
            fields = {'X-Space-Session': session, 'Content-Type': 'application/octet-stream'}
            fields.update({'X-Space-' + k: str(v) for k, v in (extra or {}).items()})
            status, result, _ = request('POST', '/_space/upload/v2/' + op, fields, data, expected)
            assert result.get('X-Space-Upload') == '2'
            return status, result

        start = {'Size': -1, 'Path': base64.urlsafe_b64encode(path.encode()).decode().rstrip('=')}
        start['Overwrite' if overwrite else 'Keep-Both'] = 1
        _, h = stage('start', start)
        assert h.get('X-Space-Delta') == '1'
        for i, value in enumerate(ids):
            part = bytes([value]) * block
            checksum.update(part)
            offset = i * block
            fields = {'Offset': offset, 'Expected': length,
                      'Chunk-SHA256': b64(hashlib.sha256(part).digest())}
            if overwrite or value in ids[:i]:
                status, h = stage('reuse', dict(fields, Length=block), expected=(200, 204))
                if status == 200:
                    assert int(h['X-Space-Offset']) == offset + block
                    continue
                assert h['X-Space-Done'] == '0' and int(h['X-Space-Offset']) == offset
            _, h = stage('chunk', fields, part)
            sent += len(part)
            assert int(h['X-Space-Offset']) == offset + block
            if i == 3:
                _, h = stage('start', start)
                assert int(h['X-Space-Offset']) == 4 * block
        for _ in range(120):
            status, _ = stage('finish', {'Size': length}, expected=(202, 204))
            if status == 204:
                break
            time.sleep(.25)
        assert status == 204
        _, _, data = request('GET', quote(path), {}, None, (200,))
        assert hashlib.sha256(data).digest() == checksum.digest()
        return sent

    initial = upload([1, 2, 3, 4, 5, 6, 7, 1], False)
    update = upload([1, 2, 3, 8, 5, 6, 7, 1], True)
    print(f'Delta payload bytes. File {length}, initial {initial}, update {update}. SHA-256 verified.')
    assert initial == 7 * block and update == block

    def lan(action, **payload):
        fields = {'Content-Type': 'application/json', 'X-Space': '1'}
        _, _, data = request('POST', '/_space/api/lan-' + action, fields, json.dumps(payload).encode(), (200,))
        return json.loads(data)

    pairs = []
    for pc in (1, 2):
        address = f'192.168.10.{pc}:18720'
        fingerprint = hashlib.sha256(address.encode()).hexdigest()
        code = lan('open', address=address, fingerprint=fingerprint)['code']
        pair = lan('join', code=code)['pair']
        pairs.append(pair)
        ticket = lan('ticket', pair=pair, path=path)
        digests = lan('blocks', pair=pair, path=path, etag=ticket['etag'],
                      offset=str((pc - 1) * block), block=str(block), count='1')
        assert digests['hashes'] == [b64(hashlib.sha256(bytes([pc]) * block).digest())]
    found = lan('locate', pairs=pairs)['peers']
    assert len(found) == 2 and {p['pair'] for p in found} == set(pairs)
    print('Swarm paired lookup and range digests verified')

    if auto:
        source = secrets.token_hex(32)
        target = secrets.token_hex(32)
        lan('auto', device=source, folders=[folder[1:]], address='192.168.10.3:18720',
            fingerprint=secrets.token_hex(32))
        result = lan('auto', device=target)
        assert len(result['peers']) == 1 and result['peers'][0]['folders'] == [folder[1:]]
        pair = result['peers'][0]['pair']
        assert lan('ticket', pair=pair, path=path)['etag'] == ticket['etag']
        lan('auto', device=source, disabled=True)
        assert lan('auto', device=target)['peers'] == []
        print('AutoSwarm discovery, ticket and withdrawal verified')
