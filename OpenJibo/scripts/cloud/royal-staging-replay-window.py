"""Open or close only one of Royal's function-only staging logins."""

import base64
from datetime import datetime, timedelta, timezone
import hashlib
import hmac
import json
import os
import re
import secrets
import subprocess
import sys
import urllib.request


GROUP = "rg-openjibo-staging"
SERVER = "psql-openjibo-managed-gepetg3y"
HOST = SERVER + ".postgres.database.azure.com"
DATABASE = "openjibo_royal_proof"
ROLE = "openjibo_royal_staging_replay"
CONNECTION_SECRET = "openjibo-royal-stage-replay-connection"
VAULT = "kv-openjib-manag-gepetg"
CERTS = "/etc/ssl/certs/ca-certificates.crt"


def az(*args):
    return subprocess.run(["az", *args, "--only-show-errors"], check=True, capture_output=True, text=True,
                          timeout=25).stdout.strip()


def psql(role, password, sql, **variables):
    env = {**os.environ, "PGPASSWORD": password, **variables}
    conn = f"host={HOST} dbname={DATABASE} user={role} sslmode=verify-full sslrootcert={CERTS} connect_timeout=10"
    result = subprocess.run(["psql", conn, "-X", "-qAt", "-v", "ON_ERROR_STOP=1"], input=sql,
                            env=env, text=True, capture_output=True, timeout=20)
    if result.returncode:
        if "timeout expired" in result.stderr:
            raise TimeoutError()
        raise RuntimeError("database operation refused")
    return result.stdout.strip()


def verifier(password):
    salt = secrets.token_bytes(16)
    salted = hashlib.pbkdf2_hmac("sha256", password.encode(), salt, 4096)
    client = hmac.digest(salted, b"Client Key", "sha256")
    server = hmac.digest(salted, b"Server Key", "sha256")
    def encode(value):
        return base64.b64encode(value).decode("ascii")
    return "SCRAM-SHA-256$4096:" + encode(salt) + "$" + encode(hashlib.sha256(client).digest()) + ":" + encode(server)


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def store_connection(password, expires):
    bearer = az("account", "get-access-token", "--resource", "https://vault.azure.net", "--query", "accessToken", "-o", "tsv")
    url = f"https://{VAULT}.vault.azure.net/secrets/{CONNECTION_SECRET}?api-version=7.4"
    connection = f"Host={HOST};Database={DATABASE};Username={ROLE};Password={password};SSL Mode=VerifyFull"
    payload = {"value": connection, "attributes": {"exp": int(expires.timestamp())}, "tags": {"scope": "royal-sandbox-only"}}
    request = urllib.request.Request(url, method="PUT", data=json.dumps(payload).encode(),
                                     headers={"Authorization": f"Bearer {bearer}", "Content-Type": "application/json"})
    with urllib.request.build_opener(NoRedirect()).open(request, timeout=15) as response:
        if json.load(response).get("value") != connection:
            raise RuntimeError("vault readback refused")


def close(admin, password):
    return psql(admin, password, f"""
ALTER ROLE {ROLE} NOLOGIN PASSWORD NULL;
SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE usename='{ROLE}' AND datname=current_database();
SELECT NOT rolcanlogin FROM pg_roles WHERE rolname='{ROLE}';
""").splitlines()[-1:] == ["t"]


def run(operation, capability):
    global DATABASE, ROLE, CONNECTION_SECRET
    if capability == "lease":
        DATABASE = "openjibo_state"
        ROLE = "openjibo_royal_staging_lease"
        CONNECTION_SECRET = "openjibo-royal-stage-lease-connection"
    elif capability != "replay":
        raise ValueError("unexpected capability")
    if os.environ.get("OPENJIBO_RESOURCE_GROUP") != GROUP or operation not in ("open", "close"):
        raise ValueError("unexpected target")
    admin = az("postgres", "flexible-server", "show", "-g", GROUP, "-n", SERVER, "--query", "administratorLogin", "-o", "tsv")
    if not re.fullmatch(r"[A-Za-z_][A-Za-z0-9_]*", admin):
        raise ValueError("unexpected principal")
    password = az("keyvault", "secret", "show", "--vault-name", VAULT, "--name",
                  "openjibo-postgres-admin-password", "--query", "value", "-o", "tsv")
    if operation == "close":
        if not close(admin, password):
            raise RuntimeError("close not confirmed")
        print(f"Royal sandbox {capability} login disabled and password cleared.")
        return
    readonly = psql(admin, password,
                    f"SELECT NOT rolcanlogin FROM pg_roles WHERE rolname='{ROLE}';")
    if readonly != "t":
        raise RuntimeError("prior window is active")
    expires = datetime.now(timezone.utc) + timedelta(minutes=25)
    secret = secrets.token_urlsafe(32)
    try:
        psql(admin, password, f"""
\getenv royal_verifier ROYAL_SCRAM_VERIFIER
\getenv royal_expiry ROYAL_LOGIN_EXPIRY
BEGIN;
SELECT pg_advisory_xact_lock(hashtext('{ROLE}'));
DO $$ BEGIN
    IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname='{ROLE}' AND NOT rolcanlogin) THEN
        RAISE EXCEPTION 'Prior Royal replay window is active';
    END IF;
END $$;
ALTER ROLE {ROLE} LOGIN PASSWORD :'royal_verifier' VALID UNTIL :'royal_expiry';
COMMIT;
""", ROYAL_SCRAM_VERIFIER=verifier(secret), ROYAL_LOGIN_EXPIRY=expires.isoformat())
        if psql(ROLE, secret, "SELECT current_user;") != ROLE:
            raise RuntimeError("login readback refused")
        store_connection(secret, expires)
    except Exception:
        # If our exact expiry is present, this invocation opened the login.
        owned = psql(admin, password, f"""
\getenv royal_expiry ROYAL_LOGIN_EXPIRY
SELECT rolvaliduntil = :'royal_expiry'::timestamptz FROM pg_roles WHERE rolname='{ROLE}';
""", ROYAL_LOGIN_EXPIRY=expires.isoformat())
        if owned == "t":
            close(admin, password)
        raise
    print(f"Royal sandbox {capability} login verified with a 25-minute expiration.")


if __name__ == "__main__":
    try:
        run(sys.argv[1], sys.argv[2] if len(sys.argv) > 2 else "replay")
    except TimeoutError:
        sys.exit("Royal sandbox login window refused because the staging database connection timed out.")
    except Exception:
        sys.exit("Royal sandbox login window refused. Credentials were not printed.")
