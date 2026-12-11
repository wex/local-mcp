"""The host API of local-mcp's Python scripts (run_python).

local-mcp puts this package on the script's path. It talks to the app over a named pipe
made for this run, and every call gets the same guardrails as the matching tool: profiles,
write modes and approval, API sources, the session's workspace and the activity log.

    import localmcp

    db = localmcp.open("sales")                 # fails here for an unknown profile
    rows = db.query("SELECT id, total FROM orders WHERE total > ?", [100])
    rows.columns                                # [{"name": "id", "type": "INT4"}, ...]
    rows.truncated                              # True when a row or size limit cut the result
    db.exec("UPDATE orders SET seen = ? WHERE id = ?", [True, 7])   # {"rows_affected": 1, ...}
    db.tables()                                 # [{"schema": ..., "name": ..., "kind": "table"}]
    db.describe("orders")                       # columns, primary key, foreign keys, indexes

    localmcp.workspace.query("SELECT count(*) AS n FROM readings")
    localmcp.workspace.import_file("readings", "readings.csv", replace=True)

    r = localmcp.api.get("crm", "v1/customers", query={"page": 2})
    r["status"], r["json"]

    localmcp.output({"count": len(rows)})       # the result; the last call wins
    localmcp.args                               # the call's args (a list)

A host call that fails raises HostError; its ``code`` is the wire code (USAGE,
UNKNOWN_PROFILE, QUERY_ERROR, APPROVAL_DENIED, ...) and ``message`` the reason.

Query parameters (``params``) are a list or tuple. Each value may be None, bool, int
(64-bit), float (finite), str, decimal.Decimal (sent as an exact decimal), datetime.datetime,
datetime.date and datetime.time (sent as ISO 8601 text, e.g. "2026-12-11T10:30:00+02:00"),
bytes, bytearray and memoryview (sent as base64 text, the form binary results come back in)
and uuid.UUID (sent as text). Results are plain JSON values, as JSON gives them: dates are
ISO 8601 strings, decimals and integers beyond 2**53 strings, binary base64 strings.

Values passed to output() and API bodies, queries, headers and variables must be JSON
values (dict, list, str, int, float, bool, None); anything else raises TypeError.

The connection is made on first use. Calls are serialised, so threads may share it. Only
the script process itself can connect, once: subprocesses cannot use localmcp.
Standard library only; Python 3.10 or later.
"""

import base64 as _base64
import builtins as _builtins
import datetime as _datetime
import decimal as _decimal
import json as _json
import math as _math
import os as _os
import struct as _struct
import threading as _threading
import uuid as _uuid

__all__ = ["HostError", "Rows", "Connection", "args", "output", "open", "workspace", "api"]

PROTOCOL = 1

# Frames are a 4-byte little-endian length and that many bytes of UTF-8 JSON, both ways.
_MAX_FRAME = 64 * 1024 * 1024
_HEADER = _struct.Struct("<I")
_INT64_MIN = -(2**63)
_INT64_MAX = 2**63 - 1


class HostError(Exception):
    """A host call failed. ``code`` is the wire code (e.g. "APPROVAL_DENIED"), ``message`` the reason."""

    def __init__(self, code, message):
        super().__init__(f"{code}: {message}")
        self.code = code
        self.message = message

    def __reduce__(self):
        return (type(self), (self.code, self.message))


class Rows(list):
    """Rows of a query: a list of dicts, with ``columns`` ([{"name", "type"}]) and ``truncated``."""

    def __init__(self, rows=(), columns=(), truncated=False):
        super().__init__(rows)
        self.columns = list(columns)
        self.truncated = bool(truncated)


def _rows(result):
    if not isinstance(result, dict):
        raise HostError("INTERNAL", "The app sent a query result in an unexpected form.")
    return Rows(result.get("rows") or (), result.get("columns") or (), result.get("truncated", False))


def _encode(message, where):
    try:
        text = _json.dumps(message, ensure_ascii=False, allow_nan=False, separators=(",", ":"))
        return text.encode("utf-8")
    except (TypeError, ValueError) as e:
        raise TypeError(
            f"{where}: the value cannot be sent as JSON ({e}). Pass only dict, list, str, int, "
            "float (not NaN or infinity), bool and None; convert other values first, e.g. "
            "str(x), float(x) or x.isoformat()."
        ) from None


def _read_exact(pipe, count):
    buffer = bytearray()
    while len(buffer) < count:
        chunk = pipe.read(count - len(buffer))
        if not chunk:
            return None
        buffer += chunk
    return bytes(buffer)


def _write_all(pipe, data):
    view = memoryview(data)
    while view:
        written = pipe.write(view)
        if written is None:
            written = 0
        view = view[written:]
    pipe.flush()


def _read_frame(pipe):
    header = _read_exact(pipe, _HEADER.size)
    if header is None:
        return None
    (length,) = _HEADER.unpack(header)
    if length > _MAX_FRAME:
        raise OSError(f"the app sent a frame of {length} bytes")
    body = _read_exact(pipe, length)
    if body is None:
        return None
    message = _json.loads(body.decode("utf-8"))
    if not isinstance(message, dict):
        raise OSError("the app sent a frame that is not a JSON object")
    return message


class _Client:
    """The run's one connection to the app; every request holds the lock until its answer."""

    def __init__(self):
        self._lock = _threading.Lock()
        self._pipe = None
        self._args = None
        self._failure = None
        self._next_id = 0

    def args(self):
        with self._lock:
            self._connect()
            return self._args

    def call(self, method, where, fields):
        with self._lock:
            self._connect()
            self._next_id += 1
            request_id = self._next_id
            message = {"id": request_id, "method": method}
            message.update(fields)
            data = _encode(message, where)
            if len(data) > _MAX_FRAME:
                raise HostError(
                    "LIMIT_EXCEEDED",
                    f"{where}: the request is {len(data)} bytes; at most {_MAX_FRAME} bytes can be "
                    "sent to the app at once. Write large data to a file in the run folder and use "
                    "localmcp.workspace.import_file.",
                )
            try:
                _write_all(self._pipe, _HEADER.pack(len(data)) + data)
                response = _read_frame(self._pipe)
            except BaseException as e:
                # A broken or interrupted exchange leaves the stream out of step: close it.
                self._close("The connection to the local-mcp app was lost; the run is probably ending.")
                if isinstance(e, (OSError, ValueError)):
                    raise self._failed() from None
                raise
            if response is None:
                self._close("The local-mcp app closed the connection; the run is probably ending.")
                raise self._failed()
        error = response.get("error")
        if error is not None:
            if not isinstance(error, dict):
                raise HostError("INTERNAL", "The app sent an error in an unexpected form.")
            raise HostError(str(error.get("code") or "INTERNAL"), str(error.get("message") or ""))
        return response.get("result")

    def _connect(self):
        if self._pipe is not None:
            return
        if self._failure is not None:
            raise self._failed()
        name = _os.environ.get("LOCALMCP_PIPE")
        token = _os.environ.get("LOCALMCP_TOKEN")
        if not name or not token:
            raise HostError(
                "USAGE",
                "localmcp is not connected: LOCALMCP_PIPE and LOCALMCP_TOKEN are not set. It works "
                "only in the script process that local-mcp starts (run_python), not in a "
                "subprocess or outside local-mcp.",
            )
        # The token is for this process only; subprocesses do not inherit it.
        _os.environ.pop("LOCALMCP_TOKEN", None)
        _os.environ.pop("LOCALMCP_PIPE", None)
        try:
            pipe = _builtins.open("\\\\.\\pipe\\" + name, "r+b", buffering=0)
        except OSError as e:
            self._failure = (
                "CONNECTION_FAILED",
                f"Cannot reach the local-mcp app ({e.strerror or e}). Only the script process can "
                "connect, once per run.",
            )
            raise self._failed() from None
        try:
            _write_all(pipe, self._frame({"token": token, "protocol": PROTOCOL}))
            hello = _read_frame(pipe)
        except (OSError, ValueError):
            hello = None
        if not hello or hello.get("ok") is not True:
            try:
                pipe.close()
            except OSError:
                pass
            self._failure = ("CONNECTION_FAILED", "The local-mcp app refused the connection.")
            raise self._failed()
        args = hello.get("args")
        self._args = args if isinstance(args, list) else []
        self._pipe = pipe

    @staticmethod
    def _frame(message):
        data = _encode(message, "localmcp")
        return _HEADER.pack(len(data)) + data

    def _close(self, reason):
        pipe, self._pipe = self._pipe, None
        self._failure = ("CONNECTION_FAILED", reason)
        if pipe is not None:
            try:
                pipe.close()
            except OSError:
                pass

    def _failed(self):
        code, message = self._failure
        return HostError(code, message)


_client = _Client()


def __getattr__(name):
    # localmcp.args connects on first use, like every other call.
    if name == "args":
        return _client.args()
    raise AttributeError(f"module 'localmcp' has no attribute '{name}'")


def __dir__():
    return sorted(list(globals()) + ["args"])


def _param(value, index):
    if value is None or isinstance(value, (bool, str)):
        return value
    if isinstance(value, int):
        if _INT64_MIN <= value <= _INT64_MAX:
            return value
        raise HostError("USAGE", f"params[{index}] is an integer outside the 64-bit range; pass it as a str or a Decimal.")
    if isinstance(value, float):
        if _math.isfinite(value):
            return value
        raise HostError("USAGE", f"params[{index}] is {value}; pass a finite number, a str or None.")
    if isinstance(value, _decimal.Decimal):
        if value.is_finite():
            return {"decimal": str(value)}
        raise HostError("USAGE", f"params[{index}] is Decimal('{value}'); pass a finite number, a str or None.")
    if isinstance(value, (_datetime.datetime, _datetime.date, _datetime.time)):
        return value.isoformat()
    if isinstance(value, (bytes, bytearray, memoryview)):
        return _base64.b64encode(bytes(value)).decode("ascii")
    if isinstance(value, _uuid.UUID):
        return str(value)
    raise HostError(
        "USAGE",
        f"params[{index}] is a {type(value).__name__}; each parameter must be None, bool, int, "
        "float, str, Decimal, datetime, date, time, bytes or UUID.",
    )


def _params(params):
    if params is None:
        return []
    if not isinstance(params, (list, tuple)):
        raise HostError("USAGE", "params must be a list or tuple of values, e.g. [1, 'a'].")
    return [_param(value, index) for index, value in enumerate(params)]


def output(value):
    """Sets the script's result (any JSON value); the last call wins."""
    _client.call("output", "localmcp.output(value)", {"value": value})


class Connection:
    """A profile opened with localmcp.open(profile)."""

    __slots__ = ("profile",)

    def __init__(self, profile):
        self.profile = profile

    def query(self, sql, params=None):
        """Runs a read-only statement; returns Rows."""
        return _rows(_client.call("query", "conn.query(sql, params)", {"profile": self.profile, "sql": sql, "params": _params(params)}))

    def exec(self, sql, params=None):
        """Runs a writing statement, subject to the profile's write mode and approval."""
        return _client.call("exec", "conn.exec(sql, params)", {"profile": self.profile, "sql": sql, "params": _params(params)})

    def tables(self, schema=None):
        """Tables and views: [{"schema", "name", "kind"}]."""
        return _client.call("tables", "conn.tables(schema)", {"profile": self.profile, "schema": schema})

    def describe(self, table):
        """Columns, primary key, foreign keys and indexes of a table."""
        return _client.call("describe", "conn.describe(table)", {"profile": self.profile, "table": table})

    def __repr__(self):
        return f"<localmcp.Connection {self.profile!r}>"


def open(profile):  # noqa: A001 - the host API's name, as in run_js
    """Opens a profile by name; an unknown profile raises HostError UNKNOWN_PROFILE here."""
    return Connection(_client.call("open", "localmcp.open(profile)", {"profile": profile}))


class _Workspace:
    """The session's workspace (DuckDB)."""

    def query(self, sql, params=None):
        """Queries the workspace; returns Rows."""
        return _rows(_client.call("workspace_query", "localmcp.workspace.query(sql, params)", {"sql": sql, "params": _params(params)}))

    def import_file(self, table, name, replace=False, sheet=None):
        """
        Imports a file this script wrote in its run folder (CSV, Parquet, JSON, NDJSON or
        Excel, by extension) into a workspace table. ``name`` is relative to the run folder.
        """
        if isinstance(name, _os.PathLike):
            name = _os.fspath(name)
        fields = {"table": table, "name": name, "replace": replace, "sheet": sheet}
        return _client.call("import_file", "localmcp.workspace.import_file(table, name, replace, sheet)", fields)

    def __repr__(self):
        return "<localmcp.workspace>"


class _Api:
    """API sources the user set up (list_apis); responses are dicts
    {status, headers, content_type, json, text, truncated}."""

    def get(self, api, path, query=None, headers=None, method="GET", body=None):
        """A read: GET, HEAD, or POST on one of the API's read paths."""
        fields = {"api": api, "path": path, "http_method": method, "query": query, "headers": headers}
        if body is not None:
            fields["body"] = body
        return _client.call("api_get", "localmcp.api.get(api, path, query, headers, method, body)", fields)

    def request(self, api, method, path, query=None, headers=None, body=None, form=None):
        """A write (POST, PUT, PATCH, DELETE), subject to the API's write mode and approval."""
        fields = {"api": api, "http_method": method, "path": path, "query": query, "headers": headers}
        if body is not None:
            fields["body"] = body
        if form is not None:
            fields["form"] = form
        return _client.call("api_request", "localmcp.api.request(api, method, path, query, headers, body, form)", fields)

    def graphql(self, api, query, variables=None, operation_name=None):
        """A GraphQL query, or a mutation subject to the API's write mode and approval."""
        fields = {"api": api, "query": query, "variables": variables, "operation_name": operation_name}
        return _client.call("graphql", "localmcp.api.graphql(api, query, variables, operation_name)", fields)

    def __repr__(self):
        return "<localmcp.api>"


workspace = _Workspace()
api = _Api()
