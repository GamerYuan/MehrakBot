# Dashboard OAuth state keys

The Dashboard's OpenIddict client protects authorization-code flow state with two
independent keys, one encrypting and one signing. Each file holds Base64 for exactly
32 random bytes and is named by `Dashboard:OAuthState:EncryptionKeyPath` or
`Dashboard:OAuthState:SigningKeyPath`; Compose maps them to the mounted
`/run/secrets/dashboard-oauth-state-*` files. Missing, blank, partial, invalid, or
identical keys stop startup.

## Provisioning

Generate each value with your secret manager or secure provisioning tool directly
into its own file, on a filesystem that enforces POSIX create permissions — on WSL,
a native Linux filesystem, not a Windows mount such as `/mnt/c`. Create each file
exclusively with mode `0600` from the first write (never `chmod` afterwards), draw
both from one run, and never overwrite an existing file or expose a value through
stdout, logs, environment variables, or shell history.

Defaults are `dashboard-oauth-state-encryption.key` and
`dashboard-oauth-state-signing.key` under `./MehrakBot/certificates/`, which Git and
the Dashboard Docker build exclude. For custom paths, keep both outside the checkout
and every Docker build context and set `DASHBOARD_OAUTH_STATE_ENCRYPTION_KEY_FILE` and
`DASHBOARD_OAUTH_STATE_SIGNING_KEY_FILE` in `.env.local`. The host Docker engine
needs resolve and traverse access; the Dashboard user needs only read access to the
mount. Grant each identity only that through ownership or a narrow ACL, keep the
files non-world-readable, and give every replica of a deployment the same pair. Use
a fresh pair per environment and never reuse an encryption key as a signing key.

## Deploying, rotating, and rolling back

Deploy the Compose manifest, its matching Dashboard image tag (`VERSION` or an
explicit `image:` pin, not implicit `latest`), and both key files together. Keys
load at startup only, so a changed pair invalidates issued state and in-flight
logins must start over. Cookie policy is unchanged, though recreating a container
without persisting the Data Protection ring can still invalidate cookies.

Rotate by provisioning an independent pair at fresh paths, switching both overrides
together, then:

```sh
docker compose --env-file .env.local up -d --no-deps --force-recreate dashboard
```

Roll back by restoring the previous pair and paths and recreating; for the migration
off the earlier PEMs, restore the previous manifest, image tag, and
`server-encryption-*` / `server-signing-*` PEMs and recreate.

## Development

In Development (including Aspire) with neither setting present, Dashboard uses two
ephemeral process-lifetime keys; restarting invalidates in-flight state. Production
always requires both valid files, as does Development once either path is set.
