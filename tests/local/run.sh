#!/usr/bin/env bash
set -euo pipefail
# Avoid AppleDouble ._*.cs entries in tar streams from macOS.
export COPYFILE_DISABLE=1
cd "$(dirname "$0")/../.."
if [[ ${1:-} != --soak && ${1:-} != --pages && ${1:-} != --load && ${1:-} != --e2e-only && ${1:-} != --index-only ]]; then
  git ls-files -co --exclude-standard -z -- src Directory.Build.props adjutant.slnx |
    tar -cf - --null -T - |
    docker run --rm -i -v emailmcp-test-nuget:/root/.nuget/packages -w /tmp/source \
      mcr.microsoft.com/dotnet/sdk:10.0 sh -ec 'tar xf - && dotnet test adjutant.slnx -c Release'
fi
LAB_DIR=$(mktemp -d)
export LAB_DIR
export LAB_ADMIN=$(openssl rand -hex 32)
export LAB_KEY=$(openssl rand -hex 32)
compose() { docker compose -p "emailmcp-lab-$$" -f docker-compose.test.yml "$@"; }
cleanup() {
  compose down -v --timeout 2 --rmi local
  rm "$LAB_DIR/appsettings.json" "$LAB_DIR/tls/key.pem" "$LAB_DIR/tls/cert.pem"
  rmdir "$LAB_DIR/tls" "$LAB_DIR"
}
trap cleanup EXIT
mkdir "$LAB_DIR/tls"
openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj /CN=imaps \
  -addext 'subjectAltName=DNS:imaps,DNS:mailpit,DNS:radicale,DNS:app,DNS:files.test,DNS:webmail.all-inkl.com,DNS:carddav.all-inkl.com' \
  -keyout "$LAB_DIR/tls/key.pem" -out "$LAB_DIR/tls/cert.pem" 2>/dev/null
chmod 644 "$LAB_DIR"/tls/*.pem
if [[ ${1:-} == --pages ]]; then export PAGE_FIXTURE=1;fi
python3 - "$LAB_DIR/appsettings.json" <<'PY'
import json, secrets, sys, os
accounts = []
for name in ["alice", "bob"]:
    config = dict(username=name, password=secrets.token_hex(16), senderAddress=name+"@local.test",
                  imapHost="imaps", imapPort="993", smtpHost="mailpit", smtpPort="1025",
                  sentFolder="Sent", draftsFolder="Drafts")
    accounts.append(dict(Id=name, Provider="imap", DisplayName=name, Enabled=True, ProviderConfig=config))
accounts.append(dict(Id="calendar", Provider="dav", DisplayName="Local calendar", Enabled=True,
                     ProviderConfig=dict(username="alice", password=secrets.token_hex(16),
                                         caldavUrl="https://radicale:5232/")))
accounts.append(dict(Id="digest", Provider="dav", DisplayName="Digest lab", Enabled=True,
                     ProviderConfig=dict(username="fixture", password="synthetic-local-only",
                                         caldavUrl="https://webmail.all-inkl.com/calendars/fixture/1/")))
if os.getenv("PAGE_FIXTURE"):
    accounts.append(dict(Id="book", Provider="dav", DisplayName="Local book", Enabled=True,
                         ProviderConfig=dict(username="fixture",password="synthetic-local-only",
                                             carddavUrl="https://carddav.all-inkl.com/addressbooks/cardfixture/1/")))
with open(sys.argv[1], "w") as out:
    json.dump(dict(
        Kestrel=dict(Endpoints=dict(Http=dict(Url="http://+:8080"), Https=dict(Url="https://+:8443",
            Certificate=dict(Path="/tls/cert.pem", KeyPath="/tls/key.pem")))),
        ChatGptFiles=dict(AllowedHosts=["files.test"], PrivateTestHost="files.test"),
        Adjutant=dict(ExternalBaseUrl="https://app:8443", Accounts=accounts, Network=dict(
            AllowedPrivateHosts=["imaps","mailpit","radicale","webmail.all-inkl.com","carddav.all-inkl.com"]))), out)
PY
if [[ ${1:-} == --pages ]]; then
  compose up -d greenmail imaps mailpit digest
  compose run --rm --no-deps check python -u /tests/pages.py seed
  compose up --build -d --wait app
  compose run --rm --no-deps check python -u /tests/pages.py test
  exit
fi
if [[ ${1:-} == --load ]]; then
  compose up -d greenmail imaps mailpit
  compose build app
  start=0
  for stop in 1000 10000 50000 100000;do
    compose run --rm --no-deps check python -u /tests/load.py seed "$start" "$stop"
    compose up -d --wait app
    sample() { compose exec -T app sh -c 'date -u; head -1 /sys/fs/cgroup/cpu.stat;cat /sys/fs/cgroup/memory.peak;cat /proc/net/dev | grep eth0;stat -c "%s %y" /app/data/correspondents/*.snapshot'; }
    compose run --rm --no-deps check python -u /tests/load.py test "$start" "$stop"
    sample
    before=$(compose exec -T app sh -c 'stat -c "%s %y" /app/data/correspondents/*.snapshot')
    sleep 18
    sample
    after=$(compose exec -T app sh -c 'stat -c "%s %y" /app/data/correspondents/*.snapshot')
    [[ "$before" == "$after" ]] || { echo "Unexpected rewrite"; exit 1; }
    echo "PASS snapshot stable $stop"
    compose stop app
    start=$stop
  done
  exit
fi
if [[ ${1:-} == --index-only || ${1:-} == --soak ]]; then
  compose up -d greenmail imaps mailpit
  index_test() { compose run --rm --no-deps check python -u /tests/index.py "$1"; }
  index_test seed
  compose up --build -d --wait --wait-timeout 60 app
  index_test first
  if [[ ${1:-} == --soak ]]; then
    compose exec -T app sh -ec '
      before=$(stat -c "%s %y" /app/data/correspondents/*.snapshot)
      for i in $(seq 0 12); do
        echo "metrics $(date +%s) $(head -1 /sys/fs/cgroup/cpu.stat) $(cat /sys/fs/cgroup/memory.current) $(cat /sys/fs/cgroup/memory.peak)"
        if [ "$i" -lt 12 ]; then sleep 10;fi
      done
      test "$before" = "$(stat -c "%s %y" /app/data/correspondents/*.snapshot)"'
    compose logs --no-log-prefix app | grep 'Contact index .* complete' | tail -40 |
      awk '/0 bytes written/{n++} END{print n,"unchanged runs";exit(n<30)}'
    index_test first
    exit 0
  fi
  export LAB_RELAY=$(compose ps -q imaps)
  node tests/local/index-ui.cjs
  index_test increment
  compose exec -T app sh -ec 'test "$(find /app/data/correspondents -name "*.snapshot" | wc -l)" = 2 && ! grep -al "history.local.test" /app/data/correspondents/*.snapshot'
  compose stop imaps
  compose restart app
  index_test stale
  compose start imaps
  index_test recovery
  exit 0
fi
compose up --build -d --wait --wait-timeout 60
compose run --rm --no-deps check
if compose logs app | grep -F 'lab-secret-marker' >/dev/null; then
  echo 'Signed URL leaked into server logs' >&2
  exit 1
fi
# Reuse the synthetic inbox with a signed test identity and real OpenIddict tokens.
# Dependencies are cached by the suite above. This container only joins the lab.
if [[ ${1:-} != --e2e-only || ${GREENMAIL_OAUTH:-0} == 1 ]]; then
  git ls-files -co --exclude-standard -z -- src Directory.Build.props adjutant.slnx |
    tar -cf - --null -T - |
    docker run --rm -i --network "emailmcp-lab-$$_default" \
      -v emailmcp-test-nuget:/root/.nuget/packages -w /tmp/source \
      -v "$LAB_DIR/tls/cert.pem:/cert.pem:ro" -e SSL_CERT_FILE=/cert.pem -e EMAILMCP_GREENMAIL=1 \
      mcr.microsoft.com/dotnet/sdk:10.0 sh -ec 'tar xf - && dotnet test src/Adjutant.Tests -c Release -p:NuGetAudit=false --filter FullyQualifiedName~PublicProfileTests.Consent'
  echo 'PASS public OAuth, GreenMail, direct and reviewed SMTP and CalDAV writes, stale ETag, original file, replay and disconnect'
fi
