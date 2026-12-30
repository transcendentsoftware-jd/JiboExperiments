\set ON_ERROR_STOP on

-- Run as the staging database administrator over VerifyFull TLS.
SELECT :'HOST' = 'psql-openjibo-managed-gepetg3y.postgres.database.azure.com'
   AND current_database() = 'openjibo_state' AS correct_target \gset
\if :correct_target
\else
    DO $target$ BEGIN
        RAISE EXCEPTION 'Refused: this script requires the staging runtime state database';
    END $target$;
\endif

BEGIN;

-- A preexisting role causes this transaction to fail before any grants change.
CREATE ROLE openjibo_royal_staging_lease NOLOGIN NOINHERIT NOSUPERUSER
    NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS CONNECTION LIMIT 2;

GRANT CONNECT ON DATABASE openjibo_state TO openjibo_royal_staging_lease;
GRANT USAGE ON SCHEMA public TO openjibo_royal_staging_lease;
GRANT EXECUTE ON FUNCTION public.ManageHubChannelLease(smallint, bytea, smallint, uuid, bigint)
    TO openjibo_royal_staging_lease;

DO $check$
DECLARE
    lease_role CONSTANT name := 'openjibo_royal_staging_lease';
    lease_function CONSTANT regprocedure :=
        'public.managehubchannellease(smallint,bytea,smallint,uuid,bigint)'::regprocedure;
BEGIN
    IF NOT pg_catalog.has_function_privilege(lease_role, lease_function, 'EXECUTE')
       OR pg_catalog.has_database_privilege(lease_role, current_database(), 'CREATE')
       OR EXISTS (
           SELECT FROM pg_catalog.pg_namespace n
           WHERE n.nspname !~ '^pg_' AND n.nspname <> 'information_schema'
             AND pg_catalog.has_schema_privilege(lease_role, n.oid, 'CREATE')
       )
       OR EXISTS (
           SELECT FROM pg_catalog.pg_class t
           JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace
           WHERE n.nspname !~ '^pg_' AND n.nspname <> 'information_schema'
             AND t.relkind IN ('r', 'p', 'v', 'm', 'f')
             AND pg_catalog.has_table_privilege(lease_role, t.oid,
                 'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER')
       )
       OR EXISTS (
           SELECT FROM pg_catalog.pg_proc f
           JOIN pg_catalog.pg_namespace n ON n.oid = f.pronamespace
           WHERE n.nspname !~ '^pg_' AND n.nspname <> 'information_schema'
             AND f.prosecdef AND f.oid <> lease_function
             AND pg_catalog.has_schema_privilege(lease_role, n.oid, 'USAGE')
             AND pg_catalog.has_function_privilege(lease_role, f.oid, 'EXECUTE')
       ) THEN
        RAISE EXCEPTION 'Role privileges exceed the channel-lease profile or required EXECUTE is missing';
    END IF;
END;
$check$;

COMMIT;

-- Keep the role NOLOGIN until the bounded Royal acceptance window is ready.
-- Use psql's interactive \password for a fresh staging-only password, then
-- create the VerifyFull connection-string secret through the vault operator.
-- Set a finite VALID UNTIL when enabling LOGIN. At cleanup, restore NOLOGIN
-- and clear the password. Leave lease generation tombstones intact.
