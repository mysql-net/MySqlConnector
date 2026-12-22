using System.Buffers.Binary;
using System.Buffers.Text;
using System.Runtime.CompilerServices;
using System.Text;
using MySqlConnector.Core;
using MySqlConnector.Utilities;

namespace MySqlConnector;

/// <summary>
/// A single-use batch from <see cref="MariaDbBulkInsert.GetBatch"/>. Write values in column order.
/// The last column completes a row. All copies refer to the same batch.
/// </summary>
/// <remarks>
/// If a value exceeds the packet or batch size limit, the write throws <see cref="InvalidOperationException"/>
/// and discards only the current row. Send the completed rows or resume writing at the first column of a new row.
/// </remarks>
public readonly struct MariaDbBulkBatch : IDisposable
{
	internal MariaDbBulkBatch(MariaDbBulkInsert insert, long id)
	{
		m_insert = insert;
		m_id = id;
	}

	/// <summary>Number of complete rows in this batch.</summary>
	public int RowCount => Buffer.RowCount;

	/// <summary>Writes SQL NULL for the current column.</summary>
	public void WriteNull() => WriteIndicator(1);

	/// <summary>Uses the destination column's default value.</summary>
	public void WriteDefault() => WriteIndicator(2);

	/// <summary>Writes a <see cref="MySqlDbType.Bool"/> value.</summary>
	public void WriteBoolean(bool value)
	{
		var buffer = Buffer;
		buffer.StartValue(MySqlDbType.Bool, 1)[0] = value ? (byte) 1 : (byte) 0;
		buffer.FinishValue(1);
	}

	/// <summary>Writes a <see cref="MySqlDbType.Byte"/> value.</summary>
	public void WriteSByte(sbyte value)
	{
		var buffer = Buffer;
		buffer.StartValue(MySqlDbType.Byte, 1)[0] = unchecked((byte) value);
		buffer.FinishValue(1);
	}

	/// <summary>Writes a <see cref="MySqlDbType.UByte"/> value.</summary>
	public void WriteByte(byte value)
	{
		var buffer = Buffer;
		buffer.StartValue(MySqlDbType.UByte, 1)[0] = value;
		buffer.FinishValue(1);
	}

	/// <summary>Writes a <see cref="MySqlDbType.Int16"/> value.</summary>
	public void WriteInt16(short value)
	{
		var buffer = Buffer;
		BinaryPrimitives.WriteInt16LittleEndian(buffer.StartValue(MySqlDbType.Int16, 2), value);
		buffer.FinishValue(2);
	}

	/// <summary>Writes a <see cref="MySqlDbType.UInt16"/> value.</summary>
	public void WriteUInt16(ushort value)
	{
		var buffer = Buffer;
		BinaryPrimitives.WriteUInt16LittleEndian(buffer.StartValue(MySqlDbType.UInt16, 2), value);
		buffer.FinishValue(2);
	}

	/// <summary>Writes a <see cref="MySqlDbType.Int32"/> value.</summary>
	public void WriteInt32(int value)
	{
		var buffer = Buffer;
		BinaryPrimitives.WriteInt32LittleEndian(buffer.StartValue(MySqlDbType.Int32, 4), value);
		buffer.FinishValue(4);
	}

	/// <summary>Writes a <see cref="MySqlDbType.UInt32"/> value.</summary>
	public void WriteUInt32(uint value)
	{
		var buffer = Buffer;
		BinaryPrimitives.WriteUInt32LittleEndian(buffer.StartValue(MySqlDbType.UInt32, 4), value);
		buffer.FinishValue(4);
	}

	/// <summary>Writes a <see cref="MySqlDbType.Int64"/> value.</summary>
	public void WriteInt64(long value)
	{
		var buffer = Buffer;
		BinaryPrimitives.WriteInt64LittleEndian(buffer.StartValue(MySqlDbType.Int64, 8), value);
		buffer.FinishValue(8);
	}

	/// <summary>Writes a <see cref="MySqlDbType.UInt64"/> value.</summary>
	public void WriteUInt64(ulong value)
	{
		var buffer = Buffer;
		BinaryPrimitives.WriteUInt64LittleEndian(buffer.StartValue(MySqlDbType.UInt64, 8), value);
		buffer.FinishValue(8);
	}

	/// <summary>Writes a <see cref="MySqlDbType.Float"/> value.</summary>
	public void WriteFloat(float value)
	{
		var buffer = Buffer;
		BinaryPrimitives.WriteInt32LittleEndian(buffer.StartValue(MySqlDbType.Float, 4), Unsafe.As<float, int>(ref value));
		buffer.FinishValue(4);
	}

	/// <summary>Writes a <see cref="MySqlDbType.Double"/> value.</summary>
	public void WriteDouble(double value)
	{
		var buffer = Buffer;
		BinaryPrimitives.WriteInt64LittleEndian(buffer.StartValue(MySqlDbType.Double, 8), BitConverter.DoubleToInt64Bits(value));
		buffer.FinishValue(8);
	}

	/// <summary>Writes a decimal as invariant length-encoded text.</summary>
	public void WriteDecimal(decimal value)
	{
		var buffer = Buffer;
		var field = buffer.StartValue(MySqlDbType.NewDecimal, 33);
		if (!Utf8Formatter.TryFormat(value, field[1..], out var length))
			throw new FormatException("Unable to format the decimal value.");
		field[0] = (byte) length;
		buffer.FinishValue(1 + length);
	}

	/// <summary>Writes a DATETIME value with microsecond precision.</summary>
	public void WriteDateTime(DateTime value)
	{
		var buffer = Buffer;
		if (value.Kind != DateTimeKind.Unspecified && buffer.DateTimeKind != DateTimeKind.Unspecified && value.Kind != buffer.DateTimeKind)
			throw new ArgumentException("The value conflicts with the connection's DateTimeKind.", nameof(value));
		var field = buffer.StartValue(MySqlDbType.DateTime, 12);
		buffer.FinishValue(MySqlParameter.WriteDateTime(field, value));
	}

	/// <summary>Writes a TIME value with microsecond precision.</summary>
	public void WriteTime(TimeSpan value)
	{
		if (value == TimeSpan.MinValue)
			throw new ArgumentOutOfRangeException(nameof(value));
		var buffer = Buffer;
		var field = buffer.StartValue(MySqlDbType.Time, 13);
		buffer.FinishValue(MySqlParameter.WriteTime(field, value));
	}

	/// <summary>Encodes text directly into the batch as UTF-8. A null string writes SQL NULL.</summary>
	public void WriteString(string? value)
	{
		if (value is null)
			WriteNull();
		else
			WriteString(value.AsSpan());
	}

	/// <summary>Encodes text directly into the batch as UTF-8.</summary>
	public void WriteString(ReadOnlySpan<char> value)
	{
		var buffer = Buffer;
		// At most three UTF-8 bytes per UTF-16 code unit. Up to 83 always fit a one-byte prefix.
		if (value.Length <= 83)
		{
			var field = buffer.StartValue(MySqlDbType.VarChar, 1 + 3 * value.Length);
			var written = value.IsEmpty ? 0 : Encoding.UTF8.GetBytes(value, field[1..]);
			field[0] = (byte) written;
			buffer.FinishValue(1 + written);
		}
		else
		{
			var length = Encoding.UTF8.GetByteCount(value);
			var data = buffer.StartLengthEncodedValue(MySqlDbType.VarChar, length, out var encodedLength);
			// A span over mutable input may change between counting and encoding.
			if (Encoding.UTF8.GetBytes(value, data) != length)
				throw new InvalidOperationException("The text changed during UTF-8 encoding.");
			buffer.FinishValue(encodedLength);
		}
	}

	/// <summary>Writes pre-encoded UTF-8 text without transcoding.</summary>
	public void WriteUtf8(ReadOnlySpan<byte> value) => WriteBinary(MySqlDbType.VarChar, value);

	/// <summary>Writes a binary value.</summary>
	public void WriteBytes(ReadOnlySpan<byte> value) => WriteBinary(MySqlDbType.Blob, value);

	/// <summary>Sends the complete rows and returns the total number of affected rows.</summary>
	public long Send() => Insert.SendAsync(m_id, useAsync: false, default).GetAwaiter().GetResult();

	/// <summary>Sends the complete rows and returns the total number of affected rows.</summary>
	/// <remarks>
	/// Sending a complete batch consumes it even when the token is already cancelled.
	/// Earlier packets may have succeeded if a later packet fails or is cancelled.
	/// </remarks>
	public ValueTask<long> SendAsync(CancellationToken cancellationToken = default) =>
		Insert.SendAsync(m_id, useAsync: true, cancellationToken);

	/// <summary>Discards unsent data. Does not send or commit anything.</summary>
	public void Dispose() => m_insert?.Discard(m_id);

	private void WriteIndicator(byte indicator)
	{
		var buffer = Buffer;
		buffer.StartValue(MySqlDbType.Null, 0, indicator);
		buffer.FinishValue(0);
	}

	private void WriteBinary(MySqlDbType type, ReadOnlySpan<byte> value)
	{
		var buffer = Buffer;
		var data = buffer.StartLengthEncodedValue(type, value.Length, out var encodedLength);
		value.CopyTo(data);
		buffer.FinishValue(encodedLength);
	}

	private MariaDbBulkInsert Insert => m_insert ?? throw new InvalidOperationException("Use MariaDbBulkInsert.GetBatch to start a batch.");
	private BulkInsertBuffer Buffer => Insert.GetBuffer(m_id);

	private readonly MariaDbBulkInsert? m_insert;
	private readonly long m_id;
}
