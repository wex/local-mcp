using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Tests.Sql;

/// <summary>
/// Statements with bodies, shared by the SQL lexer tests and the MySQL scanner tests so both
/// are held to the same rule.
/// </summary>
public static class StatementBodyCases
{
    private const SqlDialect Pg = SqlDialect.PostgreSql;
    private const SqlDialect My = SqlDialect.MySql;
    private const SqlDialect Lite = SqlDialect.Sqlite;

    /// <summary>One statement each: the ';' inside the body stays, one trailing ';' goes.</summary>
    private static readonly (SqlDialect Dialect, string Sql)[] AcceptedCases =
    [
        // SQLite triggers.
        (Lite, "CREATE TRIGGER tr AFTER INSERT ON t BEGIN INSERT INTO log VALUES (new.id); END"),
        (Lite, "CREATE TRIGGER tr AFTER INSERT ON t BEGIN INSERT INTO log VALUES (new.id); DELETE FROM q; END;"),
        (Lite, "create temp trigger if not exists tr before update of a on t for each row when new.a > 0 begin update t set b = 1; end ;"),
        (Lite, "CREATE TEMPORARY TRIGGER tr AFTER DELETE ON t WHEN CASE WHEN old.a THEN 1 ELSE 0 END BEGIN SELECT CASE old.a WHEN 1 THEN 'x' ELSE 'y' END; SELECT 2; END"),
        (Lite, "CREATE TRIGGER tr AFTER INSERT ON t BEGIN SELECT 'END; DROP TABLE x;'; /* END; */ -- END;\nINSERT INTO log(\"end\", [end], `end`) VALUES (new.end); END"),
        (Lite, "CREATE TRIGGER tr AFTER INSERT ON main.\"begin\" BEGIN SELECT 1; END"),
        (Lite, "CREATE TRIGGER tr AFTER INSERT ON t BEGIN SELECT RAISE(ABORT, 'no; end'); END"),

        // PostgreSQL SQL-standard bodies and $$ bodies.
        (Pg, "CREATE FUNCTION f(a int) RETURNS int LANGUAGE sql BEGIN ATOMIC SELECT a + 1; END"),
        (Pg, "CREATE OR REPLACE PROCEDURE p() LANGUAGE sql BEGIN ATOMIC INSERT INTO t VALUES (1); INSERT INTO t VALUES (CASE WHEN true THEN 2 ELSE 3 END); END;"),
        (Pg, "create function f() returns table (\"begin\" int, atomic int) language sql immutable begin atomic select 1, 2; end"),
        (Pg, "CREATE FUNCTION f() RETURNS text LANGUAGE sql BEGIN ATOMIC SELECT 'END; x'; SELECT $q$END;$q$; SELECT E'\\'END;'; /* END; */ SELECT t.end FROM t; END"),
        (Pg, "CREATE FUNCTION f() RETURNS int AS $$ SELECT 1; SELECT 2 $$ LANGUAGE sql;"),
        (Pg, "CREATE PROCEDURE p() LANGUAGE plpgsql AS $body$ BEGIN IF true THEN PERFORM 1; END IF; END $body$"),

        // MySQL and MariaDB routines.
        (My, "CREATE PROCEDURE p() BEGIN SELECT 1; SELECT 2; END"),
        (My, "create procedure p() begin select 1; end;"),
        (My, "CREATE DEFINER=`root`@`%` PROCEDURE IF NOT EXISTS db.p(IN a INT, OUT b DECIMAL(10,2)) COMMENT 'x; END' SQL SECURITY INVOKER MODIFIES SQL DATA BEGIN DECLARE x INT DEFAULT 0; SET b = a; END;"),
        (My, "CREATE DEFINER = 'u'@'localhost' FUNCTION f(a INT) RETURNS VARCHAR(20) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT DETERMINISTIC READS SQL DATA BEGIN IF a > 0 THEN RETURN 'pos'; ELSEIF a < 0 THEN RETURN 'neg'; ELSE RETURN IF(a = 0, 'zero', REPEAT('x', 2)); END IF; END"),
        (My, "CREATE DEFINER = CURRENT_USER() FUNCTION f() RETURNS DOUBLE PRECISION UNSIGNED DETERMINISTIC BEGIN DECLARE x DOUBLE DEFAULT 1; RETURN x; END"),
        (My, "CREATE TRIGGER tr BEFORE INSERT ON t FOR EACH ROW BEGIN SET NEW.a = REPEAT('x', 2); IF NEW.b IS NULL THEN SET NEW.b = 0; END IF; END"),
        (My, "CREATE TRIGGER tr AFTER UPDATE ON `begin` FOR EACH ROW FOLLOWS `begin` BEGIN INSERT INTO log VALUES (OLD.id); END"),
        (My, "CREATE EVENT e ON SCHEDULE EVERY 1 DAY STARTS CURRENT_TIMESTAMP ON COMPLETION PRESERVE ENABLE COMMENT 'DO; END' DO BEGIN DELETE FROM log WHERE ts < NOW() - INTERVAL 7 DAY; OPTIMIZE TABLE log; END"),
        (My, "CREATE PROCEDURE p() BEGIN DECLARE i INT DEFAULT 0; lbl: LOOP SET i = i + 1; IF i > 3 THEN LEAVE lbl; END IF; END LOOP lbl; WHILE i > 0 DO SET i = i - 1; END WHILE; w: REPEAT SET i = i + 1; UNTIL i >= 3 END REPEAT w; END"),
        (My, "CREATE PROCEDURE p(x INT) BEGIN CASE x WHEN 1 THEN SELECT CASE WHEN x > 0 THEN 'a' ELSE 'b' END; ELSE BEGIN END; END CASE; END"),
        (My, "CREATE PROCEDURE p() BEGIN DECLARE done INT DEFAULT 0; DECLARE c CURSOR FOR SELECT a FROM t; DECLARE CONTINUE HANDLER FOR SQLSTATE VALUE '02000', NOT FOUND, 1062 SET done = 1; DECLARE EXIT HANDLER FOR SQLEXCEPTION BEGIN ROLLBACK; RESIGNAL; END; SELECT 1; END"),
        (My, "CREATE PROCEDURE p() outer_block: BEGIN SELECT 1; END outer_block"),
        (My, "CREATE PROCEDURE p() BEGIN SELECT 'END; DROP TABLE x', \"END IF;\", `end`, t.end, t.`case` FROM t; # END;\n-- END;\n/* END; */ END"),
        (My, "CREATE PROCEDURE p() BEGIN SET @case = 1; SET @end = 2; SELECT @begin, @@session.sql_mode; END"),
        (My, "CREATE PROCEDURE p() BEGIN FOR i IN 1..3 DO SELECT i; END FOR; END"),
        (My, "CREATE OR REPLACE AGGREGATE FUNCTION agg(x INT) RETURNS INT BEGIN DECLARE s INT DEFAULT 0; DECLARE CONTINUE HANDLER FOR NOT FOUND RETURN s; LOOP FETCH GROUP NEXT ROW; SET s = s + x; END LOOP; END"),
        (My, "CREATE PROCEDURE p(a INT) IF a > 0 THEN SELECT 1; ELSE SELECT 2; END IF"),
        (My, "CREATE PROCEDURE p() BEGIN NOT ATOMIC SELECT 1; END"),
        (My, "CREATE FUNCTION f() RETURNS INT RETURN 1"),
        (My, "CREATE PROCEDURE p() SELECT CASE WHEN 1 THEN 2 END FROM t"),
    ];

    /// <summary>More than one statement: before, around or after a body, or not a body form at all.</summary>
    private static readonly (SqlDialect Dialect, string Sql)[] MultipleStatementCases =
    [
        (Lite, "CREATE TRIGGER tr AFTER INSERT ON t BEGIN SELECT 1; END; DROP TABLE x"),
        (Lite, "CREATE TRIGGER tr AFTER INSERT ON t BEGIN SELECT 1; END DROP TABLE x"),
        (Lite, "DROP TABLE x; CREATE TRIGGER tr AFTER INSERT ON t BEGIN SELECT 1; END"),
        (Lite, "BEGIN; DELETE FROM t; END"),
        (Lite, "CREATE VIEW v AS SELECT CASE WHEN 1 THEN 2 END; DROP TABLE x"),
        (Lite, "CREATE TRIGGER tr AFTER INSERT ON t BEGIN INSERT INTO x(end) VALUES (1); DROP TABLE y; END"),
        (Lite, "CREATE TRIGGER tr AFTER INSERT ON t BEGIN SELECT 1; END;;"),
        (Lite, "CREATE TRIGGER tr AFTER INSERT ON t BEGIN SELECT :case, @case, #case, $case; END; DROP TABLE x; END"),
        (Pg, "CREATE FUNCTION f() RETURNS int LANGUAGE sql BEGIN ATOMIC SELECT 1; END; DROP TABLE x"),
        (Pg, "CREATE FUNCTION f() RETURNS int AS $$ SELECT 1 $$ LANGUAGE sql; DROP TABLE x"),
        (Pg, "DO $$ BEGIN END $$; DROP TABLE x"),
        (Pg, "BEGIN; SELECT 1; END"),
        (Pg, "CREATE FUNCTION f() RETURNS int LANGUAGE sql BEGIN SELECT 1; END"),
        (Pg, "CREATE FUNCTION f() AS TABLE SELECT begin atomic FROM t; DROP TABLE x; END"),
        (Pg, "CREATE TABLE t (a int); CREATE FUNCTION f() RETURNS int LANGUAGE sql BEGIN ATOMIC SELECT 1; END"),
        (My, "CREATE PROCEDURE p() BEGIN SELECT 1; END; DROP TABLE x"),
        (My, "CREATE PROCEDURE p() BEGIN SELECT 1; END DROP TABLE x"),
        (My, "CREATE PROCEDURE p() lbl: BEGIN SELECT 1; END lbl; DROP TABLE x"),
        (My, "CREATE PROCEDURE begin() SELECT 1; DROP TABLE x; END"),
        (My, "CREATE FUNCTION f() RETURNS INT RETURN IF(1, 2, 3); DROP TABLE x; END IF"),
        (My, "CREATE TRIGGER tr BEFORE INSERT ON begin FOR EACH ROW SET NEW.a = 1; DROP TABLE x; END"),
        (My, "CREATE PROCEDURE p() BEGIN SET @case = 1; END; DROP TABLE x; END"),
        (My, "CREATE PROCEDURE p() BEGIN SELECT t.case FROM t; END; DROP TABLE x; END"),
        (My, "CREATE PROCEDURE p() BEGIN SELECT 1 AS end; DROP TABLE x; END"),
        (My, "BEGIN NOT ATOMIC SELECT 1; SELECT 2; END"),
        (My, "IF 1 THEN SELECT 1; END IF"),
        (My, "SELECT 1; CREATE PROCEDURE p() BEGIN SELECT 1; END"),
        (My, "CREATE VIEW v AS SELECT CASE WHEN 1 THEN 2 END; DROP TABLE x"),
        (My, "CREATE PROCEDURE p() BEGIN SELECT 1; END;;"),
        (My, "CREATE EVENT e ON SCHEDULE EVERY 1 DAY DO DELETE FROM t; DROP TABLE x"),
    ];

    /// <summary>A body that is never closed, or a block closed with the wrong END.</summary>
    private static readonly (SqlDialect Dialect, string Sql, string Message)[] UnbalancedCases =
    [
        (Lite, "CREATE TRIGGER tr AFTER INSERT ON t BEGIN SELECT 1;", "not closed"),
        (Lite, "CREATE TRIGGER tr AFTER INSERT ON t BEGIN SELECT CASE WHEN 1 THEN 2; END", "not closed"),
        (Pg, "CREATE FUNCTION f() RETURNS int LANGUAGE sql BEGIN ATOMIC SELECT 1;", "not closed"),
        (My, "CREATE PROCEDURE p() BEGIN SELECT 1;", "not closed"),
        (My, "CREATE PROCEDURE p() BEGIN IF 1 THEN SELECT 1; END IF;", "not closed"),
        (My, "CREATE PROCEDURE p() BEGIN BEGIN SELECT 1; END;", "not closed"),
        (My, "CREATE PROCEDURE p() BEGIN IF 1 THEN SELECT 1; END; END", "END IF"),
        (My, "CREATE PROCEDURE p() BEGIN LOOP SELECT 1; END; END", "END LOOP"),
        (My, "CREATE PROCEDURE p(a INT) IF a THEN SELECT 1; END", "END IF"),
        (My, "CREATE PROCEDURE p(a INT) BEGIN CASE a WHEN 1 THEN SELECT 1; END; END", "END CASE"),
    ];

    public static TheoryData<SqlDialect, string> Accepted => Pairs(AcceptedCases);

    public static TheoryData<SqlDialect, string> MultipleStatements => Pairs(MultipleStatementCases);

    public static TheoryData<SqlDialect, string, string> Unbalanced
    {
        get
        {
            var data = new TheoryData<SqlDialect, string, string>();
            foreach (var (dialect, sql, message) in UnbalancedCases)
            {
                data.Add(dialect, sql, message);
            }

            return data;
        }
    }

    /// <summary>The MySQL statements of <see cref="Accepted"/>.</summary>
    public static TheoryData<string> MySqlAccepted => MySqlOnly(AcceptedCases);

    /// <summary>The MySQL statements of <see cref="MultipleStatements"/>.</summary>
    public static TheoryData<string> MySqlMultipleStatements => MySqlOnly(MultipleStatementCases);

    /// <summary>The MySQL statements of <see cref="Unbalanced"/>.</summary>
    public static TheoryData<string> MySqlUnbalanced => MySqlOnly(UnbalancedCases.Select(c => (c.Dialect, c.Sql)));

    private static TheoryData<SqlDialect, string> Pairs(IEnumerable<(SqlDialect Dialect, string Sql)> cases)
    {
        var data = new TheoryData<SqlDialect, string>();
        foreach (var (dialect, sql) in cases)
        {
            data.Add(dialect, sql);
        }

        return data;
    }

    private static TheoryData<string> MySqlOnly(IEnumerable<(SqlDialect Dialect, string Sql)> cases)
    {
        var data = new TheoryData<string>();
        foreach (var (_, sql) in cases.Where(c => c.Dialect == SqlDialect.MySql))
        {
            data.Add(sql);
        }

        return data;
    }
}
