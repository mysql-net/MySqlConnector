using System.Transactions;
using MySqlConnector.Protocol;
using MySqlConnector.Tests.Fakes;

namespace MySqlConnector.Tests;

public class ConnectionTests : IDisposable
{
	public ConnectionTests()
	{
		m_server = new();
		m_server.Start();

		m_csb = new()
		{
			Server = "localhost",
			Port = (uint) m_server.Port,
		};
	}

	public void Dispose()
	{
		m_server.Stop();
	}

	[Fact]
	public void PooledConnectionIsReturnedToPool()
	{
		Assert.Equal(0, m_server.ActiveConnections);

		m_csb.Pooling = true;
		using (var connection = new MySqlConnection(m_csb.ConnectionString))
		{
			connection.Open();
			Assert.Equal(1, m_server.ActiveConnections);

			Assert.Equal(m_server.ServerVersion, connection.ServerVersion);
			connection.Close();
			Assert.Equal(1, m_server.ActiveConnections);
		}

		Assert.Equal(1, m_server.ActiveConnections);
	}

	[Fact]
	public async Task PooledConnectionIsReturnedToPoolAsync()
	{
		Assert.Equal(0, m_server.ActiveConnections);

		m_csb.Pooling = true;
		using (var connection = new MySqlConnection(m_csb.ConnectionString))
		{
			await connection.OpenAsync(TestContext.Current.CancellationToken);
			Assert.Equal(1, m_server.ActiveConnections);

			Assert.Equal(m_server.ServerVersion, connection.ServerVersion);
			await connection.CloseAsync();
			Assert.Equal(1, m_server.ActiveConnections);
		}

		Assert.Equal(1, m_server.ActiveConnections);
	}

	[Fact]
	public async Task UnpooledConnectionIsClosed()
	{
		Assert.Equal(0, m_server.ActiveConnections);

		m_csb.Pooling = false;
		using var connection = new MySqlConnection(m_csb.ConnectionString);
		await connection.OpenAsync(TestContext.Current.CancellationToken);
		Assert.Equal(1, m_server.ActiveConnections);

		Assert.Equal(m_server.ServerVersion, connection.ServerVersion);
		connection.Close();

		await WaitForConditionAsync(0, () => m_server.ActiveConnections);
	}

	[Theory]
	[InlineData(2u, 3u, true)]
	[InlineData(180u, 3u, false)]
	public async Task ConnectionLifeTime(uint lifeTime, uint delaySeconds, bool shouldTimeout)
	{
		m_csb.Pooling = true;
		m_csb.MinimumPoolSize = 0;
		m_csb.MaximumPoolSize = 1;
		m_csb.ConnectionLifeTime = lifeTime;
		int serverThread;

		using (var connection = new MySqlConnection(m_csb.ConnectionString))
		{
			await connection.OpenAsync(TestContext.Current.CancellationToken);
			serverThread = connection.ServerThread;
			await Task.Delay(TimeSpan.FromSeconds(delaySeconds), TestContext.Current.CancellationToken);
		}

		using (var connection = new MySqlConnection(m_csb.ConnectionString))
		{
			await connection.OpenAsync(TestContext.Current.CancellationToken);
			if (shouldTimeout)
				Assert.NotEqual(serverThread, connection.ServerThread);
			else
				Assert.Equal(serverThread, connection.ServerThread);
		}
	}

	[Theory]
	[InlineData(3)]
	[InlineData(7)]
	public async Task MinimumPoolSize(int size)
	{
		m_csb.MinimumPoolSize = (uint) size;
		using var connection = new MySqlConnection(m_csb.ConnectionString);
		await connection.OpenAsync(TestContext.Current.CancellationToken);
		Assert.Equal(size, m_server.ActiveConnections);
	}

	[Fact]
	public void LeakReaders()
	{
		m_csb.Pooling = true;
		m_csb.MinimumPoolSize = 0;
		m_csb.MaximumPoolSize = 6;
		m_csb.ConnectionTimeout = 30u;

		for (var i = 0; i < m_csb.MaximumPoolSize + 2; i++)
		{
			var connection = new MySqlConnection(m_csb.ConnectionString);
			connection.Open();

			var cmd = connection.CreateCommand();
			cmd.CommandText = "SELECT 1;";
			using (var reader = cmd.ExecuteReader())
				Assert.True(reader.Read());

			// have to GC for leaked connections to be removed from the pool
			GC.Collect();

			// HACK: have to sleep (so that RecoverLeakedSessions is called in ConnectionPool.GetSessionAsync)
			Thread.Sleep(250);
		}
	}

	[Fact]
	public void AuthPluginNameNotNullTerminated()
	{
		m_server.HandshakeHandler = async (conn, token) =>
		{
			await conn.SendAsync(conn.CreateInitialHandshake(nullTerminateAuthPluginName: false), token);
			await conn.ReadHandshakeResponseAsync(token);
			await conn.SendAsync(ServerPayload.Ok(), token);
		};
		using var connection = new MySqlConnection(m_csb.ConnectionString);
		connection.Open();
		Assert.Equal(ConnectionState.Open, connection.State);
	}

	[Fact]
	public void IncompleteServerHandshake()
	{
		m_server.HandshakeHandler = async (conn, token) =>
		{
			await conn.SendAsync(conn.CreateInitialHandshake(), token);
			await conn.ReadHandshakeResponseAsync(token);
			await conn.SendRawAsync([1, 0, 0, 2], token); // the header of a one-byte packet, without its payload
			conn.Disconnect();
		};
		using var connection = new MySqlConnection(m_csb.ConnectionString);
		Assert.Throws<MySqlException>(() => connection.Open());
	}

	[Fact]
	public void Ping()
	{
		using var connection = new MySqlConnection(m_csb.ConnectionString);
		connection.Open();
		Assert.Equal(ConnectionState.Open, connection.State);
		Assert.True(connection.Ping());
		Assert.Equal(ConnectionState.Open, connection.State);
	}

	[Fact]
	public void PingWhenReset()
	{
		using var connection = new MySqlConnection(m_csb.ConnectionString);
		connection.Open();
		Assert.Equal(ConnectionState.Open, connection.State);
		m_server.Reset();
		Assert.False(connection.Ping());
		Assert.Equal(ConnectionState.Broken, connection.State);
	}

	[Fact]
	public void ConnectionTimeout()
	{
		m_server.ConnectDelay = TimeSpan.FromSeconds(10);
		var csb = new MySqlConnectionStringBuilder(m_csb.ConnectionString)
		{
			ConnectionTimeout = 4,
		};
		using var connection = new MySqlConnection(csb.ConnectionString);
		var stopwatch = Stopwatch.StartNew();
		try
		{
			connection.Open();
			Assert.False(true);
		}
		catch (MySqlException ex)
		{
			Assert.InRange(stopwatch.ElapsedMilliseconds, 3900, 4100);
			Assert.Equal(MySqlErrorCode.UnableToConnectToHost, (MySqlErrorCode) ex.Number);
		}
	}

	[Fact]
	public void ResetConnectionTimeout()
	{
		var csb = new MySqlConnectionStringBuilder(m_csb.ConnectionString)
		{
			ConnectionTimeout = 4,
		};
		using var connection = new MySqlConnection(csb.ConnectionString);
		connection.Open();
		connection.Close();
		m_server.ResetDelay = TimeSpan.FromSeconds(10);
		var stopwatch = Stopwatch.StartNew();
		var ex = Assert.Throws<MySqlException>(() => connection.Open());
		Assert.InRange(stopwatch.ElapsedMilliseconds, 3900, 4100);
		Assert.Equal(MySqlErrorCode.UnableToConnectToHost, (MySqlErrorCode) ex.Number);
	}

	[Theory]
	[InlineData("5.7.10-test", false, true)]
	[InlineData("5.7.10-test", true, true)]
	[InlineData("8.4.0-test", false, true)]
	[InlineData("8.4.0-test", true, true)]
	[InlineData("5.5.5-10.2.4-MariaDB", false, false)]
	[InlineData("5.5.5-10.2.4-MariaDB", true, false)]
	[InlineData("11.8.1-MariaDB", false, false)]
	[InlineData("11.8.1-MariaDB", true, false)]
	public async Task ResetConnectionRestoresCharacterSet(string serverVersion, bool forceSynchronous, bool restoresCharacterSet)
	{
		m_server.ServerVersion = serverVersion;
		m_csb.Pooling = false;
		m_csb.ForceSynchronous = forceSynchronous;
		using var connection = new MySqlConnection(m_csb.ConnectionString);
		await connection.OpenAsync(TestContext.Current.CancellationToken);
		m_server.ClearReceivedCommands();

		await connection.ResetConnectionAsync(TestContext.Current.CancellationToken);

		// MySQL resets the character set to its server default; MariaDB preserves it.
		Assert.Equal(restoresCharacterSet ? ["ResetConnection", "Query SET NAMES utf8mb4;"] : ["ResetConnection"], m_server.ReceivedCommands);
		using var command = new MySqlCommand("SELECT 1;", connection);
		Assert.Equal(1, await command.ExecuteScalarAsync(TestContext.Current.CancellationToken));
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void ReopenAfterChangeDatabaseResetsConnectionAndRestoresDatabase(bool pipelining)
	{
		var csb = new MySqlConnectionStringBuilder(m_csb.ConnectionString)
		{
			Database = "db1",
			Pipelining = pipelining,
		};
		using var connection = new MySqlConnection(csb.ConnectionString);
		connection.Open();
		var serverThread = connection.ServerThread;
		connection.ChangeDatabase("db2");
		Assert.Equal("db2", connection.Database);
		connection.Close();

		m_server.ClearReceivedCommands();
		if (pipelining)
			ExpectPipelinedReset(commandCount: 3);
		connection.Open();
		Assert.Equal(serverThread, connection.ServerThread);
		Assert.Equal("db1", connection.Database);

		// no COM_CHANGE_USER; COM_INIT_DB has to follow SET NAMES because the server decodes the database name using 'character_set_client'
		Assert.Equal(["ResetConnection", "Query SET NAMES utf8mb4;", "InitDatabase db1"], m_server.ReceivedCommands);

		// every reply was read, so the connection is still usable
		using (var command = new MySqlCommand("SELECT 1;", connection))
			Assert.Equal(1, command.ExecuteScalar());

		// the database is only restored once
		connection.Close();
		m_server.ClearReceivedCommands();
		connection.Open();
		Assert.Equal(["ResetConnection", "Query SET NAMES utf8mb4;"], m_server.ReceivedCommands);
		using (var command = new MySqlCommand("SELECT 1;", connection))
			Assert.Equal(1, command.ExecuteScalar());
	}

	[Theory]
	[InlineData("5.7.10-test")]
	[InlineData("5.7.2-test")] // COM_INIT_DB doesn't need COM_RESET_CONNECTION support
	[InlineData("5.5.5-10.2.3-MariaDB")]
	public void ReopenAfterChangeDatabaseWithoutConnectionResetOnlyRestoresDatabase(string serverVersion)
	{
		m_server.ServerVersion = serverVersion;
		var csb = new MySqlConnectionStringBuilder(m_csb.ConnectionString)
		{
			Database = "db1",
			ConnectionReset = false,
		};
		using var connection = new MySqlConnection(csb.ConnectionString);
		connection.Open();
		var serverThread = connection.ServerThread;
		connection.ChangeDatabase("db2");
		connection.Close();

		m_server.ClearReceivedCommands();
		connection.Open();
		Assert.Equal(serverThread, connection.ServerThread);
		Assert.Equal("db1", connection.Database);

		// ConnectionReset=false keeps the session state, so neither COM_RESET_CONNECTION nor COM_CHANGE_USER is sent
		Assert.Equal(["InitDatabase db1"], m_server.ReceivedCommands);
		using (var command = new MySqlCommand("SELECT 1;", connection))
			Assert.Equal(1, command.ExecuteScalar());

		// the database is only restored once
		connection.Close();
		m_server.ClearReceivedCommands();
		connection.Open();
		Assert.Empty(m_server.ReceivedCommands);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task ReopenAfterChangeDatabaseResetsConnectionAndRestoresDatabaseAsync(bool pipelining)
	{
		var csb = new MySqlConnectionStringBuilder(m_csb.ConnectionString)
		{
			Database = "db1",
			Pipelining = pipelining,
		};
		using var connection = new MySqlConnection(csb.ConnectionString);
		await connection.OpenAsync(TestContext.Current.CancellationToken);
		var serverThread = connection.ServerThread;
		await connection.ChangeDatabaseAsync("db2", TestContext.Current.CancellationToken);
		await connection.CloseAsync();

		m_server.ClearReceivedCommands();
		if (pipelining)
			ExpectPipelinedReset(commandCount: 3);
		await connection.OpenAsync(TestContext.Current.CancellationToken);
		Assert.Equal(serverThread, connection.ServerThread);
		Assert.Equal("db1", connection.Database);
		Assert.Equal(["ResetConnection", "Query SET NAMES utf8mb4;", "InitDatabase db1"], m_server.ReceivedCommands);

		using var command = new MySqlCommand("SELECT 1;", connection);
		Assert.Equal(1, await command.ExecuteScalarAsync(TestContext.Current.CancellationToken));
	}

	[Theory]
	[InlineData(true, true)]
	[InlineData(true, false)]
	[InlineData(false, true)]
	[InlineData(false, false)]
	public void ReopenAfterChangeDatabaseToSameDatabaseRestoresDatabase(bool connectionReset, bool pipelining)
	{
		var csb = new MySqlConnectionStringBuilder(m_csb.ConnectionString)
		{
			Database = "db1",
			ConnectionReset = connectionReset,
			Pipelining = pipelining,
		};
		using var connection = new MySqlConnection(csb.ConnectionString);
		connection.Open();
		var serverThread = connection.ServerThread;
		connection.ChangeDatabase("db1");
		connection.Close();

		m_server.ClearReceivedCommands();
		if (connectionReset && pipelining)
			ExpectPipelinedReset(commandCount: 3);
		connection.Open();
		Assert.Equal(serverThread, connection.ServerThread);
		Assert.Equal("db1", connection.Database);

		// a later USE statement might not have been tracked, so the database is selected again even though it was "changed" to the same one
		Assert.Equal(connectionReset ? ["ResetConnection", "Query SET NAMES utf8mb4;", "InitDatabase db1"] : ["InitDatabase db1"], m_server.ReceivedCommands);
		using (var command = new MySqlCommand("SELECT 1;", connection))
			Assert.Equal(1, command.ExecuteScalar());

		// the database is only restored once
		connection.Close();
		m_server.ClearReceivedCommands();
		connection.Open();
		Assert.Equal(connectionReset ? ["ResetConnection", "Query SET NAMES utf8mb4;"] : [], m_server.ReceivedCommands);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void ReopenAfterChangeDatabaseRestoresNonAsciiDatabase(bool pipelining)
	{
		// 200 x U+00E9 ('e' with an acute accent) is 400 UTF-8 bytes, so the length of the COM_INIT_DB packet doesn't fit in one byte
		var database = new string('\u00E9', 200);
		var csb = new MySqlConnectionStringBuilder(m_csb.ConnectionString)
		{
			Database = database,
			Pipelining = pipelining,
		};
		using var connection = new MySqlConnection(csb.ConnectionString);
		connection.Open();
		connection.ChangeDatabase("db2");
		connection.Close();

		m_server.ClearReceivedCommands();
		if (pipelining)
			ExpectPipelinedReset(commandCount: 3);
		connection.Open();
		Assert.Equal(database, connection.Database);
		Assert.Equal(["ResetConnection", "Query SET NAMES utf8mb4;", "InitDatabase " + database], m_server.ReceivedCommands);
		using var command = new MySqlCommand("SELECT 1;", connection);
		Assert.Equal(1, command.ExecuteScalar());
	}

	[Theory]
	[InlineData("5.7.3-test")]
	[InlineData("5.5.5-10.2.4-MariaDB")]
	public void ReopenAfterChangeDatabaseResetsConnectionOnMinimumServerVersion(string serverVersion)
	{
		m_server.ServerVersion = serverVersion;
		var csb = new MySqlConnectionStringBuilder(m_csb.ConnectionString)
		{
			Database = "db1",
		};
		using var connection = new MySqlConnection(csb.ConnectionString);
		connection.Open();
		connection.ChangeDatabase("db2");
		connection.Close();

		m_server.ClearReceivedCommands();
		connection.Open();
		Assert.Equal("db1", connection.Database);
		Assert.Equal(["ResetConnection", "Query SET NAMES utf8mb4;", "InitDatabase db1"], m_server.ReceivedCommands);
	}

	[Theory]
	[InlineData("5.7.10-test", "", true)] // COM_CHANGE_USER is the only way to deselect the current database
	[InlineData("5.7.10-test", "", false)] // even if ConnectionReset=false
	[InlineData("5.7.2-test", "db1", true)] // server doesn't support COM_RESET_CONNECTION
	[InlineData("5.5.5-10.2.3-MariaDB", "db1", true)] // server doesn't support COM_RESET_CONNECTION
	public void ReopenAfterChangeDatabaseUsesChangeUser(string serverVersion, string database, bool connectionReset)
	{
		m_server.ServerVersion = serverVersion;
		var csb = new MySqlConnectionStringBuilder(m_csb.ConnectionString)
		{
			Database = database,
			ConnectionReset = connectionReset,
		};
		using var connection = new MySqlConnection(csb.ConnectionString);
		connection.Open();
		var serverThread = connection.ServerThread;
		connection.ChangeDatabase("db2");
		connection.Close();

		m_server.ClearReceivedCommands();
		connection.Open();
		Assert.Equal(serverThread, connection.ServerThread);
		Assert.Equal(database, connection.Database);
		Assert.Equal(["ChangeUser", "Query SET NAMES utf8mb4;"], m_server.ReceivedCommands);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void ReopenAfterChangeDatabaseThrowsIfDatabaseCannotBeRestored(bool pipelining)
	{
		var csb = new MySqlConnectionStringBuilder(m_csb.ConnectionString)
		{
			Database = "db1",
			Pipelining = pipelining,
		};
		using var connection = new MySqlConnection(csb.ConnectionString);
		connection.Open();
		var serverThread = connection.ServerThread;
		connection.ChangeDatabase("db2");
		connection.Close();

		// as when COM_CHANGE_USER fails, the error is thrown from Open
		m_server.AddCommandHandler(CommandKind.InitDatabase, (conn, token) =>
			conn.SendAsync(ServerPayload.Error("Unknown database 'db1'", MySqlErrorCode.UnknownDatabase), token));
		var ex = Assert.Throws<MySqlException>(connection.Open);
		Assert.Equal(MySqlErrorCode.UnknownDatabase, ex.ErrorCode);
		Assert.Equal(ConnectionState.Closed, connection.State);

		// the session that couldn't be reset was discarded
		m_server.ClearHandlers();
		connection.Open();
		Assert.NotEqual(serverThread, connection.ServerThread);
		Assert.Equal("db1", connection.Database);
	}

	[Fact]
	public void ReadInfinity()
	{
		m_server.AddQueryHandler("^select infinity$", (conn, _, token) => conn.SendAsync(
			ServerPayload.ResultSet(
				[ServerPayload.ColumnDefinition("F", ColumnType.Float, decimals: 0x1F), ServerPayload.ColumnDefinition("D", ColumnType.Double, decimals: 0x1F)],
				[["nan", "nan"], ["inf", "inf"], ["-inf", "-inf"]]),
			token));
		using var connection = new MySqlConnection(m_csb.ConnectionString);
		connection.Open();
		using var command = new MySqlCommand("select infinity", connection);
		using var reader = command.ExecuteReader();
		Assert.True(reader.Read());
		Assert.Equal(float.NaN, reader.GetValue(0));
		Assert.Equal(double.NaN, reader.GetValue(1));
		Assert.True(reader.Read());
		Assert.Equal(float.PositiveInfinity, reader.GetValue(0));
		Assert.Equal(double.PositiveInfinity, reader.GetValue(1));
		Assert.True(reader.Read());
		Assert.Equal(float.NegativeInfinity, reader.GetValue(0));
		Assert.Equal(double.NegativeInfinity, reader.GetValue(1));
		Assert.False(reader.Read());
	}

	[Fact]
	public void ReplaceActiveReader()
	{
		m_server.AddQueryHandler("^select disconnect$", async (conn, _, token) =>
		{
			// the connection is closed after the first row, before the EOF that ends the result set
			await conn.SendAsync([[1], ServerPayload.ColumnDefinition("A", ColumnType.Long, decimals: 0x1F), ServerPayload.Eof(), ServerPayload.Row("1")], token);
			conn.Disconnect();
		});
		var connection = new MySqlConnection(m_csb.ConnectionString);
		connection.Open();
		using (var command = connection.CreateCommand())
		{
			command.CommandText = "select disconnect";
			command.CommandTimeout = 600;
			var reader = command.ExecuteReader();
			Assert.True(reader.Read());
			Assert.Equal(1, reader.GetInt32(0));
		}

		try
		{
			connection.Close();
		}
		catch (MySqlEndOfStreamException)
		{
		}

		connection.Open();
		using (var command = connection.CreateCommand())
		{
			command.CommandText = "SELECT 1;";
			var reader = command.ExecuteReader();
			Assert.True(reader.Read());
			Assert.Equal(1, reader.GetInt32(0));
		}
		connection.Close();

		connection.Open();
		using (var command = connection.CreateCommand())
		{
			command.CommandText = "SELECT 2;";
			var reader = command.ExecuteReader();
			Assert.True(reader.Read());
			Assert.Equal(2, reader.GetInt32(0));
		}
		connection.Close();
	}

	[Fact]
	public void CloseBrokenConnectionClearsCurrentTransaction()
	{
		using var connection = new MySqlConnection(m_csb.ConnectionString);
		connection.Open();
		connection.BeginTransaction();

		m_server.Reset();
		Assert.False(connection.Ping());
		Assert.Equal(ConnectionState.Broken, connection.State);

		connection.Close();
		Assert.Equal(ConnectionState.Closed, connection.State);

		connection.Open();
		Assert.Equal(ConnectionState.Open, connection.State);

		using var transaction = connection.BeginTransaction();
		Assert.NotNull(transaction);
	}

	[Fact]
	public void BeginTransactionReadsBothRepliesAfterError()
	{
		m_server.AddQueryHandler("^set session transaction isolation level", (conn, _, token) =>
			conn.SendAsync(ServerPayload.Error("The isolation level is not supported"), token));
		using var connection = new MySqlConnection(m_csb.ConnectionString);
		connection.Open();
		Assert.Throws<MySqlException>(() => connection.BeginTransaction());

		// the server's reply to "start transaction" must not be read as the response to this command
		using var command = new MySqlCommand("SELECT 1;", connection);
		Assert.Equal(1, Convert.ToInt32(command.ExecuteScalar()));
	}

	[Fact]
	public void InfoMessageWhenShowWarningsReportsWarnings()
	{
		// every query (including SHOW WARNINGS) is answered with an OK packet that reports a warning
		m_server.AddCommandHandler(CommandKind.Query, (conn, token) => conn.SendAsync(ServerPayload.Ok(warningCount: 1), token));
		using var connection = new MySqlConnection(m_csb.ConnectionString);
		connection.Open();
		var infoMessageCount = 0;
		connection.InfoMessage += (s, e) => infoMessageCount++;

		using (var command = new MySqlCommand("SELECT 1;", connection))
			command.ExecuteNonQuery();

		Assert.Equal(1, infoMessageCount);
	}

	[Fact]
	public async Task ResetServerConnectionWhileOpen()
	{
		var csb = new MySqlConnectionStringBuilder(m_csb.ConnectionString)
		{
			MaximumPoolSize = 5,
			ConnectionTimeout = 5,
		};

		List<Task> tasks = [];
		using var barrier = new Barrier((int) csb.MaximumPoolSize);
		for (var i = 0; i < csb.MaximumPoolSize - 1; i++)
		{
			var threadId = i;
			tasks.Add(Task.Run(async () =>
			{
				using var connection = new MySqlConnection(csb.ConnectionString);
				await connection.OpenAsync().ConfigureAwait(false);

				barrier.SignalAndWait();
				//// wait for reset
				barrier.SignalAndWait();

				switch (threadId % 3)
				{
					case 0:
					{
						using (var command = connection.CreateCommand())
						{
							command.CommandText = "SELECT 1;";
							var exception = Assert.Throws<MySqlException>(() => command.ExecuteScalar());
							Assert.Equal("Failed to read the result set.", exception.Message);
						}
						break;
					}
					case 1:
					{
						// NOTE: duplicate of PingWhenReset, but included here for completeness
						var ping = await connection.PingAsync().ConfigureAwait(false);
						Assert.False(ping);
						break;
					}
					case 2:
					{
						await Assert.ThrowsAsync<MySqlException>(async () => await connection.ResetConnectionAsync(TestContext.Current.CancellationToken).ConfigureAwait(false));
						break;
					}
				}

				Assert.Equal(ConnectionState.Broken, connection.State);

				await connection.CloseAsync().ConfigureAwait(false);
				Assert.Equal(ConnectionState.Closed, connection.State);

				await connection.OpenAsync().ConfigureAwait(false);
				Assert.Equal(ConnectionState.Open, connection.State);
			}, TestContext.Current.CancellationToken));
		}

		barrier.SignalAndWait(TestContext.Current.CancellationToken);
		m_server.Reset();
		barrier.SignalAndWait(TestContext.Current.CancellationToken);

		await Task.WhenAll(tasks);
	}

	// In these tests, IEnlistmentNotification.Rollback is called on the thread that ends the transaction, so an exception that escapes it fails
	// the test. (When a transaction times out, it's called on a timer thread and the exception would end the process.)
	[Theory]
	[InlineData(false, true)]
	[InlineData(false, false)]
	[InlineData(true, true)]
	[InlineData(true, false)]
	public void RollBackEnlistedTransactionAfterConnectionIsLost(bool useXaTransactions, bool isLossDetected)
	{
		m_csb.UseXaTransactions = useXaTransactions;
		using var connection = new MySqlConnection(m_csb.ConnectionString);
		connection.Open();
		using var transaction = new CommittableTransaction();
		connection.EnlistTransaction(transaction);

		m_server.Reset();
		if (isLossDetected)
			Assert.False(connection.Ping());
		Assert.Equal(isLossDetected ? ConnectionState.Broken : ConnectionState.Open, connection.State);

		transaction.Rollback();
	}

	[Theory]
	[InlineData(false, "Query rollback;")]
	[InlineData(true, "Query XA ROLLBACK ")]
	public void SessionIsNotReusedWhenServerRejectsEnlistedTransactionRollback(bool useXaTransactions, string rollbackCommand)
	{
		m_server.AddQueryHandler("^(rollback;$|XA ROLLBACK )", (conn, _, token) => conn.SendAsync(ServerPayload.Error("Rollback rejected"), token));

		m_csb.UseXaTransactions = useXaTransactions;
		using var transaction = new CommittableTransaction();
		using var connection = new MySqlConnection(m_csb.ConnectionString);
		connection.Open();
		connection.EnlistTransaction(transaction);
		var serverThread = connection.ServerThread;

		// the session stays open, without a client using it, until the transaction ends
		connection.Close();

		transaction.Rollback();
		Assert.Contains(m_server.ReceivedCommands, x => x.StartsWith(rollbackCommand, StringComparison.Ordinal));

		connection.Open();
		Assert.NotEqual(serverThread, connection.ServerThread);
	}

	[Fact]
	public void CommitIsAbortedWhenServerRejectsRollbackOfPreparedXaTransaction()
	{
		m_server.AddQueryHandler("^XA ROLLBACK ", (conn, _, token) => conn.SendAsync(ServerPayload.Error("Rollback rejected"), token));

		m_csb.UseXaTransactions = true;
		using var connection = new MySqlConnection(m_csb.ConnectionString);
		connection.Open();
		using var transaction = new CommittableTransaction();
		connection.EnlistTransaction(transaction);
		transaction.EnlistVolatile(new UnpreparableEnlistment(), EnlistmentOptions.None);

		Assert.Throws<TransactionAbortedException>(transaction.Commit);
		Assert.Equal(["XA START", "XA END", "XA PREPARE", "XA ROLLBACK"],
			m_server.ReceivedCommands.Where(x => x.StartsWith("Query XA ", StringComparison.Ordinal)).Select(x => x.Substring(6, x.IndexOf('\'') - 7)));
	}

	// For the next reset, wait for this many commands before replying to prove pipelining.
	private void ExpectPipelinedReset(int commandCount)
	{
		var isNextReset = true;
		m_server.AddCommandHandler(CommandKind.ResetConnection, async (conn, token) =>
		{
			// Withhold the first reply until the entire batch arrives. TCP read boundaries do not identify client writes.
			if (isNextReset)
				await conn.ReadPipelinedCommandsAsync(commandCount - 1, token);
			isNextReset = false;
			await conn.SendAsync(ServerPayload.Ok(), token);
		});
	}

	// Votes to roll back after the enlistments before it have prepared.
	private sealed class UnpreparableEnlistment : IEnlistmentNotification
	{
		public void Prepare(PreparingEnlistment preparingEnlistment) => preparingEnlistment.ForceRollback();
		public void Commit(Enlistment enlistment) => enlistment.Done();
		public void Rollback(Enlistment enlistment) => enlistment.Done();
		public void InDoubt(Enlistment enlistment) => enlistment.Done();
	}

	private static async Task WaitForConditionAsync<T>(T expected, Func<T> getValue)
	{
		var sw = Stopwatch.StartNew();
		while (sw.ElapsedMilliseconds < 1000 && !expected.Equals(getValue()))
			await Task.Delay(50);
		Assert.Equal(expected, getValue());
	}

	private readonly FakeMySqlServer m_server;
	private readonly MySqlConnectionStringBuilder m_csb;
}
