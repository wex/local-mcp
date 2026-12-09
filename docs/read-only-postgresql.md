# Read-only mode on PostgreSQL: what it blocks and what it does not

SPEC 7.2 requires, per database, a study of which side effects the read-only mechanism
blocks. This is the PostgreSQL one (WP 1C). The gaps listed here are accepted under the
threat model of SPEC 7.1: **the rights of the database account behind a profile are the
real boundary.** Read-only mode stops ordinary writes; it is not a sandbox.

## The mechanism

`db_query`, `db_tables`, `db_describe`, `db_schema` and `workspace_load` run through
`PostgresDriver` with `AccessMode.ReadOnly`, which gives three layers:

1. **Read-only session.** The connection starts with the startup option
   `-c default_transaction_read_only=on`. Client startup options take precedence over
   per-database and per-role defaults (`ALTER ROLE ... SET`), and the option is appended
   last, so a profile cannot switch it off with its own `Options`.
2. **Read-only transaction.** Every statement runs in `BEGIN` + `SET TRANSACTION READ ONLY`.
3. **Rollback.** The pipeline always rolls the transaction back (SPEC 7.2), and one call is
   one statement, so nothing a statement does inside its transaction survives it unless it
   escapes transactions altogether (see below).

Connection pooling: the startup option is part of the connection string, so read-only and
read-write connections are in different Npgsql pools and never share a physical
connection. The driver forces `No Reset On Close=false`, so a pooled connection is reset
with `DISCARD ALL` before reuse, which also drops prepared statements, session advisory
locks, `LISTEN`s and session settings, and returns `default_transaction_read_only` to the
startup value.

## Evidence

Claims are backed by the integration tests in
`tests/LocalMcp.Core.Tests/Data/Postgres/PostgresReadOnlyIntegrationTests.cs` (named
below as **T:** *method*), which run against PostgreSQL 17 in a Testcontainers container in
CI, connected as a **superuser** so that privileges never hide what read-only mode itself
does. Claims marked **Doc** come from the PostgreSQL documentation or source and are not
tested here.

The tests were written without access to a PostgreSQL server (no Docker on the
development machine); their first run is in CI. If one fails there, the claim it backs is
wrong and this file must be corrected with the test.

## Blocked

Each of these fails with SQLSTATE 25006 (`read_only_sql_transaction`), which the driver
maps to `READ_ONLY_VIOLATION`, and leaves no trace.

| Side effect | Evidence |
| --- | --- |
| `INSERT`, `UPDATE`, `DELETE`, `MERGE`, `TRUNCATE` | T: `Writes_are_blocked` |
| A data-modifying CTE (`WITH x AS (INSERT ...) SELECT ...`) | T: `Writes_are_blocked` |
| Writes inside a function, including `SECURITY DEFINER` functions owned by a more privileged role: read-only is a property of the transaction, not of the caller | T: `Writes_are_blocked` |
| `EXPLAIN ANALYZE` of a write | T: `Writes_are_blocked` |
| `COPY ... FROM` (file, program or stdin) into a regular table; the check comes before the program is started | T: `Writes_are_blocked` |
| DDL: `CREATE`/`ALTER`/`DROP` of tables, indexes, schemas, roles; `GRANT`; `COMMENT`; `SELECT ... INTO`; `REFRESH MATERIALIZED VIEW` | T: `Ddl_is_blocked` |
| `CREATE TEMP TABLE` (all `CREATE` commands are refused, temporary or not) | T: `Ddl_is_blocked` |
| `nextval()` and `setval()` on a regular sequence; also a `SELECT` that calls a function which uses them | T: `Sequence_changes_are_blocked` |
| `ALTER SYSTEM` (refused earlier still: it cannot run inside a transaction block) | T: `Alter_system_fails` |
| A statement switching its own transaction back to read-write (`SET LOCAL transaction_read_only = off` in a `DO` block, or `set_config('transaction_read_only', ...)` in a `SELECT`): refused once the statement has taken its snapshot | T: `A_statement_cannot_switch_its_own_transaction_to_read_write` |
| Each layer on its own: a read-only session blocks a write without a read-only transaction, and a read-only transaction blocks a write on a read-write session | T: `Read_only_session_blocks_writes_without_a_read_only_transaction`, `Read_only_transaction_blocks_writes_on_a_read_write_session` |
| Read-only and read-write pooled connections keep their mode; session state left by a committed `db_exec` is reset before the connection is reused | T: `Pooled_connections_keep_their_mode`, `Session_state_left_on_a_read_write_connection_is_reset_before_reuse` |
| Writes to a foreign table (`postgres_fdw`): DML on any non-temporary relation is refused | Doc |

## Allowed, but undone by the rollback

Read-only mode does not refuse these; the pipeline's rollback (layer 3) makes them
harmless.

| Side effect | Evidence |
| --- | --- |
| `SET` / `set_config()` of any session variable, including `default_transaction_read_only = off`, `SET SESSION CHARACTERISTICS AS TRANSACTION READ WRITE` and `RESET ALL`: the change is transactional and reverted, so the next statement is read-only again | T: `Turning_the_session_default_off_does_not_outlive_the_statement`, `Session_settings_are_allowed_but_rolled_back` |
| `NOTIFY` and `pg_notify()`: read-only mode allows them (a committed read-only transaction does deliver the notification), but notifications are sent only at commit | T: `Notify_is_allowed_but_the_rollback_discards_it` |
| `LOCK TABLE ... IN ACCESS EXCLUSIVE MODE`: allowed, and held until the rollback, i.e. for the one statement | T: `Lock_table_is_allowed_for_the_statement` |
| `pg_advisory_xact_lock()` | T: `Session_advisory_locks_survive_the_rollback` |
| `SET transaction_read_only = off` as the statement itself: accepted when it is the first statement of the transaction, but the transaction then ends with the rollback and no further statement runs in it | Doc (source: `check_transaction_read_only`) |
| `SELECT ... FOR UPDATE` / `FOR SHARE`: row locks are allowed in read-only transactions (refused only on a standby) and end with the rollback | Doc |

## Not blocked

These have effects that read-only mode does not stop and the rollback does not undo. Each
needs rights a least-privilege account does not have, or is limited by the statement
timeout.

| Side effect | Needs | Evidence |
| --- | --- | --- |
| **`dblink_exec()` / `dblink()`** open a new session that is not read-only, and what they run there is committed independently | `dblink` installed and usable by the account; a password or trust for the target | T: `Dblink_writes_through_its_own_read_write_session` |
| **`postgres_fdw`** remote calls likewise run in the remote session | the extension, a user mapping | Doc |
| **`COPY ... TO PROGRAM`** runs a shell command on the database server as the server's OS user | superuser or `pg_execute_server_program` | T: `Copy_to_program_runs_a_shell_command` |
| **`COPY ... TO '/server/file'`** writes a file on the database server | superuser or `pg_write_server_files` | T: `Copy_to_program_runs_a_shell_command` |
| **Session advisory locks** (`pg_advisory_lock()`) are not transactional: the lock outlives the rollback and stays on the pooled connection until it is reused (`DISCARD ALL`) or closed | nothing beyond connecting | T: `Session_advisory_locks_survive_the_rollback` |
| **`pg_terminate_backend()` / `pg_cancel_backend()`** stop other sessions | superuser, `pg_signal_backend`, or the same role as the target | T: `Terminating_another_backend_is_allowed` |
| Other administrative functions (`pg_reload_conf()`, `pg_rotate_logfile()`, ...) are governed by privileges, not by read-only mode | superuser or a grant | Doc |
| Functions in untrusted languages (`plpython3u`, `plperlu`, ...) can do anything the server's OS user can | superuser to create them | Doc |
| `PREPARE` creates a prepared statement that is not removed by the rollback; it lives on the pooled connection until `DISCARD ALL` | nothing | Doc |
| Resource use: long or heavy queries, large sorts spilling to temporary files, `pg_sleep()`. Bounded by the query timeout (SPEC 6), not by read-only mode | nothing | Doc |
| Internal writes that are not data changes: hint bits, statistics, a transaction id consumed by some functions | nothing | Doc (the manual calls read-only "a high-level notion of read-only that does not prevent all writes to disk") |

## What a profile's account should look like

Because of the table above, a profile for an agent should use a role that:

- is not a superuser and has none of `pg_execute_server_program`, `pg_write_server_files`,
  `pg_signal_backend` or `pg_read_server_files`;
- has only `SELECT` (and `USAGE` on the schemas) for read-only profiles, plus exactly the
  `INSERT`/`UPDATE`/`DELETE` it needs for profiles that allow writes;
- cannot use `dblink` or `postgres_fdw` (no `EXECUTE` on their functions, no user mapping);
- optionally has `ALTER ROLE agent SET statement_timeout = '30s'` as a server-side limit on
  top of the app's own timeout. (Do not rely on `ALTER ROLE ... SET
  default_transaction_read_only = on` alone: the app's startup option already sets it for
  read-only connections, and for `db_exec` the profile's write mode is what decides.)

```sql
CREATE ROLE agent_reader LOGIN PASSWORD '...';
GRANT CONNECT ON DATABASE app TO agent_reader;
GRANT USAGE ON SCHEMA public TO agent_reader;
GRANT SELECT ON ALL TABLES IN SCHEMA public TO agent_reader;
ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT SELECT ON TABLES TO agent_reader;
```

## Connection poolers

The session layer relies on the `options` startup parameter. Connection poolers such as
PgBouncer may refuse that parameter, or be configured to ignore it
(`ignore_startup_parameters`), in which case the session layer is missing. The `READ ONLY`
transaction and the rollback (layers 2 and 3) still apply, so the blocked list above still
holds. Check the pooler's handling of `options` before relying on layer 1. Doc; not tested.
