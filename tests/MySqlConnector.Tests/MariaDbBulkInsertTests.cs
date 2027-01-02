#if !MYSQL_DATA
using MySqlConnector.Protocol;
using MySqlConnector.Protocol.Serialization;

namespace MySqlConnector.Tests;

public sealed class MariaDbBulkInsertTests : IDisposable
{
	public MariaDbBulkInsertTests()
	{
		m_server.Start();
		m_connection = new MySqlConnection(new MySqlConnectionStringBuilder
		{
			Server = "127.0.0.1",
			Port = (uint) m_server.Port,
			Pooling = false,
			AllowLoadLocalInfile = false,
		}.ConnectionString);
	}

	public void Dispose()
	{
		m_connection.Dispose();
		m_server.Stop();
	}

	[Fact]
	public async Task SendAsync_TwoRows_WritesBinaryParametersAndReusesStatement()
	{
		var token = TestContext.Current.CancellationToken;
		await m_connection.OpenAsync(token);
		await using var insert = new MariaDbBulkInsert(m_connection, "test`table");
		insert.AddColumn("id", MySqlDbType.Int32);
		insert.AddColumn("t`s", MySqlDbType.UInt64);
		insert.AddColumn("price", MySqlDbType.Double);
		insert.AddColumn("volume", MySqlDbType.Float);
		await insert.PrepareAsync(token);
		Assert.True(m_server.BulkNegotiated);
		Assert.Equal("INSERT INTO `test``table` (`id`,`t``s`,`price`,`volume`) VALUES (?,?,?,?)", m_server.PreparedSql);

		using var batch = insert.GetBatch(8);
		Assert.Throws<InvalidOperationException>(() => batch.WriteIgnore());
		batch.WriteInt32(-1);
		batch.WriteUInt64(0x8877665544332211);
		batch.WriteDouble(1.5);
		batch.WriteFloat(-2);
		batch.WriteInt32(2);
		batch.WriteNull();
		batch.WriteDefault();
		batch.WriteFloat(0);
		Assert.Equal(2, batch.RowCount);
		Assert.Equal(513, await batch.SendAsync(token));
		Assert.Equal(new byte[]
		{
			0xFA, 0x78, 0x56, 0x34, 0x12, 0x80, 0, 3, 0, 8, 0x80, 5, 0, 4, 0,
			0, 0xFF, 0xFF, 0xFF, 0xFF, 0, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88,
			0, 0, 0, 0, 0, 0, 0, 0xF8, 0x3F, 0, 0, 0, 0, 0xC0,
			0, 2, 0, 0, 0, 1, 2, 0, 0, 0, 0, 0,
		}, Assert.Single(m_server.BulkPackets));

		using var next = insert.GetBatch(1);
		Assert.Throws<InvalidOperationException>(() => batch.WriteInt32(1));
		next.WriteNull();
		next.WriteNull();
		next.WriteNull();
		next.WriteNull();
		Assert.Equal(513, next.Send());
		Assert.Single(m_server.ReceivedCommands, x => x == "StatementPrepare");
		Assert.Equal(19, m_server.BulkPackets.Last().Length);
	}

	[Fact]
	public void Send_VariableLengthValues_WritesIndicatorsAndLengthPrefixes()
	{
		m_connection.Open();
		using var insert = new MariaDbBulkInsert(m_connection, "test");
		insert.AddColumn("s", MySqlDbType.VarChar);
		insert.AddColumn("b", MySqlDbType.VarBinary);
		insert.AddColumn("d", MySqlDbType.Decimal);
		insert.Prepare();
		using var batch = insert.GetBatch(2);
		batch.WriteString("é");
		batch.WriteBytes(new byte[251]);
		batch.WriteDecimal(-1.25m);
		batch.WriteUtf8("ok"u8);
		batch.WriteBytes([]);
		batch.WriteNull();
		batch.Send();
		var packet = Assert.Single(m_server.BulkPackets);
		Assert.Equal(new byte[] { 0xFD, 0, 0xFC, 0, 0xF6, 0, 0, 2, 0xC3, 0xA9, 0, 0xFC, 251, 0 }, packet.AsSpan(7, 14).ToArray());
		Assert.Equal(new byte[] { 0, 5, 45, 49, 46, 50, 53, 0, 2, 111, 107, 0, 0, 1 }, packet.AsSpan(21 + 251).ToArray());
	}

	[Theory]
	[InlineData(19, 1000)]
	[InlineData(1000, 19)]
	public void Send_PacketLimit_SplitsOnlyBetweenRowsAndSumsResponses(int clientLimit, int serverLimit)
	{
		m_server.BulkMaxAllowedPacket = serverLimit;
		m_connection.Open();
		using var insert = new MariaDbBulkInsert(m_connection, "test") { BufferSize = clientLimit };
		insert.AddColumn("id", MySqlDbType.Int32);
		insert.Prepare();
		using var batch = insert.GetBatch(5);
		for (var i = 1; i <= 5; i++)
			batch.WriteInt32(i);
		Assert.Equal(3 * 513, batch.Send());
		var packets = m_server.BulkPackets.ToArray();
		Assert.Equal(3, packets.Length);
		for (var i = 0; i < packets.Length; i++)
		{
			Assert.Equal(new byte[] { 0xFA, 0x78, 0x56, 0x34, 0x12, 0x80, 0, 3, 0 }, packets[i].AsSpan(0, 9).ToArray());
			Assert.Equal(i == 2 ? 14 : 19, packets[i].Length);
			Assert.Equal(2 * i + 1, packets[i][10]);
			if (i != 2)
				Assert.Equal(2 * i + 2, packets[i][15]);
		}
	}

	[Fact]
	public async Task Prepare_PacketLimitIsCachedPerSessionUntilReset()
	{
		var token = TestContext.Current.CancellationToken;
		m_server.BulkMaxAllowedPacket = 19;
		await m_connection.OpenAsync(token);
		WriteTwoRows("first", 14);
		WriteTwoRows("second", 100);
		Assert.Single(m_server.ReceivedCommands, x => x == "Query SELECT @@max_allowed_packet");
		Assert.Equal(3, m_server.BulkPackets.Count);
		m_server.BulkMaxAllowedPacket = 14;
		await m_connection.ResetConnectionAsync(token);
		m_server.ClearReceivedCommands();
		WriteTwoRows("third", 100);
		Assert.Single(m_server.ReceivedCommands, x => x == "Query SELECT @@max_allowed_packet");
		Assert.Equal(5, m_server.BulkPackets.Count);

		void WriteTwoRows(string table, int limit)
		{
			using var insert = new MariaDbBulkInsert(m_connection, table) { BufferSize = limit };
			insert.AddColumn("id", MySqlDbType.Int32);
			insert.Prepare();
			using var batch = insert.GetBatch(2);
			batch.WriteInt32(1);
			batch.WriteInt32(2);
			batch.Send();
		}
	}

	[Fact]
	public void Send_VariableLengthSplit_KeepsCompleteRowsAfterOversize()
	{
		m_connection.Open();
		using var insert = new MariaDbBulkInsert(m_connection, "test") { BufferSize = 17 };
		insert.AddColumn("s", MySqlDbType.VarChar);
		insert.Prepare();
		using var batch = insert.GetBatch(4);
		batch.WriteString("a");
		batch.WriteNull();
		batch.WriteString("ééé");
		Assert.Throws<InvalidOperationException>(() => batch.WriteString("0123456789"));
		Assert.Equal(3, batch.RowCount);
		Assert.Empty(m_server.BulkPackets);
		batch.WriteString("");
		batch.Send();
		var packets = m_server.BulkPackets.ToArray();
		Assert.Equal(3, packets.Length);
		Assert.Equal(new byte[] { 0, 1, 97, 1 }, packets[0].AsSpan(9).ToArray());
		Assert.Equal(new byte[] { 0, 6, 0xC3, 0xA9, 0xC3, 0xA9, 0xC3, 0xA9 }, packets[1].AsSpan(9).ToArray());
		Assert.Equal(new byte[] { 0, 0 }, packets[2].AsSpan(9).ToArray());
	}

	[Fact]
	public void Send_OversizedLastColumn_DiscardsOnlyThePartialRow()
	{
		m_connection.Open();
		using var insert = new MariaDbBulkInsert(m_connection, "test") { BufferSize = 19 };
		insert.AddColumn("s", MySqlDbType.VarChar);
		insert.AddColumn("id", MySqlDbType.Int32);
		insert.Prepare();
		using var batch = insert.GetBatch(2);
		batch.WriteString("a");
		batch.WriteInt32(1);
		batch.WriteString("bb");
		var error = Assert.Throws<InvalidOperationException>(() => batch.WriteInt32(2));
		Assert.Contains("packet limit", error.Message);
		Assert.Equal(1, batch.RowCount);
		Assert.Equal(513, batch.Send());
		Assert.Equal(new byte[] { 0, 1, 97, 0, 1, 0, 0, 0 }, Assert.Single(m_server.BulkPackets).AsSpan(11).ToArray());
	}

	[Fact]
	public void BatchLimit_IncludesHeaderIndicatorsAndPrefixesAndPreservesEarlierPackets()
	{
		// 15 bytes of header, then two 8-byte rows. The packet limit allows 10 bytes per row.
		using var buffer = new BulkCommandBuffer(1, [MySqlDbType.Int32, MySqlDbType.Blob], 21, DateTimeKind.Unspecified, maxBatchBytes: 31);
		buffer.Reset(int.MaxValue);
		WriteRow(1);
		WriteId(2);
		var error = Assert.Throws<InvalidOperationException>(() => { buffer.StartLengthEncodedValue(MySqlDbType.Blob, 2, out _); });
		Assert.Contains("batch limit of 31 bytes", error.Message);
		Assert.Equal(1, buffer.RowCount);
		WriteId(2);
		var oversized = Assert.Throws<InvalidOperationException>(() => { buffer.StartLengthEncodedValue(MySqlDbType.Blob, int.MaxValue, out _); });
		Assert.Contains("packet limit", oversized.Message);
		WriteRow(3);
		WriteId(4);
		Assert.Throws<InvalidOperationException>(() => buffer.WriteIndicator(BulkIndicator.Null));
		Assert.Equal(2, buffer.RowCount);
		buffer.Complete();
		Assert.Equal(2, buffer.PacketCount);
		Assert.Equal(new byte[] { 0, 1, 0, 0, 0, 0, 1, 42 }, buffer.GetPacket(0).Span[15..].ToArray());
		Assert.Equal(new byte[] { 0, 3, 0, 0, 0, 0, 1, 42 }, buffer.GetPacket(1).Span[15..].ToArray());

		void WriteId(int id)
		{
			System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(buffer.StartValue(MySqlDbType.Int32, 4), id);
			buffer.FinishValue(4);
		}

		void WriteRow(int id)
		{
			WriteId(id);
			buffer.StartLengthEncodedValue(MySqlDbType.Blob, 1, out var length)[0] = 42;
			buffer.FinishValue(length);
		}
	}

	[Fact]
	public void WriteString_BufferGrowth_UsesUtf8ByteLengthAndPreservesTheNextValue()
	{
		m_connection.Open();
		using var insert = new MariaDbBulkInsert(m_connection, "test");
		insert.AddColumn("s", MySqlDbType.VarChar);
		insert.Prepare();
		using var batch = insert.GetBatch(2);
		var text = new string('x', 244) + "温度🌡";
		batch.WriteString(text.AsSpan());
		batch.WriteString("z");
		batch.Send();
		var packet = Assert.Single(m_server.BulkPackets);
		Assert.Equal(new byte[] { 0, 0xFC, 254, 0 }, packet.AsSpan(9, 4).ToArray());
		Assert.Equal(System.Text.Encoding.UTF8.GetBytes(text), packet.AsSpan(13, 254).ToArray());
		Assert.Equal(new byte[] { 0, 1, 122 }, packet.AsSpan(267).ToArray());
	}

	[Fact]
	public void WriteString_PrefixChangesAtUtf8ByteBoundaries()
	{
		m_connection.Open();
		using var insert = new MariaDbBulkInsert(m_connection, "test");
		insert.AddColumn("s", MySqlDbType.VarChar);
		insert.Prepare();
		using var batch = insert.GetBatch(4);
		var shortText = new string('温', 83);
		batch.WriteString(shortText);
		batch.WriteString(shortText + "a");
		batch.WriteString(shortText + "é");
		batch.WriteString(new string('x', 65536));
		batch.Send();
		var packet = Assert.Single(m_server.BulkPackets);
		Assert.Equal(new byte[] { 0, 249 }, packet.AsSpan(9, 2).ToArray());
		Assert.Equal(System.Text.Encoding.UTF8.GetBytes(shortText), packet.AsSpan(11, 249).ToArray());
		Assert.Equal(new byte[] { 0, 250 }, packet.AsSpan(260, 2).ToArray());
		Assert.Equal(new byte[] { 0, 0xFC, 251, 0 }, packet.AsSpan(512, 4).ToArray());
		Assert.Equal(new byte[] { 0, 0xFD, 0, 0, 1 }, packet.AsSpan(767, 5).ToArray());
		Assert.Equal(772 + 65536, packet.Length);
	}

	[Fact]
	public void Send_CompactTemporalValuesAndMaxDecimal_UseActualEncodedSize()
	{
		m_connection.Open();
		using var insert = new MariaDbBulkInsert(m_connection, "test") { BufferSize = 53 };
		insert.AddColumn("date", MySqlDbType.DateTime);
		insert.AddColumn("time", MySqlDbType.Time);
		insert.AddColumn("amount", MySqlDbType.Decimal);
		insert.Prepare();
		using var batch = insert.GetBatch(1);
		batch.WriteDateTime(new DateTime(2026, 1, 2));
		batch.WriteTime(TimeSpan.Zero);
		batch.WriteDecimal(decimal.MinValue);
		batch.Send();
		var packet = Assert.Single(m_server.BulkPackets);
		Assert.Equal(53, packet.Length);
		Assert.Equal(new byte[] { 0, 4, 0xEA, 7, 1, 2, 0, 0, 0, 30 }, packet.AsSpan(13, 10).ToArray());
		Assert.Equal("-79228162514264337593543950335"u8.ToArray(), packet.AsSpan(23).ToArray());
	}

	[Fact]
	public void Send_TemporalValues_MatchPreparedParameterEncoding()
	{
		m_connection.Open();
		using var insert = new MariaDbBulkInsert(m_connection, "test");
		insert.AddColumn("date", MySqlDbType.DateTime);
		insert.AddColumn("time", MySqlDbType.Time);
		insert.Prepare();
		using var batch = insert.GetBatch(3);
		var expected = new ByteBufferWriter();
		foreach (var elapsed in new[] { TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.FromTicks(-12345670) })
		{
			var date = new DateTime(2026, 12, 21) + elapsed;
			batch.WriteDateTime(date);
			batch.WriteTime(elapsed);
			expected.Write((byte) 0);
			new MySqlParameter { Value = date }.AppendBinary(expected, StatementPreparerOptions.None);
			expected.Write((byte) 0);
			new MySqlParameter { Value = elapsed }.AppendBinary(expected, StatementPreparerOptions.None);
		}
		using var payload = expected.ToPayloadData();
		batch.Send();
		Assert.Equal(payload.Span.ToArray(), Assert.Single(m_server.BulkPackets).AsSpan(11).ToArray());
	}

	[Fact]
	public void Send_EarlyWarning_ReadsWarningsBeforeNextPacket()
	{
		m_server.WarnBulkPacket = 1;
		m_connection.Open();
		m_connection.InfoMessage += (_, _) => Assert.Single(m_server.BulkPackets);
		using var insert = new MariaDbBulkInsert(m_connection, "test") { BufferSize = 14 };
		insert.AddColumn("id", MySqlDbType.Int32);
		insert.Prepare();
		m_server.ClearReceivedCommands();
		using var batch = insert.GetBatch(2);
		batch.WriteInt32(1);
		batch.WriteInt32(2);
		Assert.Equal(514, batch.Send());
		Assert.Equal(new[] { "StatementBulkExecute", "Query SHOW WARNINGS;", "StatementBulkExecute" }, m_server.ReceivedCommands);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task SendAsync_InFlightCancellation_ProtectsTheBufferAndRecovers(bool disposeDuringSend)
	{
		var token = TestContext.Current.CancellationToken;
		m_server.WaitForBulkCancellation = new(TaskCreationOptions.RunContinuationsAsynchronously);
		await m_connection.OpenAsync(token);
		using var insert = new MariaDbBulkInsert(m_connection, "test") { BufferSize = 14 };
		insert.AddColumn("id", MySqlDbType.Int32);
		await insert.PrepareAsync(token);
		using var batch = insert.GetBatch(2);
		batch.WriteInt32(1);
		batch.WriteInt32(2);
		using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
		var pending = batch.SendAsync(cancellation.Token).AsTask();
		Assert.Same(m_server.WaitForBulkCancellation.Task, await Task.WhenAny(m_server.WaitForBulkCancellation.Task, Task.Delay(5000, token)));
		Assert.Throws<InvalidOperationException>(() => batch.WriteInt32(3));
		Assert.Throws<InvalidOperationException>(() => insert.GetBatch(1));
		if (disposeDuringSend)
		{
			await insert.DisposeAsync();
			insert.Dispose();
			Assert.Throws<ObjectDisposedException>(() => insert.GetBatch(1));
		}
		cancellation.Cancel();
		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
		Assert.Single(m_server.BulkPackets);
		if (disposeDuringSend)
		{
			Assert.Throws<ObjectDisposedException>(() => insert.GetBatch(1));
			Assert.True(await m_connection.PingAsync(token));
			return;
		}
		using var next = insert.GetBatch(1);
		next.WriteInt32(3);
		Assert.Equal(513, await next.SendAsync(token));
	}

	[Fact]
	public void Send_ServerError_StopsWithoutReplayingPackets()
	{
		m_server.FailBulkPacket = 2;
		m_connection.Open();
		using var insert = new MariaDbBulkInsert(m_connection, "test") { BufferSize = 14 };
		insert.AddColumn("id", MySqlDbType.Int32);
		insert.Prepare();
		using var batch = insert.GetBatch(3);
		batch.WriteInt32(1);
		batch.WriteInt32(2);
		batch.WriteInt32(3);
		Assert.Equal(MySqlErrorCode.DuplicateKeyEntry, Assert.Throws<MySqlException>(() => batch.Send()).ErrorCode);
		Assert.Throws<InvalidOperationException>(() => batch.Send());
		Assert.Equal(2, m_server.BulkPackets.Count);
		Assert.True(m_connection.Ping());
	}

	[Fact]
	public void Send_AllIntegerWidthsAndDates_EncodesLittleEndianValues()
	{
		m_connection.Open();
		using var insert = new MariaDbBulkInsert(m_connection, "test");
		insert.AddColumn("flag", MySqlDbType.Bool);
		insert.AddColumn("a", MySqlDbType.Byte);
		insert.AddColumn("b", MySqlDbType.UByte);
		insert.AddColumn("c", MySqlDbType.Int16);
		insert.AddColumn("d", MySqlDbType.UInt16);
		insert.AddColumn("e", MySqlDbType.UInt32);
		insert.AddColumn("f", MySqlDbType.Int64);
		insert.AddColumn("g", MySqlDbType.DateTime);
		insert.AddColumn("h", MySqlDbType.Time);
		insert.Prepare();
		using var batch = insert.GetBatch(1);
		batch.WriteBoolean(true);
		batch.WriteSByte(-1);
		batch.WriteByte(0xFE);
		batch.WriteInt16(-2);
		batch.WriteUInt16(0xABCD);
		batch.WriteUInt32(0xFFFFFFFF);
		batch.WriteInt64(long.MinValue);
		batch.WriteDateTime(new DateTime(2026, 12, 21, 12, 15, 30).AddTicks(10));
		batch.WriteTime(-TimeSpan.FromSeconds(1));
		batch.Send();
		Assert.Equal(new byte[]
		{
			1, 0, 1, 0, 1, 0x80, 2, 0, 2, 0x80, 3, 0x80, 8, 0, 12, 0, 11, 0,
			0, 1, 0, 0xFF, 0, 0xFE, 0, 0xFE, 0xFF, 0, 0xCD, 0xAB, 0, 0xFF, 0xFF, 0xFF, 0xFF,
			0, 0, 0, 0, 0, 0, 0, 0, 0x80, 0, 11, 0xEA, 7, 12, 21, 12, 15, 30, 1, 0, 0, 0,
			0, 8, 1, 0, 0, 0, 0, 0, 0, 1,
		}, Assert.Single(m_server.BulkPackets).AsSpan(7).ToArray());
	}

	[Fact]
	public void Send_FiniteTimeout_DoesNotShortenNextCommandWithInfiniteTimeout()
	{
		m_connection.ConnectionString = new MySqlConnectionStringBuilder(m_connection.ConnectionString)
		{
			CancellationTimeout = -1,
		}.ConnectionString;
		m_connection.Open();
		using var command = new MySqlCommand("SELECT 1", m_connection) { CommandTimeout = 0 };
		Assert.Equal(1, command.ExecuteScalar());

		using var insert = new MariaDbBulkInsert(m_connection, "test") { CommandTimeout = 1 };
		insert.AddColumn("id", MySqlDbType.Int32);
		insert.Prepare();
		using var batch = insert.GetBatch(1);
		batch.WriteInt32(1);
		batch.Send();

		// The fake server waits longer than the previous command's one-second read timeout.
		m_server.AddDelayedQuery("SELECT 2", 2, TimeSpan.FromMilliseconds(1250));
		command.CommandText = "SELECT 2";
		Assert.Equal(2, command.ExecuteScalar());
	}

	[Fact]
	public void Send_TransactionEnded_RejectsBeforeSending()
	{
		m_connection.Open();
		using var transaction = m_connection.BeginTransaction();
		using var insert = new MariaDbBulkInsert(m_connection, "test", transaction);
		insert.AddColumn("id", MySqlDbType.Int32);
		insert.Prepare();
		using var batch = insert.GetBatch(1);
		batch.WriteInt32(1);
		transaction.Rollback();
		Assert.Throws<InvalidOperationException>(() => batch.Send());
		Assert.Empty(m_server.BulkPackets);
	}

	[Fact]
	public void Prepare_UnsupportedServer_RejectsWithoutFallback()
	{
		m_server.BulkMaxAllowedPacket = null;
		m_connection.Open();
		using var insert = new MariaDbBulkInsert(m_connection, "test");
		insert.AddColumn("id", MySqlDbType.Int32);
		Assert.Throws<NotSupportedException>(insert.Prepare);
		Assert.DoesNotContain("StatementPrepare", m_server.ReceivedCommands);
	}

	[Fact]
	public void GetBatch_InvalidWrites_DoNotSendPartialRows()
	{
		m_connection.Open();
		using var insert = new MariaDbBulkInsert(m_connection, "test") { BufferSize = 20 };
		Assert.Throws<InvalidOperationException>(insert.Prepare);
		insert.AddColumn("a", MySqlDbType.Int32);
		Assert.Throws<ArgumentException>(() => insert.AddColumn("A", MySqlDbType.Int32));
		insert.AddColumn("b", MySqlDbType.Text);
		insert.Prepare();
		Assert.Throws<InvalidOperationException>(() => insert.AddColumn("c", MySqlDbType.Double));
		using (var batch = insert.GetBatch(1))
		{
			Assert.Throws<InvalidOperationException>(() => insert.GetBatch(1));
			Assert.Throws<InvalidOperationException>(() => batch.WriteFloat(1));
			batch.WriteInt32(1);
			Assert.Throws<InvalidOperationException>(() => batch.Send());
			Assert.Throws<InvalidOperationException>(() => batch.WriteString("abc"));
			Assert.Equal(0, batch.RowCount);
			Assert.Equal(0, batch.Send());
		}
		using (var full = insert.GetBatch(1))
		{
			full.WriteInt32(1);
			full.WriteNull();
			Assert.Throws<InvalidOperationException>(() => full.WriteInt32(2));
		}
		using var empty = insert.GetBatch(1);
		Assert.Equal(0, empty.Send());
		Assert.Empty(m_server.BulkPackets);
	}

	[Fact]
	public async Task SendAsync_CancellationAndSessionReset_LeaveNoStaleStatement()
	{
		var token = TestContext.Current.CancellationToken;
		await m_connection.OpenAsync(token);
		using var insert = new MariaDbBulkInsert(m_connection, "test");
		insert.AddColumn("id", MySqlDbType.Int32);
		await insert.PrepareAsync(token);
		using var batch = insert.GetBatch(1);
		batch.WriteInt32(1);
		await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await batch.SendAsync(new CancellationToken(true)));
		Assert.Throws<InvalidOperationException>(() => batch.Send());
		Assert.Empty(m_server.BulkPackets);
		using var next = insert.GetBatch(1);
		next.WriteInt32(2);
		await m_connection.ResetConnectionAsync(token);
		await Assert.ThrowsAsync<InvalidOperationException>(async () => await next.SendAsync(token));
		Assert.Empty(m_server.BulkPackets);
		Assert.True(await m_connection.PingAsync(token));
	}

#if NET8_0_OR_GREATER
	[Fact]
	public void GetBatch_WarmMixedWriter_AllocatesNoManagedMemory()
	{
		m_connection.Open();
		using var insert = new MariaDbBulkInsert(m_connection, "test") { BufferSize = 512 };
		insert.AddColumn("short_text", MySqlDbType.VarChar);
		insert.AddColumn("long_text", MySqlDbType.VarChar);
		insert.AddColumn("amount", MySqlDbType.Decimal);
		insert.AddColumn("date", MySqlDbType.DateTime);
		insert.AddColumn("time", MySqlDbType.Time);
		insert.Prepare();
		var text = new string('温', 100);
		WriteRows();
		var before = GC.GetAllocatedBytesForCurrentThread();
		WriteRows();
		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
		Assert.Equal(0, allocated);

		void WriteRows()
		{
			using var batch = insert.GetBatch(128);
			for (var i = 0; i < 128; i++)
			{
				batch.WriteString("温度🌡");
				batch.WriteString(text);
				batch.WriteDecimal(-1.25m);
				batch.WriteDateTime(new DateTime(2026, 12, 21).AddTicks(i * 10));
				batch.WriteTime(TimeSpan.FromTicks(-i * 10));
			}
		}
	}

	[Fact]
	public void Send_WarmNumericBatch_AllocatesNoManagedMemoryOnCallerThread()
	{
		m_connection.Open();
		using var insert = new MariaDbBulkInsert(m_connection, "test");
		insert.AddColumn("id", MySqlDbType.Int32);
		insert.AddColumn("price", MySqlDbType.Double);
		insert.Prepare();
		WriteAndSend();
		WriteAndSend();
		var before = GC.GetAllocatedBytesForCurrentThread();
		var result = WriteAndSend();
		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
		Assert.Equal(513, result);
		Assert.Equal(0, allocated);

		long WriteAndSend()
		{
			using var batch = insert.GetBatch(4096);
			for (var i = 0; i < 4096; i++)
			{
				batch.WriteInt32(i);
				batch.WriteDouble(i + 0.5);
			}
			return batch.Send();
		}
	}

	[Fact]
	public void GetBatch_WarmNumericWriter_AllocatesNoManagedMemory()
	{
		m_connection.Open();
		using var insert = new MariaDbBulkInsert(m_connection, "test");
		insert.AddColumn("id", MySqlDbType.Int32);
		insert.AddColumn("price", MySqlDbType.Double);
		insert.Prepare();
		WriteRows();
		var before = GC.GetAllocatedBytesForCurrentThread();
		WriteRows();
		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
		Assert.Equal(0, allocated);

		void WriteRows()
		{
			using var batch = insert.GetBatch(4096);
			for (var i = 0; i < 4096; i++)
			{
				batch.WriteInt32(i);
				batch.WriteDouble(i + 0.5);
			}
		}
	}
#endif

	private readonly Fakes.FakeMariaDbBulkServer m_server = new() { BulkMaxAllowedPacket = 4 * 1024 * 1024 };
	private readonly MySqlConnection m_connection;
}
#endif
