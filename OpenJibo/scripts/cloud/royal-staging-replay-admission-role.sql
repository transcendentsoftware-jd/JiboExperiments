\set ON_ERROR_STOP on

SELECT :'HOST' = 'psql-openjibo-managed-gepetg3y.postgres.database.azure.com'
   AND current_database() = 'postgres' AS correct_target \gset
\if :correct_target
\else
    DO $target$ BEGIN
        RAISE EXCEPTION 'Refused: expected the staging PostgreSQL bootstrap database';
    END $target$;
\endif

-- Keep enrollment replay consumption out of the shared runtime ledger.
CREATE DATABASE openjibo_royal_proof TEMPLATE template0;
REVOKE ALL ON DATABASE openjibo_royal_proof FROM PUBLIC;
\connect openjibo_royal_proof

BEGIN;
\ir ../../src/Jibo.Cloud/dotnet/src/Jibo.Cloud.Migrations/Migrations/PostgreSql/017_hub_token_replay_admission.state.sql

-- A distinct dormant role for the isolated verifier. Existing roles are never changed.
CREATE ROLE openjibo_royal_staging_replay NOLOGIN NOINHERIT NOSUPERUSER
    NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS CONNECTION LIMIT 2;
GRANT CONNECT ON DATABASE openjibo_royal_proof TO openjibo_royal_staging_replay;
GRANT USAGE ON SCHEMA public TO openjibo_royal_staging_replay;
GRANT EXECUTE ON FUNCTION public.ConsumeHubTokenReplay(bytea[], smallint[], timestamptz)
    TO openjibo_royal_staging_replay;

DO $check$
DECLARE
    replay_role CONSTANT name := 'openjibo_royal_staging_replay';
    replay_function CONSTANT regprocedure :=
        'public.consumehubtokenreplay(bytea[],smallint[],timestamptz)'::regprocedure;
BEGIN
    IF NOT pg_catalog.has_function_privilege(replay_role, replay_function, 'EXECUTE')
       OR pg_catalog.has_database_privilege(replay_role, current_database(), 'CREATE')
       OR EXISTS (
           SELECT FROM pg_catalog.pg_namespace n
           WHERE n.nspname !~ '^pg_' AND n.nspname <> 'information_schema'
             AND pg_catalog.has_schema_privilege(replay_role, n.oid, 'CREATE')
       )
       OR EXISTS (
           SELECT FROM pg_catalog.pg_class t
           JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace
           WHERE n.nspname !~ '^pg_' AND n.nspname <> 'information_schema'
             AND t.relkind IN ('r', 'p', 'v', 'm', 'f')
             AND pg_catalog.has_table_privilege(replay_role, t.oid,
                 'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER')
       )
       OR EXISTS (
           SELECT FROM pg_catalog.pg_proc f
           JOIN pg_catalog.pg_namespace n ON n.oid = f.pronamespace
           WHERE n.nspname !~ '^pg_' AND n.nspname <> 'information_schema'
             AND f.prosecdef AND f.oid <> replay_function
             AND pg_catalog.has_schema_privilege(replay_role, n.oid, 'USAGE')
             AND pg_catalog.has_function_privilege(replay_role, f.oid, 'EXECUTE')
       ) THEN
        RAISE EXCEPTION 'Royal replay role does not meet the function-only privilege profile';
    END IF;
END;
$check$;

-- Verify the role's effective operation without retaining a synthetic admission.
SAVEPOINT replay_probe;
SET LOCAL ROLE openjibo_royal_staging_replay;
DO $probe$
DECLARE
    digest bytea := pg_catalog.sha256(pg_catalog.uuid_send(pg_catalog.gen_random_uuid()));
    signed_at timestamptz := pg_catalog.clock_timestamp();
BEGIN
    IF public.ConsumeHubTokenReplay(ARRAY[digest], ARRAY[1]::smallint[], signed_at) IS DISTINCT FROM true THEN
        RAISE EXCEPTION 'Royal replay probe did not admit the fresh digest';
    END IF;
    IF public.ConsumeHubTokenReplay(ARRAY[digest], ARRAY[1]::smallint[], signed_at) IS DISTINCT FROM false THEN
        RAISE EXCEPTION 'Royal replay probe did not refuse the reused digest';
    END IF;
END;
$probe$;
ROLLBACK TO SAVEPOINT replay_probe;

COMMIT;
