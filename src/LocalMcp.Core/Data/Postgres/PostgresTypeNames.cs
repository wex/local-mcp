namespace LocalMcp.Core.Data.Postgres;

/// <summary>Column type names as the result shape shows them (SPEC 6: INT8, TEXT, ...).</summary>
internal static class PostgresTypeNames
{
    /// <summary>
    /// PostgreSQL's internal type name (<c>pg_type.typname</c>: int8, varchar, timestamptz,
    /// jsonb, bpchar) in upper case. For an array pass the <b>element</b> type's name and
    /// <paramref name="isArray"/> true: the result is <c>INT4[]</c> rather than the internal
    /// <c>_int4</c>.
    /// </summary>
    public static string ToColumnTypeName(string internalName, bool isArray)
    {
        ArgumentNullException.ThrowIfNull(internalName);
        var name = internalName.ToUpperInvariant();
        return isArray ? name + "[]" : name;
    }
}
