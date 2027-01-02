using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using MySqlConnector.Protocol;

namespace MySqlConnector.Core;

/// <summary>Reusable storage for the rows of one batch. Only completed rows can cross a packet boundary.</summary>
internal sealed class BulkCommandBuffer : IDisposable
{
	// The unfinished row can contain at most 65,535 small fields of at most 251 bytes
	// each before we check its size. Keep that headroom below the 1 GiB pool bucket.
	private const int MaxBatchBytes = 1_000_000_000;
	private const int MaxInitialBytes = 16 * 1024 * 1024;
	private const MySqlDbType FullBatch = (MySqlDbType) int.MinValue;

	public BulkCommandBuffer(int statementId, MySqlDbType[] types, int maxPayload, DateTimeKind dateTimeKind, int keyCount = 0, int maxBatchBytes = MaxBatchBytes)
	{
		// Four framing bytes, command, statement ID, SEND_TYPES_TO_SERVER, and one type/flags pair per column.
		m_header = new byte[11 + types.Length * 2];
		m_header[4] = (byte) CommandKind.StatementBulkExecute;
		BinaryPrimitives.WriteInt32LittleEndian(m_header.AsSpan(5), statementId);
		BinaryPrimitives.WriteUInt16LittleEndian(m_header.AsSpan(9), 0x80);
		for (var i = 0; i < types.Length; i++)
		{
			BinaryPrimitives.WriteUInt16LittleEndian(m_header.AsSpan(11 + i * 2), TypeMapper.ConvertToColumnTypeAndFlags(types[i], MySqlGuidFormat.Default));
			m_rowSizeHint += 1 + (types[i] switch
			{
				MySqlDbType.Int16 or MySqlDbType.UInt16 => 2,
				MySqlDbType.Int32 or MySqlDbType.UInt32 or MySqlDbType.Float => 4,
				MySqlDbType.Int64 or MySqlDbType.UInt64 or MySqlDbType.Double => 8,
				MySqlDbType.DateTime => 12,
				MySqlDbType.Time => 13,
				_ => 1,
			});
		}

		m_maxRowBytes = maxPayload - (m_header.Length - 4);
		if (m_maxRowBytes < types.Length)
			throw new ArgumentException("The packet limit is too small for the column types and indicators.", nameof(maxPayload));
		if (maxBatchBytes < m_header.Length + types.Length || maxBatchBytes > MaxBatchBytes)
			throw new ArgumentOutOfRangeException(nameof(maxBatchBytes));
		m_maxBatchBytes = maxBatchBytes;

		// A full batch parks m_column on the extra last entry, which no value type equals, so that one
		// comparison per value checks both the column type and the capacity. Reset opens the first batch.
		m_types = new MySqlDbType[types.Length + 1];
		types.AsSpan().CopyTo(m_types);
		m_types[types.Length] = FullBatch;
		m_columnCount = types.Length;
		m_column = m_columnCount;
		m_valueCount = types.Length - keyCount;
		DateTimeKind = dateTimeKind;
	}

	public DateTimeKind DateTimeKind { get; }

	/// <summary>The writer that sends this buffer, or <c>null</c> for a buffer that is used on its own.</summary>
	public BulkWriter? Writer { get; set; }

	/// <summary>The ID of the batch that may write to this buffer, or zero when there is none.</summary>
	public long ActiveBatch { get; set; }
	public int RowCount { get; private set; }
	public int PacketCount => m_packetEnds.Count;

	public static MySqlDbType NormalizeType(MySqlDbType type) => type switch
	{
		MySqlDbType.Bool or MySqlDbType.Byte or MySqlDbType.UByte or MySqlDbType.Int16 or MySqlDbType.UInt16 or
		MySqlDbType.Int32 or MySqlDbType.UInt32 or MySqlDbType.Int64 or MySqlDbType.UInt64 or MySqlDbType.Float or
		MySqlDbType.Double or MySqlDbType.DateTime or MySqlDbType.Time => type,
		MySqlDbType.Decimal or MySqlDbType.NewDecimal => MySqlDbType.NewDecimal,
		MySqlDbType.String or MySqlDbType.VarString or MySqlDbType.VarChar or MySqlDbType.Text or
		MySqlDbType.TinyText or MySqlDbType.MediumText or MySqlDbType.LongText => MySqlDbType.VarChar,
		MySqlDbType.Binary or MySqlDbType.VarBinary or MySqlDbType.Blob or MySqlDbType.TinyBlob or
		MySqlDbType.MediumBlob or MySqlDbType.LongBlob => MySqlDbType.Blob,
		_ => throw new NotSupportedException($"Bulk operations do not support the parameter type {type}."),
	};

	public void Reset(int capacity)
	{
		// Capacity is an upper bound. Reserve across packet boundaries without renting
		// a huge array just because the caller supplied a large row count.
		m_position = 0;
		var initialBytes = (int) Math.Min(Math.Min(m_maxBatchBytes, MaxInitialBytes), m_header.Length + (long) capacity * m_rowSizeHint);
		if (initialBytes > m_buffer.Length)
			Grow(initialBytes);
		m_header.AsSpan().CopyTo(m_buffer);
		m_packetEnds.Clear();
		m_rowStart = m_packetStart = m_position = m_header.Length;
		m_rowLimit = Math.Min(m_rowStart + m_maxRowBytes, m_maxBatchBytes);
		m_capacity = capacity;
		RowCount = 0;
		m_column = capacity == 0 ? m_columnCount : 0;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void VerifyColumn(MySqlDbType type)
	{
		if (type != m_types[m_column])
			ThrowWrongColumn(type);
	}

	private static void ThrowBatchFull() => throw new InvalidOperationException("The batch is full.");

	private void ThrowWrongColumn(MySqlDbType type)
	{
		if (m_column == m_columnCount)
			ThrowBatchFull();
		throw new InvalidOperationException($"Column {m_column} expects {m_types[m_column]}, received {type}.");
	}

	public void WriteIndicator(BulkIndicator indicator)
	{
		if (m_column == m_columnCount)
			ThrowBatchFull();
		if (m_column >= m_valueCount)
			throw new InvalidOperationException("An update key requires a non-null value.");
		if (indicator == BulkIndicator.Ignore && m_valueCount == m_columnCount)
			throw new InvalidOperationException("WriteIgnore is only valid for update columns.");
		Reserve(0, indicator);
		FinishValue(0);
	}

	// Reserve the indicator and value together. The returned span is valid until FinishValue.
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Span<byte> StartValue(MySqlDbType type, int maxLength)
	{
		VerifyColumn(type);
		return Reserve(maxLength, BulkIndicator.None);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private Span<byte> Reserve(int maxLength, BulkIndicator indicator)
	{
		var position = m_position;
		if (maxLength >= m_buffer.Length - position)
			Grow(position + 1 + maxLength);
		var field = m_buffer.AsSpan(position, 1 + maxLength);
		field[0] = (byte) indicator;
		return field[1..];
	}

	public Span<byte> StartLengthEncodedValue(MySqlDbType type, int length, out int encodedLength)
	{
		VerifyColumn(type);
		// The packet limit is below 2^24, so no valid payload needs a nine-byte prefix.
		var prefix = GetLengthPrefixSize(length);
		if (length > m_rowLimit - m_position - 1 - prefix)
			ThrowOversizedRow((long) length + 1 + prefix);
		encodedLength = prefix + length;
		var value = Reserve(encodedLength, BulkIndicator.None);
		WriteLengthPrefix(value, prefix, length);
		return value[prefix..];
	}

	// Reserves the indicator and maxLength bytes for a value whose length is not known yet, when the row limit
	// and the rented buffer already have room for them. The caller writes the length prefix and the value, then
	// calls FinishValue. On false nothing is reserved and the caller has to measure the value first.
	public bool TryStartValue(MySqlDbType type, long maxLength, out Span<byte> value)
	{
		VerifyColumn(type);
		if (maxLength >= Math.Min(m_rowLimit, m_buffer.Length) - m_position)
		{
			value = default;
			return false;
		}

		value = Reserve((int) maxLength, BulkIndicator.None);
		return true;
	}

	public static int GetLengthPrefixSize(int length) => length < 251 ? 1 : length < 65536 ? 3 : 4;

	public static void WriteLengthPrefix(Span<byte> value, int prefix, int length)
	{
		if (prefix == 1)
			value[0] = (byte) length;
		else if (prefix == 3)
		{
			value[0] = 0xFC;
			BinaryPrimitives.WriteUInt16LittleEndian(value[1..], (ushort) length);
		}
		else
			BinaryPrimitives.WriteUInt32LittleEndian(value, ((uint) length << 8) | 0xFD);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void FinishValue(int length)
	{
		m_position += 1 + length;
		if (++m_column == m_columnCount)
			FinishRow();
	}

	private void FinishRow()
	{
		var end = m_position;
		if (end > m_rowLimit)
			ThrowOversizedRow();
		if (end - m_packetStart > m_maxRowBytes)
		{
			m_packetEnds.Add(m_rowStart);
			m_packetStart = m_rowStart;
		}

		m_rowStart = end;
		m_rowLimit = Math.Min(end + m_maxRowBytes, m_maxBatchBytes);
		m_column = ++RowCount == m_capacity ? m_columnCount : 0;
	}

	public void Complete()
	{
		if (m_column != 0 && m_column != m_columnCount)
			throw new InvalidOperationException("Cannot send a batch with an incomplete row.");
		if (RowCount > 0)
			m_packetEnds.Add(m_position);
	}

	// Fetch sequentially, only after the previous send completes. The next header reuses the tail
	// of the previous packet, so splitting a batch never moves a row.
	public ReadOnlyMemory<byte> GetPacket(int index)
	{
		var start = index == 0 ? 0 : m_packetEnds[index - 1] - m_header.Length;
		var packet = m_buffer.AsMemory(start, m_packetEnds[index] - start);
		if (index != 0)
			m_header.AsSpan().CopyTo(packet.Span);
		// The payload is shorter than 0xFFFFFF bytes, so byte 3 (sequence number) is always zero.
		BinaryPrimitives.WriteInt32LittleEndian(packet.Span, packet.Length - 4);
		return packet;
	}

	public void Dispose()
	{
		if (m_buffer.Length != 0)
			ArrayPool<byte>.Shared.Return(m_buffer);
		m_buffer = [];
	}

	private void Grow(int required)
	{
		var next = ArrayPool<byte>.Shared.Rent(Math.Max(required, Math.Min(m_buffer.Length, 1 << 29) * 2));
		if (m_buffer.Length != 0)
		{
			m_buffer.AsSpan(0, m_position).CopyTo(next);
			ArrayPool<byte>.Shared.Return(m_buffer);
		}
		m_buffer = next;
	}

	private void ThrowOversizedRow(long additionalBytes = 0)
	{
		var written = m_position - m_rowStart;
		m_position = m_rowStart;
		m_column = 0;
		if (additionalBytes > m_maxRowBytes - written)
			throw new InvalidOperationException($"Row {RowCount} exceeds the packet limit. The row was discarded. Completed rows are still available.");
		throw new InvalidOperationException($"Row {RowCount} exceeds the batch limit of {m_maxBatchBytes} bytes. Send the completed rows and retry this row in a new batch.");
	}

	private byte[] m_buffer = [];
	private int m_position;
	private readonly MySqlDbType[] m_types;
	private readonly int m_columnCount;
	private readonly int m_valueCount;
	private readonly byte[] m_header;
	private readonly int m_maxRowBytes;
	private readonly int m_maxBatchBytes;
	private readonly int m_rowSizeHint;
	private readonly List<int> m_packetEnds = [];
	private int m_capacity;
	private int m_column;
	private int m_rowStart;
	private int m_rowLimit;
	private int m_packetStart;
}
