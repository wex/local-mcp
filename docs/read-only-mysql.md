# Read-only mode on MySQL and MariaDB

What the read-only path of the MySQL/MariaDB driver (`src/LocalMcp.Core/Data/MySql/`)
blocks and what it does not. This is the per-database study that SPEC 7.2 asks for.
The gaps are covered by the threat model (SPEC 7.1): the rights of the database account
behind a profile are the real boundary. Give a profile an account that has only the
privileges it needs. Above all, it should not have `FILE`, `SUPER`,
`SYSTEM_VARIABLES_ADMIN`, `CONNECTION_ADMIN` or `CREATE USER`.

Engines covered: MySQL 8.4 and MariaDB 10.6 and 11.4, each in a container
(`tests/LocalMcp.Core.Tests/Data/MySql/MySqlDriverIntegrationTests.cs`, one test class
per engine). Tests skip when Docker is unavailable and run in CI on Linux.

**Status of the evidence.** The integration tests were written without a local Docker
host and have not been run yet. Until the first CI run on Linux passes, every "Test"
entry below is a prediction from documentation and server source, not an observation.
Where an outcome was uncertain, the test accepts both outcomes and logs which one it
saw. Those rows say so.

## How the driver makes a call read-only

| Step | Read-only (`db_query`, `db_tables`, ...) | Read-write (`db_exec`) |
| --- | --- | --- |
| After connecting | `SET SESSION TRANSACTION READ ONLY` | `SET SESSION TRANSACTION READ WRITE` |
| | `sql_mode` without `NO_BACKSLASH_ESCAPES` | same |
| Each statement | `START TRANSACTION READ ONLY` (the pipeline always rolls back) | `START TRANSACTION READ WRITE`, commit |
| Before sending | reject `/*! */`, `/*M! */` comments, a `;` followed by more SQL outside a routine body, and a bare `?` | same |

Why each step is needed:

1. **`START TRANSACTION READ ONLY` alone does not block DDL.** DDL commits the open
   transaction implicitly *before* it runs. After that commit the server goes back to
   the session's access mode, so the DDL runs read-write. MySQL's and MariaDB's own
   test suites show this (`trans_read_only`, test 10: `START TRANSACTION READ ONLY;
   DROP TABLE t1;` succeeds). Test: `Read_only_transaction_alone_does_not_block_ddl`.
   SPEC 7.2's table names only the transaction for MySQL. The driver also sets the
   session, which makes the implicit transaction after the commit read-only too. This
   is the same mechanism PostgreSQL uses (`default_transaction_read_only`). MySQL's
   `read_only_ddl` test shows `CREATE TABLE` and `ALTER TABLE` failing with SQLSTATE
   25006 under `transaction_read_only = 1`, also for super users.
2. **The session setting holds only for one statement per call.** Any user may run
   `SET SESSION TRANSACTION READ WRITE`, and a DDL statement after it in the same
   session runs read-write. Test:
   `Session_read_only_lasts_one_call_and_relies_on_one_statement_per_call`. The next
   call starts read-only again: the pool resets the connection, and the driver sets the
   mode explicitly anyway.
3. **One statement per call has to hold on the server, not only in the lexer.**
   MySqlConnector always enables `CLIENT_MULTI_STATEMENTS`. The server runs the content
   of `/*! ... */` (and MariaDB's `/*M! ... */`) comments as SQL, so the statement that
   runs is not the one a lexer (or a person reading an approval prompt) sees when it
   reads the comment as a comment. The original concern was that a `;` inside such a
   comment would start a second statement. **Measured in CI** (MySQL 8.4, MariaDB 10.6
   and 11.4): it does not; `SELECT 1 /*!; SET @x = 7; SELECT /* */ 2` fails with a syntax
   error and the `SET` does not run. The driver still rejects executable comments and any
   `;` followed by more SQL with `USAGE`, as a precaution (and the lexer rejects
   executable comments too). It checks in `BindParameters`, with the quoting and comment
   rules of MySqlConnector and the server. Tests: `Executable_comments_are_rejected_by_the_driver`
   (server side) and `MySqlStatementScannerTests` (unit).

   **Routine bodies.** A `;` inside the body of `CREATE PROCEDURE`, `FUNCTION`, `TRIGGER` or
   `EVENT ... BEGIN ... END` (and the `IF`, `CASE`, `LOOP`, `WHILE`, `REPEAT` blocks in it) is
   part of the statement. MySqlConnector sends the whole text as one `COM_QUERY`, and the server
   parses the compound statement as one; `DELIMITER` exists only in the `mysql` command-line
   client. Test: `Server_reads_a_compound_body_as_one_statement` (a `SET` in the body does not
   run when the procedure is created). The lexer and the driver share one rule
   (`src/LocalMcp.Core/Sql/StatementBodyTracker.cs`): the header is read up to where the body
   starts, block keywords count only where a statement starts (so `IF()` and `REPEAT()` do
   not), the body ends at the `END` of its outermost block, and anything after that `END`
   except one `;` is rejected. Reading the header matters: `CREATE PROCEDURE begin() SELECT
   1; SET @x = 7; END` is three statements to the server, and both checks reject it. Test:
   `A_routine_named_begin_does_not_open_a_body` (also logs what the raw server does).
   Statements outside those forms, such as MariaDB's `BEGIN NOT ATOMIC ... END` and `IF`
   outside a routine, are still rejected when they contain `;`.
4. **The server must read string literals the way the lexer does.** With
   `NO_BACKSLASH_ESCAPES` in the server's `sql_mode`, `'a\'` is a complete string to the
   server but an open one to a lexer that uses backslash escapes. That difference can
   hide a `;` from the lexer. The driver removes the mode for the session and forces
   MySqlConnector's `NoBackslashEscapes=false`, so parameter values are escaped the same
   way. Unit test: `Connection_string_forces_backslash_escaping_of_parameters`.
   `ANSI_QUOTES` in the server's `sql_mode` has the same kind of effect: it makes `"..."`
   an identifier, in which a backslash is not an escape, so `SELECT "a\"; DROP TABLE t; -- "`
   would be one string literal to the lexer and the driver's scanner but two statements to
   the server. The driver therefore removes `ANSI_QUOTES` from the session's `sql_mode`
   too, in the same statement. Unit test: `Session_setup_sets_the_access_mode_and_backslash_escapes`
   checks the statement (not yet a server with `ANSI_QUOTES` set globally).
5. **Nothing leaks through the connection pool.** The driver forces
   `ConnectionReset=true` (MySqlConnector resets temporary tables, user variables,
   `GET_LOCK` locks and session variables before it reuses a connection). It also sets
   the access mode on every open in both modes. Tests:
   `Exec_commits_and_a_read_only_call_does_not_leave_the_pool_read_only`, and the
   temporary-table and user-variable rows below.

The driver also forces these client settings: `AllowLoadLocalInfile=false` (otherwise
`LOAD DATA LOCAL INFILE` lets the server read any file the app can read) and
`PersistSecurityInfo=false`.

## What is blocked and what is not

READ_ONLY_VIOLATION is error 1792 / SQLSTATE 25006
(`ER_CANT_EXECUTE_IN_READ_ONLY_TRANSACTION`, the same number on both engines).

| Side effect | MySQL 8.4 | MariaDB 10.6 / 11.4 | Evidence |
| --- | --- | --- | --- |
| `INSERT`, `UPDATE`, `DELETE`, `REPLACE`, `INSERT ... SELECT` on tables | Blocked, READ_ONLY_VIOLATION | Blocked, READ_ONLY_VIOLATION | Test `Read_only_blocks_insert_update_delete` |
| Writes inside a stored procedure (`CALL p()`) | Blocked | Blocked | Test `Read_only_blocks_writes_inside_stored_procedures` |
| `CREATE TABLE`, `ALTER TABLE` | Blocked, READ_ONLY_VIOLATION | Blocked (code logged by the test) | Test `Read_only_blocks_ddl`; MySQL test suite `read_only_ddl` |
| `DROP TABLE`, `TRUNCATE`, `RENAME TABLE`, `CREATE DATABASE` | Blocked (code logged) | Blocked (code logged) | Test `Read_only_blocks_ddl` |
| DDL with only `START TRANSACTION READ ONLY` (no session setting) | **Not blocked** | **Not blocked** | Test `Read_only_transaction_alone_does_not_block_ddl`; why the driver sets the session |
| `CREATE USER` and other account management | Blocked (code logged) | Blocked (code logged) | Test `Side_effect_account_management_is_blocked` |
| `CREATE TEMPORARY TABLE` | Documented as blocked ("DDL on temporary tables is not permitted") | Documented as blocked | Docs only. The test logs the outcome and checks that the table is gone in the next call |
| DML on a temporary table | Documented as allowed | Documented as allowed | Docs only. Has no lasting effect: temporary tables end with the connection reset |
| User variables (`SET @x := 1`, `SELECT ... INTO @x`) | Not blocked; session only | Not blocked; session only | Test `Side_effect_user_variables_are_allowed_and_reset_between_calls` |
| `GET_LOCK()` named locks | **Not blocked.** Other sessions see the lock and can be made to wait | **Not blocked**, same | Test `Side_effect_get_lock_is_allowed_and_released_after_the_call`. Released when the connection is reset or closed. The test logs whether returning to the pool was enough |
| `SELECT ... INTO OUTFILE` / `INTO DUMPFILE` | **Not blocked.** Writes a file on the database host (needs `FILE`; directory limited by `secure_file_priv`) | **Not blocked**, same | Test `Side_effect_select_into_outfile_and_load_file_are_not_blocked` |
| `LOAD_FILE()` | **Not blocked.** Reads a file on the database host (needs `FILE`, `secure_file_priv`) | **Not blocked**, same | Same test |
| `LOAD DATA LOCAL INFILE` | Refused by the client (`AllowLoadLocalInfile=false`) | Same | Unit test `Connection_string_gets_the_secret_and_forced_options` |
| `LOAD DATA INFILE` (server file into a table) | Blocked as a write to a table | Blocked | Docs only (it is an `INSERT`) |
| `SET GLOBAL ...` (with `SYSTEM_VARIABLES_ADMIN` or `SUPER`) | **Not blocked.** Lasts until restart | **Not blocked**, same | Test `Side_effect_set_global_is_not_blocked` |
| `SET PERSIST` (MySQL) | **Not blocked** as far as documented: writes `mysqld-auto.cnf` | n/a | Docs only |
| Sequences: `NEXTVAL()`, `SETVAL()` | n/a (no sequences; `AUTO_INCREMENT` only moves on `INSERT`, which is blocked) | **Not verified.** Expected to be blocked, since the sequence table is opened for writing | Test `Side_effect_mariadb_sequences` accepts both outcomes and logs which. If allowed, the advance is permanent (as with PostgreSQL's `nextval`) |
| `KILL`, `KILL QUERY` of other connections | Not blocked (needs `CONNECTION_ADMIN`/`SUPER` for other users' sessions) | Not blocked | Docs only |
| `FLUSH`, `RESET`, `PURGE BINARY LOGS`, `INSTALL PLUGIN`, `SHUTDOWN` | Not assessed; gated by `RELOAD`, `SUPER`, `SHUTDOWN` and similar privileges | Not assessed | Docs only |
| Locking reads (`SELECT ... FOR UPDATE` / `FOR SHARE`) | Not assessed. Any locks last until the rollback at the end of the call | Not assessed | Docs only |
| `SLEEP()`, `BENCHMARK()`, expensive queries | Not blocked; limited by the query timeout | Not blocked | Test `Command_timeout_is_timeout` (timeout path) |
| `CREATE PROCEDURE`, `FUNCTION`, `TRIGGER`, `EVENT` | Expected blocked, READ_ONLY_VIOLATION (the test asserts it; not yet run in CI) | Expected blocked (the test requires that nothing is created and logs the code) | Test `Creating_a_routine_in_a_read_only_call_fails` |
| A stored routine that runs `SET SESSION TRANSACTION READ WRITE` and then DDL | Possible gap: DDL inside it would run read-write. Creating such a routine is DDL, so it needs `db_exec` (write mode, and the user's approval in Ask mode, where the prompt shows the whole body); a later read-only call can then `CALL` it | Same | Docs only (reasoning from item 2 above) |

## Other driver behaviour worth knowing

- **Placeholders.** The lexer turns `?` into `@p1..@pn`. MySqlConnector treats a bare
  `?` (from `??`) outside quotes as a positional parameter and binds it to the
  parameter at the same position, even when the others are named. MySQL has no syntax
  that uses `?` outside a string, so the driver rejects it with `USAGE`. A `?` inside a
  string literal, quoted identifier or comment is not touched. Tests:
  `MySqlStatementScannerTests`, `A_bare_question_mark_is_a_usage_error`,
  `Parameters_bind_in_order_and_question_marks_in_literals_stay`.
- **User variables** (`@x`) are allowed in SQL (`AllowUserVariables=true`). The
  placeholders the pipeline binds are always `@p1..@pn`.
- **MariaDB JSON** is `LONGTEXT` with a `json_valid` check, and MySqlConnector does not
  read MariaDB's extended type metadata. A MariaDB JSON column is therefore reported as
  `LONGTEXT` and returned as a string. MySQL's `JSON` type is returned as embedded JSON.
- **Dates.** MySQL `DATETIME` and `TIMESTAMP` carry no offset, so they are returned as
  RFC 3339 local date-times (`2024-02-29T13:14:15.123456`). `TIMESTAMP` is shown in the
  session time zone. Zero and partial dates keep MySQL's text form (`0000-00-00
  00:00:00`, `0000-00-00`). `TIME` is a duration (`-838:59:59` to `838:59:59`) and keeps
  MySQL's form.
