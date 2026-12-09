using System.Collections;
using System.Data.Common;

namespace LocalMcp.Core.Tests.Data.MySql;

/// <summary>A one-row reader whose columns report a MySqlConnector-style type name and CLR type.</summary>
internal sealed class FakeDataReader(params (string DataTypeName, Type FieldType, object Value)[] columns) : DbDataReader
{
    public override int FieldCount => columns.Length;

    public override bool HasRows => true;

    public override bool IsClosed => false;

    public override int RecordsAffected => -1;

    public override int Depth => 0;

    public override object this[int ordinal] => GetValue(ordinal);

    public override object this[string name] => GetValue(GetOrdinal(name));

    public override string GetDataTypeName(int ordinal) => columns[ordinal].DataTypeName;

    public override Type GetFieldType(int ordinal) => columns[ordinal].FieldType;

    public override object GetValue(int ordinal) => columns[ordinal].Value;

    public override string GetName(int ordinal) => "c" + ordinal;

    public override int GetOrdinal(string name) => int.Parse(name.AsSpan(1), provider: null);

    public override bool IsDBNull(int ordinal) => columns[ordinal].Value is DBNull;

    public override string GetString(int ordinal) => (string)GetValue(ordinal);

    public override decimal GetDecimal(int ordinal) => (decimal)GetValue(ordinal);

    public override bool GetBoolean(int ordinal) => (bool)GetValue(ordinal);

    public override byte GetByte(int ordinal) => (byte)GetValue(ordinal);

    public override char GetChar(int ordinal) => (char)GetValue(ordinal);

    public override DateTime GetDateTime(int ordinal) => (DateTime)GetValue(ordinal);

    public override double GetDouble(int ordinal) => (double)GetValue(ordinal);

    public override float GetFloat(int ordinal) => (float)GetValue(ordinal);

    public override Guid GetGuid(int ordinal) => (Guid)GetValue(ordinal);

    public override short GetInt16(int ordinal) => (short)GetValue(ordinal);

    public override int GetInt32(int ordinal) => (int)GetValue(ordinal);

    public override long GetInt64(int ordinal) => (long)GetValue(ordinal);

    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();

    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();

    public override int GetValues(object[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var n = Math.Min(values.Length, columns.Length);
        for (var i = 0; i < n; i++)
        {
            values[i] = columns[i].Value;
        }

        return n;
    }

    public override bool NextResult() => false;

    public override bool Read() => false;

    public override IEnumerator GetEnumerator() => throw new NotSupportedException();
}
