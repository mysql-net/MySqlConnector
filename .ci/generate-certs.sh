#!/bin/bash
# Regenerates the TLS certificates in server/certs that the integration tests and the CI database servers use.
#
# This needs OpenSSL 3, which the database server images have, so it can be run in a container (with docker or wslc) from the repository root:
#
#   docker run --rm -v "${PWD}/.ci:/ci" mysql:26.10 bash /ci/generate-certs.sh
#
# Every file is replaced and all the keys are new. A database server that's already running has to be restarted, or told
# to reload its certificates with "ALTER INSTANCE RELOAD TLS" (MySQL) or "FLUSH SSL" (MariaDB).
set -euo pipefail

output="$(cd "$(dirname "$0")" && pwd)/server/certs"
days=3650
subject='/C=US/ST=NC/L=RTP/O=app'

cd "$(mktemp -d)"

cat > openssl.cnf <<'EOF'
[req]
distinguished_name = name

[name]

[ca]
basicConstraints = critical, CA:TRUE
keyUsage = critical, keyCertSign, cRLSign
subjectKeyIdentifier = hash

[server]
basicConstraints = critical, CA:FALSE
keyUsage = critical, digitalSignature, keyEncipherment
extendedKeyUsage = serverAuth
subjectAltName = DNS:localhost, IP:127.0.0.1, IP:::1
subjectKeyIdentifier = hash
authorityKeyIdentifier = keyid

[client]
basicConstraints = critical, CA:FALSE
keyUsage = critical, digitalSignature, keyEncipherment
extendedKeyUsage = clientAuth
subjectKeyIdentifier = hash
authorityKeyIdentifier = keyid
EOF

# Creates $1-key.pem (in PKCS #1 format) and a self-signed CA certificate, $1-cert.pem.
create_ca() {
	openssl genrsa -traditional -out "$1-key.pem" 4096
	openssl req -new -x509 -config openssl.cnf -extensions ca -key "$1-key.pem" -subj "$subject/CN=ca" -sha256 -days $days -out "$1-cert.pem"
}

# Creates $1-key.pem (in PKCS #1 format) and $1-cert.pem, a certificate for localhost with the extensions in section $2 that's issued by CA $3.
create_certificate() {
	openssl genrsa -traditional -out "$1-key.pem" 4096
	openssl req -new -config openssl.cnf -key "$1-key.pem" -subj "$subject/CN=localhost" -out "$1.csr"
	openssl x509 -req -in "$1.csr" -CA "$3-cert.pem" -CAkey "$3-key.pem" -CAcreateserial -extfile openssl.cnf -extensions "$2" -sha256 -days $days -out "$1-cert.pem"
}

# Creates $1.pfx from $2-cert.pem and $2-key.pem, with password $3. (Older versions of Windows can't read the encryption that OpenSSL 3 uses by default.)
create_pkcs12() {
	openssl pkcs12 -export -in "$2-cert.pem" -inkey "$2-key.pem" -passout "pass:$3" -certpbe PBE-SHA1-3DES -keypbe PBE-SHA1-3DES -macalg sha1 -out "$1.pfx"
}

# the CA, and the server and client certificates that it issues
create_ca ssl-ca
create_certificate ssl-server server ssl-ca
create_certificate ssl-client client ssl-ca
create_pkcs12 ssl-client ssl-client ''
create_pkcs12 ssl-client-pw-test ssl-client test

# the same client key, followed by a NUL byte
{ cat ssl-client-key.pem; printf '\0'; } > ssl-client-key-null.pem

# a client certificate from a CA that has the same name but a different key (which isn't kept), so it isn't trusted by the server and can't be used to verify the server
create_ca other-ca
create_certificate non-ca-client client other-ca
create_pkcs12 non-ca-client non-ca-client ''

rm other-ca-*
chmod 644 *.pem *.pfx
cp *.pem *.pfx "$output"
echo "Wrote certificates that are valid for $days days to $output"
