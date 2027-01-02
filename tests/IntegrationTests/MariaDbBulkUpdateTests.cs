#if !MYSQL_DATA
namespace IntegrationTests;

public sealed class MariaDbBulkUpdateTests : IClassFixture<DatabaseFixture>
{
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task SendAsync_CompositeKey_UpdatesOnlyMatchesAcrossPacketsAndRollsBack(bool compress)
	{
		var token = TestContext.Current.CancellationToken;
		var csb = AppConfig.CreateConnectionStringBuilder();
		csb.UseCompression = compress;
		using var connection = new MySqlConnection(csb.ConnectionString);
		await connection.OpenAsync(token);
		Assert.SkipUnless(connection.Session.SupportsBulkOperations, "Requires MariaDB bulk operations.");

		var table = "bulk_" + Guid.NewGuid().ToString("N");
		connection.Execute($"CREATE TEMPORARY TABLE `{table}` (tenant INT, code VARCHAR(10), volume INT DEFAULT 42, label VARCHAR(20), PRIMARY KEY (tenant, code)) ENGINE=InnoDB");
		connection.Execute($"INSERT INTO `{table}` VALUES (1,'a',10,'one'),(1,'b',20,'two'),(2,'a',30,'three'),(2,'b',40,'four')");
		var select = $"SELECT tenant, code, volume, label FROM `{table}` ORDER BY tenant, code";
		var original = connection.Query<(int, string, int, string)>(select).ToArray();

		using var transaction = await connection.BeginTransactionAsync(token);

		// 15 bytes of header plus 28 bytes for the first two rows. The third starts a new packet.
		await using var update = new MariaDbBulkUpdate(connection, table, transaction) { BufferSize = 43 };
		update.AddColumn("volume", MySqlDbType.Int32);
		update.AddColumn("label", MySqlDbType.VarChar);
		update.AddKey("tenant", MySqlDbType.Int32);
		update.AddKey("code", MySqlDbType.VarChar);
		await update.PrepareAsync(token);

		using var batch = update.GetBatch(4);
		batch.WriteInt32(11);
		batch.WriteIgnore();
		batch.WriteInt32(1);
		batch.WriteString("a");

		batch.WriteIgnore();
		batch.WriteString("new");
		batch.WriteInt32(2);
		batch.WriteString("a");

		batch.WriteDefault();
		batch.WriteNull();
		batch.WriteInt32(1);
		batch.WriteString("b");

		batch.WriteInt32(99);
		batch.WriteIgnore();
		batch.WriteInt32(3);
		batch.WriteString("a");

		Assert.Equal(3, await batch.SendAsync(token));
		Assert.Equal(new[] { (1, "a", 11, "one"), (1, "b", 42, (string) null), (2, "a", 30, "new"), (2, "b", 40, "four") },
			connection.Query<(int, string, int, string)>(select, transaction: transaction).ToArray());
		await transaction.RollbackAsync(token);
		Assert.Equal(original, connection.Query<(int, string, int, string)>(select).ToArray());
	}

	[Fact]
	public void Send_ReuseAcrossTransactions_OnlyUpdatesExistingNonNullBlobs()
	{
		using var connection = new MySqlConnection(AppConfig.ConnectionString);
		connection.Open();
		Assert.SkipUnless(connection.Session.SupportsBulkOperations, "Requires MariaDB bulk operations.");

		var table = "bulk_" + Guid.NewGuid().ToString("N");
		connection.Execute($"CREATE TEMPORARY TABLE `{table}` (id INT PRIMARY KEY, payload BLOB) ENGINE=InnoDB");
		connection.Execute($"INSERT INTO `{table}` VALUES (1,0x01),(2,NULL)");
		using var update = new MariaDbBulkUpdate(connection, table);
		update.AddColumn("payload", MySqlDbType.Blob);
		update.AddKey("id", MySqlDbType.Int32);
		update.RequireNotNull("payload");
		update.Prepare();

		using (var first = connection.BeginTransaction())
		{
			update.Transaction = first;
			WriteBoth(2);
			first.Rollback();
		}
		Assert.Equal("01", connection.ExecuteScalar<string>($"SELECT HEX(payload) FROM `{table}` WHERE id=1"));
		using (var second = connection.BeginTransaction())
		{
			update.Transaction = second;
			WriteBoth(3);
			second.Commit();
		}
		Assert.Equal(new[] { "03", null }, connection.Query<string>($"SELECT HEX(payload) FROM `{table}` ORDER BY id").ToArray());

		void WriteBoth(byte value)
		{
			using var batch = update.GetBatch(2);
			batch.WriteBytes([value]);
			batch.WriteInt32(1);
			batch.WriteBytes([value]);
			batch.WriteInt32(2);
			Assert.Equal(1, batch.Send());
		}
	}

	[Theory]
	[InlineData(false, 2)]
	[InlineData(true, 1)]
	public void Send_SingleKey_ReportsMatchedOrChangedRowsAndSkipsMissingKeys(bool useAffectedRows, int expectedRows)
	{
		var csb = AppConfig.CreateConnectionStringBuilder();
		csb.UseAffectedRows = useAffectedRows;
		using var connection = new MySqlConnection(csb.ConnectionString);
		connection.Open();
		Assert.SkipUnless(connection.Session.SupportsBulkOperations, "Requires MariaDB bulk operations.");

		var table = "bulk_" + Guid.NewGuid().ToString("N");
		connection.Execute($"CREATE TEMPORARY TABLE `{table}` (id BIGINT PRIMARY KEY, price DOUBLE) ENGINE=InnoDB");
		connection.Execute($"INSERT INTO `{table}` VALUES (1,10),(2,20)");
		using var update = new MariaDbBulkUpdate(connection, table);
		update.AddColumn("price", MySqlDbType.Double);
		update.AddKey("id", MySqlDbType.Int64);
		update.Prepare();

		using var batch = update.GetBatch(3);
		batch.WriteDouble(11.25);
		batch.WriteInt64(1);
		batch.WriteDouble(20);
		batch.WriteInt64(2);
		batch.WriteDouble(30);
		batch.WriteInt64(3);
		Assert.Equal(expectedRows, batch.Send());

		using var missing = update.GetBatch(1);
		missing.WriteDouble(40);
		missing.WriteInt64(4);
		Assert.Equal(0, missing.Send());
		Assert.Equal(new[] { 11.25, 20.0 }, connection.Query<double>($"SELECT price FROM `{table}` ORDER BY id").ToArray());
	}
}
#endif
