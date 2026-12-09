using System.Collections;
using System.Text.Json.Nodes;
using Npgsql;
using Npgsql.PostgresTypes;
using NpgsqlTypes;

namespace LocalMcp.Core.Data.Postgres;

/// <summary>
/// Reads the PostgreSQL types that need more than the pipeline's generic CLR mapping
/// (<see cref="Contracts.IDatabaseDriver.TryReadValue"/>).
/// </summary>
internal static class PostgresValueReader
{
    public static bool TryRead(NpgsqlDataReader reader, int ordinal, out JsonNode? value)
    {
        value = null;
        PostgresType type;
        try
        {
            type = reader.GetPostgresType(ordinal);
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or InvalidCastException)
        {
            return false;
        }

        try
        {
            return TryRead(reader, ordinal, Unwrap(type), out value);
        }
        catch (Exception e) when (e is InvalidCastException or NotSupportedException or OverflowException or ArgumentException)
        {
            // Let the pipeline try its generic mapping; if the value cannot be read at all it
            // fails there with the driver's own exception.
            value = null;
            return false;
        }
    }

    /// <summary>Upper-case column type name: the internal name (INT8, TIMESTAMPTZ), arrays as <c>INT4[]</c>.</summary>
    public static string ColumnTypeName(PostgresType type)
    {
        ArgumentNullException.ThrowIfNull(type);

        // Npgsql's placeholder for a type it did not load (Server Compatibility Mode=NoTypeLoading).
        if (type is UnknownBackendType)
        {
            return "UNKNOWN";
        }

        return type is PostgresArrayType array
            ? PostgresTypeNames.ToColumnTypeName(array.Element.InternalName, isArray: true)
            : PostgresTypeNames.ToColumnTypeName(type.InternalName, isArray: false);
    }

    private static bool TryRead(NpgsqlDataReader reader, int ordinal, PostgresType type, out JsonNode? value)
    {
        value = null;
        if (type is PostgresArrayType array)
        {
            return TryReadArray(reader, ordinal, Unwrap(array.Element).InternalName, out value);
        }

        var name = type.InternalName;
        switch (name)
        {
            case "json" or "jsonb":
                value = PostgresValues.ParseJson(reader.GetFieldValue<string>(ordinal));
                return true;
            case "numeric":
                value = JsonValue.Create(ReadNumeric(reader, ordinal));
                return true;
            case "interval":
                value = JsonValue.Create(PostgresValues.FormatInterval(reader.GetFieldValue<NpgsqlInterval>(ordinal)));
                return true;
            case "timestamptz":
                value = JsonValue.Create(PostgresValues.FormatTimestampTz(reader.GetFieldValue<DateTime>(ordinal)));
                return true;
            case "timestamp":
                value = JsonValue.Create(PostgresValues.FormatTimestamp(reader.GetFieldValue<DateTime>(ordinal)));
                return true;
            case "date":
                value = JsonValue.Create(PostgresValues.FormatDate(reader.GetFieldValue<DateTime>(ordinal)));
                return true;
            case "time":
                value = JsonValue.Create(PostgresValues.FormatTime(reader.GetFieldValue<TimeSpan>(ordinal)));
                return true;
            case "timetz":
                value = JsonValue.Create(PostgresValues.FormatTimeTz(reader.GetFieldValue<DateTimeOffset>(ordinal)));
                return true;
            case "inet":
                // The default CLR type, IPAddress, drops the netmask.
                value = JsonValue.Create(PostgresValues.FormatInet(reader.GetFieldValue<NpgsqlInet>(ordinal)));
                return true;
            case "bit" or "varbit":
                value = JsonValue.Create(PostgresValues.FormatBits(reader.GetFieldValue<BitArray>(ordinal)));
                return true;
        }

        var raw = reader.GetValue(ordinal);
        if (raw is string or bool or short or int or long or float or double or decimal or byte[])
        {
            // Text, integers, floats, booleans, money and bytea: the pipeline's SPEC 6 rules apply.
            return false;
        }

        // uuid, inet, cidr, macaddr, hstore, record, oid, "char", ranges, geometric types, ...
        value = PostgresValues.MapClrValue(raw, name);
        return true;
    }

    private static bool TryReadArray(NpgsqlDataReader reader, int ordinal, string elementName, out JsonNode? value)
    {
        value = null;
        object raw;
        switch (elementName)
        {
            case "numeric":
                // Npgsql reads numeric only through decimal, which cannot hold NaN, the
                // infinities or more than 28 digits; decode the wire format instead.
                if (PostgresValues.TryDecodeNumericArray(ReadRaw(reader, ordinal)) is { } numbers)
                {
                    value = numbers;
                    return true;
                }

                raw = reader.GetValue(ordinal);
                break;
            case "interval":
                // Read as TimeSpan by default, which fails for intervals with months.
                raw = TryGetIntervals(reader, ordinal) ?? reader.GetValue(ordinal);
                break;
            default:
                raw = reader.GetValue(ordinal);
                break;
        }

        if (raw is not Array clrArray || raw is byte[])
        {
            return false;
        }

        value = PostgresValues.MapArray(clrArray, elementName);
        return true;
    }

    private static NpgsqlInterval?[]? TryGetIntervals(NpgsqlDataReader reader, int ordinal)
    {
        try
        {
            return reader.GetFieldValue<NpgsqlInterval?[]>(ordinal);
        }
        catch (Exception e) when (e is InvalidCastException or NotSupportedException)
        {
            // Multi-dimensional arrays do not read as a one-dimensional CLR array.
            return null;
        }
    }

    /// <summary>
    /// numeric as the exact text PostgreSQL prints, decoded from the binary value. Npgsql's
    /// own numeric readers all go through <see cref="decimal"/> (28 digits, no NaN or
    /// infinity), so they are only the fallback for a value that is not in binary format.
    /// </summary>
    private static string ReadNumeric(NpgsqlDataReader reader, int ordinal) =>
        PostgresValues.TryDecodeNumeric(ReadRaw(reader, ordinal), out var text)
            ? text
            : PostgresValues.FormatDecimal(reader.GetFieldValue<decimal>(ordinal));

    /// <summary>The column's bytes as the server sent them.</summary>
    private static byte[] ReadRaw(NpgsqlDataReader reader, int ordinal)
    {
        using var stream = reader.GetStream(ordinal);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }
    private static PostgresType Unwrap(PostgresType type)
    {
        while (type is PostgresDomainType domain)
        {
            type = domain.BaseType;
        }

        return type;
    }
}
