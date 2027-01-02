#if !MYSQL_DATA
namespace MySqlConnector.Tests;

public sealed class MariaDbBulkUpdateTests : IDisposable
{
	public MariaDbBulkUpdateTests()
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
	public async Task SendAsync_CompositeKey_WritesValuesThenKeysAndReusesStatement()
	{
		var token = TestContext.Current.CancellationToken;
		await m_connection.OpenAsync(token);
		await using var update = new MariaDbBulkUpdate(m_connection, "test`table");
		update.AddKey("tenant", MySqlDbType.UInt16);
		update.AddColumn("a`b", MySqlDbType.Int32);
		update.AddColumn("label", MySqlDbType.VarChar);
		update.AddKey("key`id", MySqlDbType.UByte);
		update.RequireNotNull("a`b");
		await update.PrepareAsync(token);
		Assert.Equal("UPDATE `test``table` SET `a``b`=?,`label`=? WHERE `tenant`=? AND `key``id`=? AND `a``b` IS NOT NULL", m_server.PreparedSql);

		using var batch = update.GetBatch(3);
		batch.WriteIgnore();
		batch.WriteString("é");
		batch.WriteUInt16(0xABCD);
		batch.WriteByte(7);
		batch.WriteInt32(42);
		batch.WriteIgnore();
		batch.WriteUInt16(1);
		batch.WriteByte(8);
		batch.WriteDefault();
		batch.WriteNull();
		batch.WriteUInt16(2);
		batch.WriteByte(9);
		Assert.Equal(3, batch.RowCount);
		Assert.Equal(513, await batch.SendAsync(token));
		Assert.Equal(new byte[]
		{
			0xFA, 0x78, 0x56, 0x34, 0x12, 0x80, 0, 3, 0, 0xFD, 0, 2, 0x80, 1, 0x80,
			3, 0, 2, 0xC3, 0xA9, 0, 0xCD, 0xAB, 0, 7,
			0, 42, 0, 0, 0, 3, 0, 1, 0, 0, 8,
			2, 1, 0, 2, 0, 0, 9,
		}, Assert.Single(m_server.BulkPackets));

		using var next = update.GetBatch(1);
		Assert.Throws<InvalidOperationException>(() => batch.WriteIgnore());
		next.WriteNull();
		next.WriteIgnore();
		next.WriteUInt16(3);
		next.WriteByte(10);
		Assert.Equal(513, await next.SendAsync(token));
		Assert.Single(m_server.ReceivedCommands, x => x == "StatementPrepare");
	}

	[Fact]
	public void Prepare_RequiresDistinctColumnsAndKeys()
	{
		m_connection.Open();
		using var update = new MariaDbBulkUpdate(m_connection, "test");
		update.AddColumn("price", MySqlDbType.Double);
		Assert.Throws<InvalidOperationException>(update.Prepare);
		Assert.Throws<ArgumentException>(() => update.AddKey("PRICE", MySqlDbType.Double));
		Assert.Throws<ArgumentException>(() => update.AddKey("", MySqlDbType.Int32));

		using var keysOnly = new MariaDbBulkUpdate(m_connection, "test");
		keysOnly.AddKey("id", MySqlDbType.Int32);
		Assert.Throws<InvalidOperationException>(keysOnly.Prepare);
		Assert.Throws<ArgumentException>(() => keysOnly.AddColumn("Id", MySqlDbType.Int32));
		Assert.Throws<ArgumentException>(() => keysOnly.AddKey("ID", MySqlDbType.Int32));
		Assert.DoesNotContain("StatementPrepare", m_server.ReceivedCommands);

		update.AddKey("id", MySqlDbType.Int32);
		update.Prepare();
		Assert.Equal("UPDATE `test` SET `price`=? WHERE `id`=?", m_server.PreparedSql);
		Assert.Throws<InvalidOperationException>(() => update.AddKey("another", MySqlDbType.Int32));
		Assert.Throws<InvalidOperationException>(() => update.RequireNotNull("price"));
	}

	[Fact]
	public void WriteKey_RejectsIndicatorsAndIncompleteRowsWithoutAdvancing()
	{
		m_connection.Open();
		using var update = new MariaDbBulkUpdate(m_connection, "test");
		update.AddColumn("value", MySqlDbType.Int32);
		update.AddKey("tenant", MySqlDbType.Int32);
		update.AddKey("id", MySqlDbType.VarChar);
		update.Prepare();
		using var batch = update.GetBatch(1);
		Assert.Throws<InvalidOperationException>(() => update.Transaction = null);
		batch.WriteInt32(1);
		Assert.Throws<InvalidOperationException>(() => batch.WriteIgnore());
		Assert.Throws<InvalidOperationException>(() => batch.WriteDefault());
		Assert.Throws<InvalidOperationException>(() => batch.WriteNull());
		batch.WriteInt32(2);
		Assert.Throws<InvalidOperationException>(() => batch.WriteString(null));
		Assert.Throws<InvalidOperationException>(() => batch.WriteIgnore());
		Assert.Throws<InvalidOperationException>(() => batch.WriteInt32(3));
		Assert.Throws<InvalidOperationException>(() => batch.Send());
		Assert.Empty(m_server.BulkPackets);
		Assert.Equal(0, batch.RowCount);
		batch.WriteString("a");
		Assert.Equal(1, batch.RowCount);
		Assert.Throws<InvalidOperationException>(() => batch.WriteIgnore());
		Assert.Equal(513, batch.Send());
		Assert.Equal(new byte[] { 0, 1, 0, 0, 0, 0, 2, 0, 0, 0, 0, 1, 97 }, Assert.Single(m_server.BulkPackets).AsSpan(13).ToArray());
	}

#if NET8_0_OR_GREATER
	[Fact]
	public void Send_WarmCompositeKeyBatchWithIgnore_AllocatesNoManagedMemoryOnCallerThread()
	{
		m_connection.Open();
		using var update = new MariaDbBulkUpdate(m_connection, "test");
		update.AddColumn("price", MySqlDbType.Double);
		update.AddColumn("volume", MySqlDbType.Int32);
		update.AddKey("tenant", MySqlDbType.Int32);
		update.AddKey("id", MySqlDbType.Int64);
		update.Prepare();
		WriteAndSend();
		WriteAndSend();
		var before = GC.GetAllocatedBytesForCurrentThread();
		var result = WriteAndSend();
		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
		Assert.Equal(513, result);
		Assert.Equal(0, allocated);

		long WriteAndSend()
		{
			using var batch = update.GetBatch(4096);
			for (var i = 0; i < 4096; i++)
			{
				batch.WriteDouble(i + 0.5);
				if ((i & 1) == 0)
					batch.WriteIgnore();
				else
					batch.WriteInt32(i);
				batch.WriteInt32(1);
				batch.WriteInt64(i);
			}
			return batch.Send();
		}
	}
#endif

	private readonly Fakes.FakeMariaDbBulkServer m_server = new() { BulkMaxAllowedPacket = 4 * 1024 * 1024 };
	private readonly MySqlConnection m_connection;
}
#endif
