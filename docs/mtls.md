# Service-to-service mTLS

Mehrak's internal gRPC traffic uses mutual TLS over HTTP/2 with TLS 1.3 and
ML-DSA-87 workload credentials. There is no plaintext gRPC listener, Unix domain
socket, TLS-terminating sidecar, or process-wide TLS override.

## Trust model

There is one dedicated private ML-DSA-87 root for the mesh. Each service has its
own ML-DSA-87 leaf and private key. Clients validate the server's chain to that
root, explicit `serverAuth` EKU, and the hostname in the connection string
using native .NET hostname verification. Issue exact DNS SANs; native hostname
verification can accept wildcards if the issuer allows them.

Servers validate the client's chain to the same root, require an explicit
`clientAuth` EKU, and authorize the caller during the TLS handshake. The leaf
must have exactly one URI SAN, with an exact, case-sensitive match:

| Listener | Allowed URI SANs |
|---|---|
| Application | `urn:mehrak:service:bot`, `urn:mehrak:service:dashboard` |
| ImageProcessor | `urn:mehrak:service:application`, `urn:mehrak:service:dashboard` |

Missing, unrecognized, or multiple URI SANs are rejected. DNS SANs, the
subject CN, and bundle names do not grant caller access. Server DNS SANs and
caller URI SANs serve different purposes and can coexist on one certificate.

### Workload certificate profiles

Keep `basicConstraints=critical,CA:FALSE` and
`keyUsage=critical,digitalSignature` on each ML-DSA-87 leaf. Create an issuance
profile (or equivalent enrollment policy) per workload on the online
intermediate and set the following EKUs and SANs:

| Bundle | EKUs | URI SAN | DNS SANs |
|---|---|---|---|
| `bot.p12` | `clientAuth` | `urn:mehrak:service:bot` | None required |
| `dashboard.p12` | `clientAuth` | `urn:mehrak:service:dashboard` | None required |
| `application.p12` | `clientAuth,serverAuth` | `urn:mehrak:service:application` | `application`; add `localhost` for Aspire |
| `image-processor.p12` | `serverAuth` | None required | `image-processor`; add `localhost` for Aspire |

Have the issuer set the SANs from the authorized profile; do not blindly copy
requester-supplied CSR SANs. Restrict each workload's enrollment credentials
to its own profile. This is essential: any issuer under the configured root
that can mint an allowed URI can impersonate that caller.

Use a separate development hierarchy. For a development bundle that works in
both Aspire and Compose, include both listed DNS names on each server leaf.
The production leaves do not need `localhost`. Add other DNS names only if
clients really connect through those names. An IP SAN is only needed if a
connection string uses the IP address directly.

## Listener layout

| Service        | mTLS HTTP/2 | Plaintext health (loopback) |
|----------------|-------------|-----------------------------|
| Application    | `12000`     | `127.0.0.1:12001`           |
| ImageProcessor | `13000`     | `127.0.0.1:13001`           |

The mTLS listener requires a client certificate, offers TLS 1.3 only, and
advertises only `h2`. Both sides validate the peer chain against the configured
CA and then require the peer leaf to contain the expected EKU explicitly: a
certificate with no EKU extension is rejected even though a chain policy's
application policy alone would treat it as valid for every purpose. The health listener is HTTP/1.1, bound to loopback, and
only serves `/health` and `/health/*`; every other path on that port returns
404.

The shared `UseMutualTlsServer` helper disables Kestrel's hosting URL preference
(`PreferHostingUrls`) and `MutualTlsIdentity.ConfigureServer` discards Kestrel's
configuration endpoint loader before adding these listeners. As a result, a
`Kestrel:Endpoints` section, `ASPNETCORE_URLS`, `HTTP_PORTS`, and
`ASPNETCORE_PREFERHOSTINGURLS=true` cannot add, replace, or displace the mTLS
and loopback health listeners. The middleware additionally rejects any plaintext
request that does not arrive on the loopback health port. Kestrel reads
listeners once at startup; changing configuration cannot add a listener at
runtime. Restart the process after changing `Mtls:Server` settings.

Dashboard's public HTTPS ingress and cookie/OAuth behavior are unchanged.
Discord, HoYoLAB, OTLP, and SeaweedFS traffic are outside this mesh.

## Creating the PKI

### Key custody

The commands below are a disposable development/test example that shows the
required artifact shapes. They are not a production CA tool and must not be run
against a real deployment directory. The runtime has been validated with .NET 11
and OpenSSL 3.5.5 on Ubuntu 26.04; use OpenSSL 3.5 or newer.

- Keep the CA private key encrypted at rest in a separate offline issuer store
  (removable media, offline host, or HSM-backed issuer), never in the deployment
  checkout, a running Mehrak host, or the secret store the services read. Use a
  distinct CA-key passphrase.
- Generate leaves in a restricted scratch directory outside the deployment
  directory. Use `mktemp -d` and `trap 'rm -rf "$staging"' EXIT` so CSRs,
  extension files, and plaintext workload keys are deleted on success and on
  failure.
- Publish only `ca.pem` and the four password-protected `<name>.p12` bundles to
  the deployment secret store. Never publish the CA private key, the CA-key
  passphrase, or raw workload PEM keys.
- Refuse to overwrite an existing `ca.pem` or bundle. Rotation is an explicit
  operation that creates a new destination; an issuance script must stop if an
  artifact already exists instead of silently replacing deployment keys.

### Disposable example

This example creates an encrypted CA in `MTLS_ISSUER_DIR`, packages leaves in a
private temporary directory, and copies only the public CA certificate and
protected PKCS#12 bundles to `MTLS_PUBLISH_DIR`. Use separate, non-nested
issuer and publication directories. The example uses GNU `realpath` to resolve
relative paths and symlinks before generating keys:

```bash
set -euo pipefail
umask 077

: "${MTLS_ISSUER_DIR:?set MTLS_ISSUER_DIR to a separate offline issuer directory}"
: "${MTLS_PUBLISH_DIR:?set MTLS_PUBLISH_DIR to the restricted publication directory}"
: "${MTLS_CA_KEY_PASSWORD:?set MTLS_CA_KEY_PASSWORD for the encrypted CA key}"
: "${MTLS_CERTIFICATE_PASSWORD:?set MTLS_CERTIFICATE_PASSWORD for the PKCS#12 bundles}"

MTLS_ISSUER_DIR=$(realpath -m -- "$MTLS_ISSUER_DIR")
MTLS_PUBLISH_DIR=$(realpath -m -- "$MTLS_PUBLISH_DIR")
issuer_prefix=${MTLS_ISSUER_DIR%/}/
publish_prefix=${MTLS_PUBLISH_DIR%/}/
if [[ "$issuer_prefix" == "$publish_prefix"* ||
      "$publish_prefix" == "$issuer_prefix"* ||
      "$MTLS_ISSUER_DIR" -ef "$MTLS_PUBLISH_DIR" ]]; then
  echo 'Issuer and publication directories must be separate and non-nested.' >&2
  exit 1
fi

# Check before creating any keys, including for dangling symlinks.
for path in "$MTLS_ISSUER_DIR/ca.pem" "$MTLS_ISSUER_DIR/ca-key.pem.enc" \
            "$MTLS_ISSUER_DIR/ca.srl" "$MTLS_PUBLISH_DIR/ca.pem" \
            "$MTLS_PUBLISH_DIR/"{bot,dashboard,application,image-processor}.p12; do
  if [[ -e "$path" || -L "$path" ]]; then
    printf 'Refusing to overwrite %s\n' "$path" >&2
    exit 1
  fi
done

staging=$(mktemp -d)
trap 'rm -rf "$staging"' EXIT
install -d -m 700 "$MTLS_ISSUER_DIR" "$MTLS_PUBLISH_DIR"

# Create a new CA for this disposable example. The encrypted key stays in
# the issuer directory; ca.pem is the only CA artifact that may be published.
openssl genpkey -algorithm mldsa87 -aes-256-cbc \
  -pass env:MTLS_CA_KEY_PASSWORD \
  -out "$MTLS_ISSUER_DIR/ca-key.pem.enc"
openssl req -x509 -new -key "$MTLS_ISSUER_DIR/ca-key.pem.enc" \
  -passin env:MTLS_CA_KEY_PASSWORD \
  -out "$MTLS_ISSUER_DIR/ca.pem" -days 3650 \
  -subj "/CN=Mehrak Internal mTLS Root CA" \
  -addext "basicConstraints=critical,CA:TRUE" \
  -addext "keyUsage=critical,keyCertSign,cRLSign"

issue_leaf() {
  name=$1
  sans=$2
  eku=$3
  openssl req -new -newkey mldsa87 -nodes \
    -keyout "$staging/$name-key.pem" -out "$staging/$name.csr" \
    -subj "/CN=$name"
  cat > "$staging/$name.ext" <<EOF
basicConstraints=critical,CA:FALSE
keyUsage=critical,digitalSignature
extendedKeyUsage=$eku
subjectAltName=$sans
EOF
  openssl x509 -req -in "$staging/$name.csr" \
    -CA "$MTLS_ISSUER_DIR/ca.pem" \
    -CAkey "$MTLS_ISSUER_DIR/ca-key.pem.enc" \
    -passin env:MTLS_CA_KEY_PASSWORD \
    -CAcreateserial -CAserial "$MTLS_ISSUER_DIR/ca.srl" \
    -days 365 -out "$staging/$name.pem" -extfile "$staging/$name.ext"
  openssl pkcs12 -export -out "$staging/$name.p12" \
    -inkey "$staging/$name-key.pem" -in "$staging/$name.pem" \
    -passout env:MTLS_CERTIFICATE_PASSWORD
  rm -f "$staging/$name-key.pem" "$staging/$name.csr" \
    "$staging/$name.ext" "$staging/$name.pem"
}

# Minimal EKUs for each workload: clients can only authenticate as clients,
# servers can only serve, and Application does both.
issue_leaf bot             "URI:urn:mehrak:service:bot" clientAuth
issue_leaf dashboard       "URI:urn:mehrak:service:dashboard" clientAuth
issue_leaf application     "URI:urn:mehrak:service:application,DNS:application,DNS:localhost" "serverAuth,clientAuth"
issue_leaf image-processor "DNS:image-processor,DNS:localhost" serverAuth

# Publish only the CA certificate and protected bundles.
install -m 644 "$MTLS_ISSUER_DIR/ca.pem" "$MTLS_PUBLISH_DIR/ca.pem"
install -m 600 "$staging"/*.p12 "$MTLS_PUBLISH_DIR/"
```

`issue_leaf` passes `-passout env:MTLS_CERTIFICATE_PASSWORD`, so OpenSSL reads
the exported environment variable instead of expanding the password into the
command line, where other local users could read it with `ps`. The CA key
passphrase stays only in the issuer environment and must be different from the
bundle password. Do not stage, commit, paste, or print private keys or
passphrases. `MehrakBot/certificates/` and `*_key.pem` are already ignored by
git, but that is not a custody control. If the PKCS#12 files are
password-protected, set the same `MTLS_CERTIFICATE_PASSWORD` for Compose (or
`Mtls:CertificatePassword` for AppHost). Never put a real password in a tracked
file or in a terminal transcript.

For production Compose, install only `ca.pem`, `bot.p12`, `dashboard.p12`,
`application.p12`, and `image-processor.p12` in the ignored
`MehrakBot/certificates/mtls/` directory, relative to the repository root.
Compose uses those paths as the sources for its `/run/secrets/` mounts.

### Local Aspire and worktrees

Run Aspire and its .NET project processes on Linux with the repo's .NET 11 SDK
and OpenSSL 3.5 or newer. On Windows, run Aspire **inside WSL 2** with a Linux
.NET SDK and Docker available from that distro. Running Docker Desktop in Linux
container mode does not move Aspire's project processes off Windows.

A native Windows run can bind both listeners and report healthy while gRPC
fails with `Received an unexpected EOF or 0 bytes from the transport stream`.
Windows Schannel cannot use the ephemeral PKCS#12 private keys loaded by this
configuration. The readiness endpoints are plaintext and do not test TLS.
Reissuing the same certificates or importing the CA into Windows trust does
not resolve this failure; use the Linux runtime with the existing bundle.

Put the same five files **issued by the development CA** in
`MehrakBot/certificates/mtls/`. Aspire and the opt-in tests use the same
default directory as Compose. Aspire resolves shared host inputs (the mTLS
bundles and `seaweed-s3/s3.json` mount) against the repository root, regardless of
the project processes' working directories. An absolute `Mtls:Directory`
override is used as-is; a relative override is resolved against the repository
root. Supply the bundle password via AppHost configuration (`Mtls:CertificatePassword`,
e.g. `Mtls__CertificatePassword` in the launching process). Include `localhost`
in each development server's DNS SANs for Aspire and the service names
`application` and `image-processor` on their respective certificates for Compose.

If the primary checkout contains only development bundles, Paseo can copy
them into **new** worktrees. Replace any old `/certificates/` mTLS entries in
the local `.worktreeinclude` with these exact ignored file paths:

```gitignore
/MehrakBot/certificates/mtls/ca.pem
/MehrakBot/certificates/mtls/bot.p12
/MehrakBot/certificates/mtls/dashboard.p12
/MehrakBot/certificates/mtls/application.p12
/MehrakBot/certificates/mtls/image-processor.p12
```

For existing worktrees, copy the five development files once or set
`Mtls:Directory` to an absolute development bundle directory. Do not copy
production bundles, issuer keys, raw leaf keys, or password files into the
checkout or worktrees.

## Configuration

Common keys:

| Key | Meaning |
|-----|---------|
| `Mtls:CertificatePath` | PKCS#12 (`.p12`) with one workload leaf and its private key, plus optional issuing certificates |
| `Mtls:CaCertificatePath` | PEM with exactly one private root certificate and all issuing intermediates used by the mesh |
| `Mtls:CertificatePassword` | Optional PKCS#12 password |

Server-only keys (Application and ImageProcessor):

| Key | Meaning |
|-----|---------|
| `Mtls:Server:ListenPort` | mTLS HTTP/2 port |
| `Mtls:Server:HealthPort` | Loopback HTTP/1.1 health port; must differ from the mTLS port |

Connection strings must be absolute `https://` URIs:

- Bot and Dashboard: `ConnectionStrings:application=https://application:12000`
- Dashboard and Application: `ConnectionStrings:image-processor=https://image-processor:13000`

`Docker Compose` (`docker-compose.yml`) and AppHost pass these settings from
secrets/local files. `MutualTlsIdentity.Load` validates that the local leaf has
its private key, an ML-DSA-87 key, non-CA basic constraints, a chain to the
configured CA, and the EKUs the service requires: `clientAuth` for Bot and
Dashboard, `serverAuth` for ImageProcessor, and both for Application. This check
runs during host construction, before any listener binds. No role value is
configured. Do not add `Kestrel:Endpoints` for these services, and do not
configure a process-wide TLS policy.

### Intermediate CAs and TLS session resumption

Keep TLS 1.3 session resumption enabled. If the root signs the workload leaves
directly, `ca.pem` needs only the root certificate. Otherwise, bundle the
**existing public root certificate and every public issuing intermediate**
used by the mesh in the shared `ca.pem`. For example, in a staging directory:

```bash
cat root.pem intermediate.pem > ca.pem
```

Publish the updated `ca.pem` to the existing secret mount before recreating
Application, ImageProcessor, Bot, and Dashboard. All four load the bundle at
startup. Adding intermediates does not require a new root, reissued workload
certificates, or a change to the operating system trust store.

A resumed session can restore just the peer leaf. Both clients and servers
use intermediates from `ca.pem` to rebuild that chain offline (`ExtraStore`).
Only the root is trusted (`CustomTrustStore`). Intermediates supplied only
in a workload PKCS#12 help that workload present its own chain on a full
handshake, but cannot supply missing issuers to its peer on resumption.

When exporting a workload PKCS#12, you can also include its public intermediate
chain. For example, in a restricted staging directory:

```bash
openssl pkcs12 -export -inkey application-key.pem -in application.pem \
  -certfile issuing-chain.pem -out application.p12 \
  -passout env:MTLS_CERTIFICATE_PASSWORD
```

Never include a CA private key in either file.

## Revocation and compromise

Certificate revocation is not checked during the handshake. The clients and
listeners do not fetch CRLs or OCSP responses, even if the issuing CA publishes
them. Removing or revoking an intermediate in the issuer does not block peers
that can still present a valid chain to the configured root.

If a workload leaf or any CA private key in the trusted hierarchy is compromised:

- Generate a new root and all four leaves. The current design trusts exactly one
  root, so there is no trust-bundle overlap period: the old root must be removed
  from every service in the same maintenance window.
- Recreate every mesh service so no process keeps the old root, the old leaf, or
  an established TLS 1.3 connection. Existing connections are not re-validated
  when certificate files change, so terminate them by restarting the services.
- Audit what the compromised identity could reach before and during the
  replacement window.

## Compatibility

- Runtime: Linux with OpenSSL 3.5+ and a .NET runtime that supports ML-DSA-87.
  The listeners and clients require TLS 1.3. Each service requires ML-DSA-87
  for its locally loaded workload certificate and CA certificate. The peer
  validation does not separately pin a public-key algorithm; issue only
  ML-DSA-87 workload certificates from the dedicated CA.
- Stock OpenSSL offers `X25519MLKEM768` first and the listeners negotiate it by
  default. Classical groups remain available as a fallback for clients that do
  not offer the hybrid. A successful RPC alone does not prove the negotiated
  group; use the Linux fixture or `openssl s_client -brief`.
- `ImageProcessor` is a server only. `Application` is both a client (to
  ImageProcessor) and a server (for Bot and Dashboard).

## Coordinated rollout and rollback

If upgrading an already-mTLS deployment, reissue Bot, Dashboard, and
Application with their required URI SANs and restart those workloads with the
new bundles before enabling caller authorization on the listeners. Old mTLS
listeners accept the new certificates; the new listeners reject old
certificates missing the caller URI. Reissue ImageProcessor only if its
existing server certificate is otherwise due for replacement or lacks the
needed DNS SANs.

For a migration from plaintext, this is an all-or-nothing protocol change: an old plaintext client cannot talk to
a new mTLS listener, and a new client cannot talk to an old plaintext listener.
A mixed old/new service set fails closed, so every mesh service must run the
same mTLS-capable image set.

1. Issue the workload certificates separately from the deployment checkout
   and keep the encrypted CA private key offline. Before recreating services,
   install `ca.pem`, `bot.p12`, `dashboard.p12`, `application.p12`, and
   `image-processor.p12` in `./MehrakBot/certificates/mtls/` relative to the
   directory containing `docker-compose.yml`. These are the five source files
   for Compose secrets. Set the PKCS#12 password in the deployment secret store.
2. Update the existing `.env.local` (copy `.env.template` for a new host). The
   connection strings must switch from plaintext to HTTPS and the mesh password
   must match the PKCS#12 files:

   ```diff
   -APPLICATION_CONNECTION_STRING=http://application:12000
   -IMAGE_PROCESSOR_CONNECTION_STRING=http://image-processor:13000
   +APPLICATION_CONNECTION_STRING=https://application:12000
   +IMAGE_PROCESSOR_CONNECTION_STRING=https://image-processor:13000
   +MTLS_CERTIFICATE_PASSWORD=<PKCS#12 password, or empty for passwordless files>
   ```

   Set `VERSION` (or all four image tags) to the same mTLS-capable release and
   run `docker compose --env-file .env.local pull` before recreating, so an old
   plaintext image cannot be pulled into the new set at rollout time.
3. Schedule a maintenance window and recreate the servers first
   (`application`, `image-processor`), then the clients (`bot`, `dashboard`).
   For Compose with the normal environment file:
   `docker compose --env-file .env.local up -d --force-recreate application image-processor bot dashboard`
4. Verify `http://127.0.0.1:12001/health/ready` and
   `http://127.0.0.1:13001/health/ready` inside the containers, then verify real gRPC calls to both listeners,
   including an Application request that calls ImageProcessor. The loopback
   health checks do not exercise TLS or caller authorization.

Rollback is the reverse coordinated change: restore the previous Compose
manifest (or a tested equivalent), the previous image tags, the previous image
environment, health checks, and port bindings together, and recreate every
service so old and new listeners are never mixed. Continuing to run the new
manifest with old images is not a rollback: the new manifest's mTLS-only port
bindings, health checks, certificate mounts, and HTTPS connection strings are
incompatible with pre-mTLS images. Keep the previous manifest under version control or a
tested deployment artifact so it can be restored exactly in the same maintenance
window.

If the previous release used plaintext gRPC, rollback reintroduces a plaintext
listener and therefore needs explicit security approval; do not treat it as a
routine configuration change. With that approval, restore the previous manifest
and set the connection strings back to `http://...`, then redeploy the previous
images in the same window. Certificates may remain on disk. There is no
mixed-mode or dual-listener fallback, and CA rotation has no trust-bundle
overlap, so rotate the CA and all four leaves in the same window and terminate
existing connections.

## Validation

The Linux fixture generates a fresh temporary ML-DSA-87 PKI, starts the real
Kestrel helper for both servers, exercises the four allowed client/server
pairs, and rejects CA-issued clients with the wrong role, missing or unknown
URI SANs, and multiple URI SANs. It also checks plaintext, TLS 1.2, missing
certificate, untrusted CA, and wrong-hostname rejection, and proves that
same-CA peers without an EKU extension are rejected in both directions: a
server-only or no-EKU client leaf cannot call a listener, and a no-EKU server
leaf cannot satisfy a client. It verifies a second HTTP/2 connection with distinct client and server
issuers, checking the TLS 1.3 ServerHello for session ticket selection. It also
observes the negotiated group with `openssl s_client` and the ServerHello wire
observer, and proves that
configured extra Kestrel endpoints and `ASPNETCORE_PREFERHOSTINGURLS` cannot
displace the mTLS listeners. `Mehrak.AppHost.Tests` also builds the AppHost model
and asserts that Application and ImageProcessor project only their unproxied
loopback health endpoints, never the mTLS ports as inferred plaintext endpoints.

```bash
docker run --rm -v "$PWD:/src" -w /src/MehrakBot \
  mcr.microsoft.com/dotnet/sdk:11.0-resolute \
  dotnet test Services/Mehrak.ServiceDefaults.Tests/Mehrak.ServiceDefaults.Tests.csproj \
    --configuration Release
```

Local runs skip the fixture when Linux, OpenSSL 3.5+, or ML-DSA-87 support is
unavailable. The dedicated CI job runs directly on the `ubuntu-26.04` runner
with stock OpenSSL and `MEHRAK_MTLS_FIXTURE_STRICT=true`, which turns unmet
prerequisites into failures instead of skips.

### Opt-in tests with externally issued certificates

`IssuedWorkloadCertificateTests` exercises all four caller/server pairs over
real loopback HTTP/2 using the development certificates and the same TLS 1.3
configuration as the application. It starts isolated Kestrel listeners; a
running Aspire instance is not required. By default it verifies the `localhost`
SAN used by Aspire. Set `MEHRAK_MTLS_USE_COMPOSE_HOSTNAMES=1` to verify the
`application` and `image-processor` SANs instead. These NUnit tests are explicit
and are not run by the normal suite or CI.

On Linux with .NET 11 and OpenSSL 3.5+, run from `MehrakBot/`:

```bash
# Set only when overriding the default MehrakBot/certificates/mtls/ directory.
# export MEHRAK_MTLS_BUNDLE_DIR=/path/to/dev-bundles
# For password-protected bundles; keep the password file outside the checkout.
export MEHRAK_MTLS_BUNDLE_PASSWORD_FILE=/path/to/dev-bundle.pass

dotnet test Services/Mehrak.ServiceDefaults.Tests/Mehrak.ServiceDefaults.Tests.csproj \
  --filter 'FullyQualifiedName~IssuedWorkloadCertificateTests'
```

Omit `MEHRAK_MTLS_BUNDLE_PASSWORD_FILE` if the launching process already has
`Mtls__CertificatePassword` set or the development bundles are passwordless.
