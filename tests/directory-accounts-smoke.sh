#!/usr/bin/env bash
# Run with a local DLPsimple server image on Docker using synthetic credentials.
set -euo pipefail
umask 077

# shellcheck source=scripts/deployment-common.sh
source "$(dirname -- "${BASH_SOURCE[0]}")/../scripts/deployment-common.sh"

image=${1:-dlpsimple-server:ci}
[[ "$image" =~ ^[a-zA-Z0-9][a-zA-Z0-9._:/@-]+$ ]] || fail 'Некорректное имя тестового образа.'
docker image inspect "$image" >/dev/null
ldap_image=osixia/openldap@sha256:18742e9c449c9c1afe129d3f2f3ee15fb34cc43e5f940a20f3399728f41d7c28
for dependency in postgres:17 caddy:2-alpine "$ldap_image"; do
    if ! docker image inspect "$dependency" >/dev/null 2>&1; then
        docker pull "$dependency"
    fi
done

scratch=$(mktemp -d)
state="$scratch/instance"
project="dlpsimple-directory-$(openssl rand -hex 5)"
test_image="$project:trusted"
cleanup() {
    local status=$?
    trap - EXIT
    docker container rm -f "$project-trusted" "$project-untrusted" >/dev/null 2>&1 || true
    if [[ -f "$state/instance.env" ]]; then
        (
            load_instance "$state"
            compose --profile maintenance down --volumes >/dev/null
        ) || status=1
    fi
    docker image rm "$test_image" >/dev/null 2>&1 || true
    rm -rf -- "$scratch"
    exit "$status"
}
trap cleanup EXIT

mkdir "$scratch/build"
for authority in trusted untrusted; do
    certs="$scratch/$authority"
    mkdir "$certs"
    openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj "/CN=DLP synthetic $authority directory CA" \
      -addext 'basicConstraints=critical,CA:TRUE' -addext 'keyUsage=critical,keyCertSign,cRLSign' \
      -keyout "$scratch/$authority.key" -out "$certs/ca.crt" >/dev/null 2>&1
    openssl req -new -newkey rsa:2048 -nodes -subj "/CN=directory-$authority.test" \
      -keyout "$certs/server.key" -out "$scratch/$authority.csr" >/dev/null 2>&1
    cat >"$scratch/$authority.ext" <<EXT
[server]
subjectAltName=DNS:directory-$authority.test
basicConstraints=critical,CA:FALSE
keyUsage=critical,digitalSignature,keyEncipherment
extendedKeyUsage=serverAuth
EXT
    openssl x509 -req -in "$scratch/$authority.csr" -CA "$certs/ca.crt" -CAkey "$scratch/$authority.key" -CAcreateserial \
      -out "$certs/server.crt" -days 1 -extfile "$scratch/$authority.ext" -extensions server >/dev/null 2>&1
    openssl genpkey -genparam -algorithm DH -pkeyopt group:ffdhe2048 -out "$certs/dhparam.pem"
done

cp "$scratch/trusted/ca.crt" "$scratch/build/dlpsimple-fixture.crt"
cat > "$scratch/build/Dockerfile" <<DOCKER
FROM $image
USER root
COPY dlpsimple-fixture.crt /usr/local/share/ca-certificates/dlpsimple-fixture.crt
RUN chmod 0644 /usr/local/share/ca-certificates/dlpsimple-fixture.crt && update-ca-certificates
USER app
DOCKER
if ! docker build --tag "$test_image" "$scratch/build" >"$scratch/build.log" 2>&1; then
    tail -40 "$scratch/build.log" >&2
    exit 1
fi

port=$(python3 - <<'PY'
import socket
with socket.socket() as listener:
    listener.bind(("127.0.0.1", 0))
    print(listener.getsockname()[1])
PY
)

cd "$repo_root"
./install.sh --state-dir "$state" --project "$project" --public-origin https://dlp.test --port "$port" \
  --self-signed --server-image "$test_image"

admin_password='Synthetic Directory Admin 2026'
for authority in trusted untrusted; do
    ldap="$project-$authority"
    name="directory-$authority.test"
    aliases=(--network-alias "$name")
    if [[ "$authority" == trusted ]]; then
        aliases+=(--network-alias wrong-name.test)
    fi
    docker run -d --name "$ldap" --hostname "$name" --network "${project}_default" "${aliases[@]}" \
      --env LDAP_DOMAIN=example.test --env LDAP_ORGANISATION=Synthetic \
      --env "LDAP_ADMIN_PASSWORD=$admin_password" --env LDAP_TLS=true --env LDAP_TLS_VERIFY_CLIENT=never \
      --env LDAP_TLS_DH_PARAM_FILENAME=dhparam.pem --env LDAP_TLS_CRT_FILENAME=server.crt \
      --env LDAP_TLS_KEY_FILENAME=server.key --env LDAP_TLS_CA_CRT_FILENAME=ca.crt \
      --volume "$scratch/$authority:/container/service/slapd/assets/certs" "$ldap_image" --copy-service >/dev/null
    ready=false
    for ((attempt=0; attempt<40; attempt++)); do
        if docker exec --env LDAPTLS_CACERT=/container/run/service/slapd/assets/certs/ca.crt "$ldap" \
            ldapsearch -x -H "ldaps://$name" -s base -b '' '(objectClass=*)' dn >/dev/null 2>&1; then
            ready=true
            break
        fi
        sleep 1
    done
    "$ready" || fail "Синтетический сервер $name не подтвердил LDAPS."
    encoded_password=$(printf '%s' ' Synthetic Directory Bind 2026 ' | openssl base64 -A)
    docker exec -i --env LDAPTLS_CACERT=/container/run/service/slapd/assets/certs/ca.crt "$ldap" \
      ldapadd -x -H "ldaps://$name" -D 'cn=admin,dc=example,dc=test' -w "$admin_password" >/dev/null <<LDIF
dn: ou=allowed,dc=example,dc=test
objectClass: organizationalUnit
ou: allowed

dn: ou=hidden,dc=example,dc=test
objectClass: organizationalUnit
ou: hidden

dn: cn=dlp-bind,dc=example,dc=test
objectClass: organizationalRole
objectClass: simpleSecurityObject
cn: dlp-bind
userPassword:: $encoded_password
LDIF
    {
        for ((entry=1; entry<=30; entry++)); do
            cat <<LDIF
dn: cn=Case User $entry,ou=allowed,dc=example,dc=test
objectClass: inetOrgPerson
cn: Case User $entry
sn: User $entry
uid: caseuser$entry
userPassword: Synthetic Directory User 2026

LDIF
        done
        cat <<LDIF
dn: cn=Case Reviewers,ou=allowed,dc=example,dc=test
objectClass: groupOfNames
cn: Case Reviewers
member: cn=Case User 1,ou=allowed,dc=example,dc=test

dn: cn=Case Operators,ou=allowed,dc=example,dc=test
objectClass: groupOfNames
cn: Case Operators
member: cn=Case User 2,ou=allowed,dc=example,dc=test

dn: cn=Case Confidential,ou=hidden,dc=example,dc=test
objectClass: inetOrgPerson
cn: Case Confidential
sn: Confidential
uid: caseconfidential

dn: cn=casepc01,ou=allowed,dc=example,dc=test
objectClass: device
cn: casepc01
description: Synthetic workstation
LDIF
    } | docker exec -i --env LDAPTLS_CACERT=/container/run/service/slapd/assets/certs/ca.crt "$ldap" \
      ldapadd -x -H "ldaps://$name" -D 'cn=admin,dc=example,dc=test' -w "$admin_password" >/dev/null
    database=$(docker exec "$ldap" ldapsearch -H ldapi:/// -Y EXTERNAL -Q -LLL \
        -b cn=config '(olcSuffix=dc=example,dc=test)' dn | sed -n 's/^dn: //p')
    [[ -n "$database" && "$database" != *$'\n'* ]] || fail 'Не найдена единственная база синтетического каталога.'
    docker exec -i "$ldap" ldapmodify -H ldapi:/// -Y EXTERNAL -Q >/dev/null <<LDIF
dn: $database
changetype: modify
replace: olcAccess
olcAccess: {0}to attrs=userPassword by anonymous auth by * none
olcAccess: {1}to dn.subtree="ou=hidden,dc=example,dc=test" by * none
olcAccess: {2}to * by users read by * none
LDIF
    allowed=$(docker exec --env LDAPTLS_CACERT=/container/run/service/slapd/assets/certs/ca.crt "$ldap" \
      ldapsearch -LLL -x -H "ldaps://$name" -D 'cn=dlp-bind,dc=example,dc=test' -w ' Synthetic Directory Bind 2026 ' \
      -s base -b 'ou=allowed,dc=example,dc=test' '(objectClass=*)' objectClass)
    [[ "$allowed" == *$'\nobjectClass: organizationalUnit'* ]] || fail "В $name не подтверждено чтение тестового Base DN."
done

python3 tests/directory-accounts-smoke.py --origin https://dlp.test --ca "$state/tls-ca.pem" \
    --bootstrap "$state/secrets/bootstrap_token" --connect-to "dlp.test:443:127.0.0.1:$port" \
    --directory-ca "$scratch/trusted/ca.crt" --profile-ca "$scratch/untrusted/ca.crt" \
    --directory-leaf "$scratch/untrusted/server.crt" --ldap-container "$project-untrusted"
