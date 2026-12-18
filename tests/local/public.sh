#!/usr/bin/env bash
# Synthetic production profile behind an isolated real TLS proxy. No published ports.
set -euo pipefail
cd "$(dirname "$0")/../.."
image=$(docker build -q .)
lab=$(mktemp -d)
net=emailmcp-public-$$
cleanup() {
  docker rm -f "$net-private" "$net-edge" "$net-app" >/dev/null 2>&1 || true
  docker network rm "$net" >/dev/null
  for file in "$lab/cert.pem" "$lab/key.pem"; do
    if [[ -f $file ]]; then unlink "$file"; fi
  done
  rmdir "$lab"
}
docker network create --subnet "${EDGE_SUBNET:-10.232.234.0/28}" --internal "$net" >/dev/null
trap cleanup EXIT
openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj /CN=mail.test -addext 'subjectAltName=DNS:mail.test' \
  -keyout "$lab/key.pem" -out "$lab/cert.pem" 2>/dev/null
docker run --network "$net" --network-alias mail.test --name "$net-edge" -d \
  -v "$lab:/tls:ro" -v "$PWD/tests/local/edge.yml:/edge.yml:ro" \
  traefik:v3.8@sha256:1701c98c915dcfb1e7b38d2aac9b0ac9e0383c7f6fbc5a41bea5a8b5bef183ec \
  --entrypoints.websecure.address=:443 --providers.file.filename=/edge.yml --accesslog=true >/dev/null
# A second, distinct peer represents a private gateway. It has no published listener.
private=$(docker run --network "$net" --name "$net-private" -d python:3.13-alpine sleep 180)
admin=$(docker inspect -f '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' "$private")
proxy=$(docker inspect -f '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' "$net-edge")
docker run --network "$net" --network-alias server --name "$net-app" -d \
  -e ADJUTANT_PublicProfile__AdminProxy="$admin" -e ADJUTANT_PublicProfile__Enabled=true -e ADJUTANT_PublicProfile__Proxy="$proxy" \
  -e ADJUTANT_Adjutant__ExternalBaseUrl=https://mail.test \
  -e ADJUTANT_AdminAuth__AllowTokenLogin=false -e ADJUTANT_AdminAuth__AllowedEmails__0=local@example.test \
  -e ADJUTANT_AdminAuth__Providers__google__Authority=https://accounts.google.com \
  -e ADJUTANT_AdminAuth__Providers__google__ClientId=synthetic \
  -e ADJUTANT_AdminAuth__Providers__google__ClientSecret="$(openssl rand -hex 32)" "$image" >/dev/null
docker run --rm -i --network "$net" -v "$lab/cert.pem:/cert.pem:ro" -e SSL_CERT_FILE=/cert.pem python:3.13-alpine python - <<'PY'
from urllib.request import urlopen,Request
from urllib.error import HTTPError,URLError
import time
def status(path, data=None, direct=False, **headers):
    url = ("http://server:8080" if direct else "https://mail.test") + path
    headers["Content-Type"]="application/json"
    try:
        with urlopen(Request(url, data, headers),timeout=4) as r:
            return r.status
    except HTTPError as e:
        return e.code
for i in range(45):
    try:
        if status('/.well-known/oauth-protected-resource') == 200: break
    except URLError: pass
    time.sleep(1)
else: raise RuntimeError("Proxy or app did not start")
assert status('/',b'{}') == 401
assert status('/',b'{}',Origin='https://other.example') == 403
assert status('/',b'',**{'Content-Length':'1048577'}) == 413
spoof={'X-Forwarded-For':'127.0.0.1','X-Forwarded-Proto':'https','Host':'mail.test'}
assert status('/admin/ui',direct=True,**spoof) == 403
assert status('/admin/accounts',**spoof) == 404
assert status('/admin/ui/mail-review/00000000-0000-0000-0000-000000000000',**spoof) == 404
assert status('/?access_token=lab-secret-marker',b'{}') == 400
assert status('/.well-known/oauth-authorization-server?state=lab-secret-marker') == 200
assert status('/admin/ui/login') == 200
assert status('/connect/register',b'{}') == 404
assert status('/attachments/links/lab-secret-marker?code=lab-secret-marker',Referer='https://mail.test/lab-secret-marker') == 404
codes=[status('/',b'{}',Authorization=f'Bearer test-{i}',**spoof) for i in range(241)]
assert 429 in codes and set(codes) == {401,429},set(codes)
print('TLS, direct peer, forwarded headers, login, admin, origin, body, IP budget passed')
PY
docker exec -i "$private" python - <<'PYTHON'
import http.client
def check(host, proto, path, expected):
    c = http.client.HTTPConnection('server',8080,timeout=4)
    c.request("GET",path,headers={"Host":host,"X-Forwarded-Proto":proto,"X-Forwarded-For":"192.0.2.7"})
    assert c.getresponse().status == expected, path
    c.close()
check('other.test','https','/admin/ui',403)
check('mail.test','http','/admin/ui',403)
check('mail.test','https','/admin/ui',302)
check('mail.test','https','/admin/ui/mail-review/00000000-0000-0000-0000-000000000000',302)
check('mail.test','https','/admin/accounts',401)
print('Private gateway host, scheme and authentication checks passed')
PYTHON
logs=$(docker logs "$net-app" 2>&1; docker logs "$net-edge" 2>&1; docker exec "$net-app" bash -c 'cat /app/data/logs/*.log')
if grep -E 'lab-secret-marker|Claim code:|MCP API key:|Admin token:|generated for you' <<<"$logs" >/dev/null; then
  echo "Log privacy check failed" >&2
  exit 1
fi
echo 'No marker or bootstrap output in app, file or edge logs'
