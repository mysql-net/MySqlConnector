#if !MYSQL_DATA
namespace IntegrationTests;

public sealed class MariaDbBulkInsertTests : IClassFixture<DatabaseFixture>
{
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task SendAsync_MultiplePackets_RoundTripsValuesAndRollsBack(bool compress)
	{
		var token = TestContext.Current.CancellationToken;
		var csb = AppConfig.CreateConnectionStringBuilder();
		csb.UseCompression = compress;
		csb.AllowLoadLocalInfile = false;
		using var connection = new MySqlConnection(csb.ConnectionString);
		await connection.OpenAsync(token);
		Assert.SkipUnless(connection.Session.SupportsBulkOperations, "Requires MariaDB bulk operations.");

		var table = "bulk_" + Guid.NewGuid().ToString("N");
		connection.Execute($"CREATE TEMPORARY TABLE `{table}` (id INT PRIMARY KEY, ticks BIGINT UNSIGNED, price DOUBLE, volume FLOAT, label VARCHAR(100) CHARACTER SET utf8mb4, bytes_col BLOB, amount DECIMAL(12,2), observed DATETIME(6), elapsed TIME(6), flag INT DEFAULT 42) ENGINE=InnoDB");
		using var transaction = await connection.BeginTransactionAsync(token);
		await using var insert = new MariaDbBulkInsert(connection, table, transaction) { BufferSize = 160 };
		insert.AddColumn("id", MySqlDbType.Int32);
		insert.AddColumn("ticks", MySqlDbType.UInt64);
		insert.AddColumn("price", MySqlDbType.Double);
		insert.AddColumn("volume", MySqlDbType.Float);
		insert.AddColumn("label", MySqlDbType.VarChar);
		insert.AddColumn("bytes_col", MySqlDbType.Blob);
		insert.AddColumn("amount", MySqlDbType.Decimal);
		insert.AddColumn("observed", MySqlDbType.DateTime);
		insert.AddColumn("elapsed", MySqlDbType.Time);
		insert.AddColumn("flag", MySqlDbType.Int32);
		await insert.PrepareAsync(token);

		var observed = new DateTime(2026, 12, 21, 12, 15, 30).AddTicks(1234560);
		var elapsed = TimeSpan.FromTicks(-12345670);
		using var batch = insert.GetBatch(5);
		for (var i = 0; i < 5; i++)
		{
			batch.WriteInt32(i);
			batch.WriteUInt64(ulong.MaxValue - (ulong) i);
			batch.WriteDouble(i + 0.125);
			batch.WriteFloat(-1.5f);
			batch.WriteString(i == 0 ? null : "温度🌡");
			batch.WriteBytes([0, 0xFF, (byte) i]);
			batch.WriteDecimal(-12.34m);
			batch.WriteDateTime(observed);
			batch.WriteTime(elapsed);
			batch.WriteDefault();
		}
		Assert.Equal(5, await batch.SendAsync(token));

		using (var command = new MySqlCommand($"SELECT * FROM `{table}` ORDER BY id", connection, transaction))
		using (var reader = await command.ExecuteReaderAsync(token))
		{
			for (var i = 0; i < 5; i++)
			{
				Assert.True(await reader.ReadAsync(token));
				Assert.Equal(i, reader.GetInt32(0));
				Assert.Equal(ulong.MaxValue - (ulong) i, reader.GetUInt64(1));
				Assert.Equal(i + 0.125, reader.GetDouble(2));
				Assert.Equal(-1.5f, reader.GetFloat(3));
				if (i == 0)
					Assert.True(reader.IsDBNull(4));
				else
					Assert.Equal("温度🌡", reader.GetString(4));
				Assert.Equal(new byte[] { 0, 0xFF, (byte) i }, (byte[]) reader.GetValue(5));
				Assert.Equal(-12.34m, reader.GetDecimal(6));
				Assert.Equal(observed, reader.GetDateTime(7));
				Assert.Equal(elapsed, reader.GetTimeSpan(8));
				Assert.Equal(42, reader.GetInt32(9));
			}
			Assert.False(await reader.ReadAsync(token));
		}

		await transaction.RollbackAsync(token);
		Assert.Equal(0, connection.ExecuteScalar<int>($"SELECT COUNT(*) FROM `{table}`"));
	}
}
#endif
