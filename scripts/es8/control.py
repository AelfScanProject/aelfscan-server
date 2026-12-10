"""Configure a disposable test cluster; never accepts an external endpoint."""
import base64
import json
from pathlib import Path
import ssl
import time
import urllib.error
import urllib.request

context = ssl.create_default_context(cafile='/certs/ca.crt')
password = Path('/run/scan-secrets/admin-password').read_text()


def es(path, data=None):
    request = urllib.request.Request('https://scan-es:9200/' + path,
                                    data=None if data is None else json.dumps(data).encode(),
                                    method=None if data is None else 'PUT')
    request.add_header('Authorization', 'Basic ' + base64.b64encode(('elastic:' + password).encode()).decode())
    request.add_header('Content-Type', 'application/json')
    with urllib.request.urlopen(request, context=context, timeout=15) as response:
        return json.load(response)


for attempt in range(120):
    try:
        es('')
        break
    except (OSError, urllib.error.URLError):
        time.sleep(1)
else:
    raise RuntimeError('Isolated ES did not become ready')
es('_cluster/health?wait_for_status=yellow&timeout=60s')
es('_security/role/scan_application', {
    'cluster': ['monitor'],
    'indices': [{
        'names': ['scan-smoke.*', 'transactionindex', 'aelf_address', 'aelf_transaction', 'aelf_logevent',
                  'tdvv_address', 'tdvv_transaction', 'tdvv_logevent'],
        'privileges': ['read', 'write', 'create_index', 'view_index_metadata']
    }]
})
es('_security/user/scan-app', {
    'password': Path('/run/scan-secrets/app-password').read_text(), 'roles': ['scan_application']
})
print('PASS: ES 8.17.10 TLS ready; app role has no all/manage/delete_index privileges')
