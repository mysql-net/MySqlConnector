using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using MySqlConnector.Protocol;
using MySqlConnector.Tests.Fakes;

namespace MySqlConnector.Tests;

public class CancellationTests : IDisposable
{
	public CancellationTests()
	{
		m_server = new();
		m_server.AddQueryHandler(@"^SELECT ([0-9]+), ([0-9]+), ([0-9-]+), ([0-9]+)(;|$)", HandleCancellableQueryAsync);
		m_server.Start();

		m_csb = new()
		{
			Server = "localhost",
			Port = (uint) m_server.Port,
		};
	}

	public void Dispose() => m_server.Stop();

	//// NOTE: Multiple nested classes in order to force tests to run in parallel against each other

	public class CancelWithCommandTimeout : CancellationTests
	{
		[SkipCITheory]
		[MemberData(nameof(GetSyncMethodSteps))]
		public void Execute(int step, int method)
		{
			using var connection = OpenConnection();
			using var command = new MySqlCommand($"SELECT 0, 4000, {step}, 0;", connection) { CommandTimeout = 1 };
			var ex = ThrowsWithin<MySqlException>(command, method, 900, 1500);
			AssertCommandTimeoutInterruptedQuery(ex);
			AssertConnectionIsUsable(command);
		}

		[SkipCITheory]
		[MemberData(nameof(GetAsyncMethodSteps))]
		public async Task ExecuteAsync(int step, int method)
		{
			using var connection = OpenConnection();
			using var command = new MySqlCommand($"SELECT 0, 4000, {step}, 0;", connection) { CommandTimeout = 1 };
			var ex = await ThrowsWithinAsync<MySqlException>(command, method, default, 900, 1500);
			AssertCommandTimeoutInterruptedQuery(ex);
			AssertConnectionIsUsable(command);
		}
	}

	public class CancelBufferedWithCommandTimeout : CancellationTests
	{
		[SkipCITheory]
		[MemberData(nameof(GetSyncMethodSteps))]
		public void Execute(int step, int method)
		{
			using var connection = OpenConnection();
			using var command = new MySqlCommand($"SELECT 0, 4000, {step}, 2;", connection) { CommandTimeout = 1 };
			var ex = ThrowsWithin<MySqlException>(command, method, 900, 1500);
			AssertCommandTimeoutInterruptedQuery(ex);
			AssertConnectionIsUsable(command);
		}

		[SkipCITheory]
		[MemberData(nameof(GetAsyncMethodSteps))]
		public async Task ExecuteAsync(int step, int method)
		{
			using var connection = OpenConnection();
			using var command = new MySqlCommand($"SELECT 0, 4000, {step}, 2;", connection) { CommandTimeout = 1 };
			var ex = await ThrowsWithinAsync<MySqlException>(command, method, default, 900, 1500);
			AssertCommandTimeoutInterruptedQuery(ex);
			AssertConnectionIsUsable(command);
		}
	}

	public class CancelWithCancel : CancellationTests
	{
		[SkipCITheory]
		[MemberData(nameof(GetSyncMethodSteps))]
		public void Execute(int step, int method)
		{
			using var connection = OpenConnection();
			using var command = new MySqlCommand($"SELECT 0, 4000, {step}, 0;", connection) { CommandTimeout = 10 };
			var task = CancelAfterAsync(command, 1000);
			var ex = ThrowsWithin<MySqlException>(command, method, 900, 1500);
			AssertQueryInterrupted(ex);
			task.Wait();
			AssertConnectionIsUsable(command);
		}

		[SkipCITheory]
		[MemberData(nameof(GetAsyncMethodSteps))]
		public async Task ExecuteAsync(int step, int method)
		{
			using var connection = OpenConnection();
			using var command = new MySqlCommand($"SELECT 0, 4000, {step}, 0;", connection) { CommandTimeout = 10 };
			var task = CancelAfterAsync(command, 1000);
			var ex = await ThrowsWithinAsync<MySqlException>(command, method, default, 900, 1500);
			AssertQueryInterrupted(ex);
			await task;
			AssertConnectionIsUsable(command);
		}
	}

	public class CancelExecuteXAsyncWithCancellationToken : CancellationTests
	{
		[SkipCITheory]
		[MemberData(nameof(GetAsyncMethodSteps))]
		public async Task Test(int step, int method)
		{
			using var connection = OpenConnection();
			using var command = new MySqlCommand($"SELECT 0, 4000, {step}, 0;", connection) { CommandTimeout = 0 };
			using var source = new CancellationTokenSource(TimeSpan.FromSeconds(1));
			var ex = await ThrowsWithinAsync<OperationCanceledException>(command, method, source.Token, 900, 1500);
			var mySqlException = Assert.IsType<MySqlException>(ex.InnerException);
			Assert.Equal(MySqlErrorCode.QueryInterrupted, mySqlException.ErrorCode);
			AssertConnectionIsUsable(command);
		}
	}

	public class ExecuteXBeforeCommandTimeoutExpires : CancellationTests
	{
		[SkipCITheory]
		[MemberData(nameof(GetSyncMethodSteps))]
		public void Test(int step, int method)
		{
			using var connection = OpenConnection();
			using var command = new MySqlCommand($"SELECT 42, 100, {step}, 0;", connection) { CommandTimeout = 1 };
			var result = ExecuteWithin(command, method, 50, 250);
			if (method == 1)
				Assert.Equal(0, result); // ExecuteNonQuery
			else
				Assert.Equal(42, result);
		}
	}

	public class ExecuteXAsyncBeforeCancellationTokenCancels : CancellationTests
	{
		[SkipCITheory]
		[MemberData(nameof(GetAsyncMethodSteps))]
		public async Task Test(int step, int method)
		{
			using var connection = OpenConnection();
			using var command = new MySqlCommand($"SELECT 42, 100, {step}, 0;", connection) { CommandTimeout = 0 };
			using var source = new CancellationTokenSource(TimeSpan.FromSeconds(1));
			var result = await ExecuteWithinAsync(command, method, source.Token, 50, 250);
			if (method == 1)
				Assert.Equal(0, result); // ExecuteNonQuery
			else
				Assert.Equal(42, result);
		}
	}

	public class ExecuteXWithLongAggregateTime : CancellationTests
	{
		[SkipCITheory]
		[InlineData(0)]
		[InlineData(1)]
		public void Timeout(int method)
		{
			using var connection = OpenConnection();
			using var command = new MySqlCommand("SELECT 0, 100, -1, 0;", connection) { CommandTimeout = 1 };
			var ex = ThrowsWithin<MySqlException>(command, method, 900, 1500);
			AssertCommandTimeoutInterruptedQuery(ex);
		}

		[SkipCITheory]
		[InlineData(2)]
		public void NoTimeout(int method)
		{
			using var connection = OpenConnection();
			using var command = new MySqlCommand("SELECT 42, 100, -1, 0;", connection) { CommandTimeout = 1 };
			Assert.Equal(42, ExecuteWithin(command, method, 1100, 1500));
		}
	}

	public class ExecuteXAsyncWithLongAggregateTime : CancellationTests
	{
		[SkipCITheory]
		[InlineData(0)]
		[InlineData(1)]
		public async Task Timeout(int method)
		{
			using var connection = OpenConnection();
			using var command = new MySqlCommand("SELECT 0, 100, -1, 0;", connection) { CommandTimeout = 1 };
			var ex = await ThrowsWithinAsync<MySqlException>(command, method, default, 900, 1500);
			AssertCommandTimeoutInterruptedQuery(ex);
		}

		[SkipCITheory]
		[InlineData(2)]
		public async Task NoTimeout(int method)
		{
			using var connection = OpenConnection();
			using var command = new MySqlCommand("SELECT 42, 100, -1, 0;", connection) { CommandTimeout = 1 };
			Assert.Equal(42, await ExecuteWithinAsync(command, method, default, 1100, 1500));
		}
	}

	public class ExecuteXTimeout : CancellationTests
	{
		[SkipCITheory]
		[MemberData(nameof(GetSyncMethodSteps))]
		public void Test(int step, int method)
		{
			using var connection = OpenConnection();
			using var command = new MySqlCommand($"SELECT 0, 10000, {step}, 1;", connection) { CommandTimeout = 1 };
			var ex = ThrowsWithin<MySqlException>(command, method, 2900, 3500);
			Assert.Equal(MySqlErrorCode.CommandTimeoutExpired, ex.ErrorCode);
			Assert.Null(ex.InnerException);

			// connection is unusable
			Assert.Equal(ConnectionState.Broken, connection.State);
		}
	}

	public class ExecuteXAsyncTimeout : CancellationTests
	{
		[SkipCITheory]
		[MemberData(nameof(GetAsyncMethodSteps))]
		public async Task Test(int step, int method)
		{
			using var connection = OpenConnection();
			using var command = new MySqlCommand($"SELECT 0, 10000, {step}, 1;", connection) { CommandTimeout = 1 };
			var ex = await ThrowsWithinAsync<MySqlException>(command, method, default, 2900, 3500);
			Assert.Equal(MySqlErrorCode.CommandTimeoutExpired, ex.ErrorCode);
			Assert.IsType<SocketException>(ex.InnerException);

			// connection is unusable
			Assert.Equal(ConnectionState.Broken, connection.State);
		}
	}

	public class WithCancellationTimeoutIsNegativeOne : CancellationTests
	{
		public WithCancellationTimeoutIsNegativeOne() => m_csb.CancellationTimeout = -1;

		[SkipCITheory]
		[MemberData(nameof(GetSyncMethodSteps))]
		public void Execute(int step, int method)
		{
			using var connection = OpenConnection();
			using var command = new MySqlCommand($"SELECT 0, 10000, {step}, 1;", connection) { CommandTimeout = 1 };
			var ex = ThrowsWithin<MySqlException>(command, method, 900, 1500);
			Assert.Equal(MySqlErrorCode.CommandTimeoutExpired, ex.ErrorCode);
			Assert.Null(ex.InnerException);

			// connection is unusable
			Assert.Equal(ConnectionState.Broken, connection.State);
		}

		[SkipCITheory]
		[MemberData(nameof(GetAsyncMethodSteps))]
		public async Task ExecuteAsync(int step, int method)
		{
			using var connection = OpenConnection();
			using var command = new MySqlCommand($"SELECT 0, 10000, {step}, 1;", connection) { CommandTimeout = 1 };
			var ex = await ThrowsWithinAsync<MySqlException>(command, method, default, 900, 1500);
			Assert.Equal(MySqlErrorCode.CommandTimeoutExpired, ex.ErrorCode);
			Assert.IsType<SocketException>(ex.InnerException);

			// connection is unusable
			Assert.Equal(ConnectionState.Broken, connection.State);
		}
	}

	public class CancelWithCommandTimeoutWithKillQueryStatement : CancellationTests
	{
		public CancelWithCommandTimeoutWithKillQueryStatement() =>
			RequireKillQueryProcedure("mysql.rds_kill_query");

		[SkipCITheory]
		[MemberData(nameof(GetSyncMethodStepsSample))]
		public void Execute(int step, int method)
		{
			var killedServerThreads = new ConcurrentQueue<int>();
			using var dataSource = new MySqlDataSourceBuilder(m_csb.ConnectionString)
				.UseKillQueryStatement(id =>
				{
					killedServerThreads.Enqueue(id);
					return $"CALL mysql.rds_kill_query({id})";
				})
				.Build();
			using var connection = dataSource.OpenConnection();
			using var command = new MySqlCommand($"SELECT 0, 4000, {step}, 0;", connection) { CommandTimeout = 1 };
			var ex = ThrowsWithin<MySqlException>(command, method, 900, 1500);
			AssertCommandTimeoutInterruptedQuery(ex);
			Assert.Equal([connection.ServerThread], killedServerThreads);
			Assert.Contains($"Query CALL mysql.rds_kill_query({connection.ServerThread})", m_server.ReceivedCommands);
			Assert.DoesNotContain($"Query KILL QUERY {connection.ServerThread}", m_server.ReceivedCommands);
			AssertConnectionIsUsable(command);
		}

		[SkipCITheory]
		[MemberData(nameof(GetAsyncMethodStepsSample))]
		public async Task ExecuteAsync(int step, int method)
		{
			using var dataSource = CreateDataSource("mysql.rds_kill_query");
			using var connection = await dataSource.OpenConnectionAsync();
			using var command = new MySqlCommand($"SELECT 0, 4000, {step}, 0;", connection) { CommandTimeout = 1 };
			var ex = await ThrowsWithinAsync<MySqlException>(command, method, default, 900, 1500);
			AssertCommandTimeoutInterruptedQuery(ex);
			Assert.Contains($"Query CALL mysql.rds_kill_query({connection.ServerThread})", m_server.ReceivedCommands);
			Assert.DoesNotContain($"Query KILL QUERY {connection.ServerThread}", m_server.ReceivedCommands);
			AssertConnectionIsUsable(command);
		}
	}

	public class CancelWithCancelWithKillQueryStatement : CancellationTests
	{
		public CancelWithCancelWithKillQueryStatement() =>
			RequireKillQueryProcedure("mysql.rds_kill_query");

		[SkipCITheory]
		[MemberData(nameof(GetSyncMethodStepsSample))]
		public void Execute(int step, int method)
		{
			using var dataSource = CreateDataSource("mysql.rds_kill_query");
			using var connection = dataSource.OpenConnection();
			using var command = new MySqlCommand($"SELECT 0, 4000, {step}, 0;", connection) { CommandTimeout = 10 };
			var task = CancelAfterAsync(command, 1000);
			var ex = ThrowsWithin<MySqlException>(command, method, 900, 1500);
			AssertQueryInterrupted(ex);
			task.Wait();
			Assert.Contains($"Query CALL mysql.rds_kill_query({connection.ServerThread})", m_server.ReceivedCommands);
			AssertConnectionIsUsable(command);
		}

		[SkipCITheory]
		[MemberData(nameof(GetAsyncMethodStepsSample))]
		public async Task ExecuteAsync(int step, int method)
		{
			using var dataSource = CreateDataSource("mysql.rds_kill_query");
			using var connection = await dataSource.OpenConnectionAsync();
			using var command = new MySqlCommand($"SELECT 0, 4000, {step}, 0;", connection) { CommandTimeout = 10 };
			var task = CancelAfterAsync(command, 1000);
			var ex = await ThrowsWithinAsync<MySqlException>(command, method, default, 900, 1500);
			AssertQueryInterrupted(ex);
			await task;
			Assert.Contains($"Query CALL mysql.rds_kill_query({connection.ServerThread})", m_server.ReceivedCommands);
			AssertConnectionIsUsable(command);
		}
	}

	public class CancelExecuteXAsyncWithCancellationTokenWithKillQueryStatement : CancellationTests
	{
		public CancelExecuteXAsyncWithCancellationTokenWithKillQueryStatement() =>
			RequireKillQueryProcedure("mysql.rds_kill_query");

		[SkipCITheory]
		[MemberData(nameof(GetAsyncMethodStepsSample))]
		public async Task Test(int step, int method)
		{
			using var dataSource = CreateDataSource("mysql.rds_kill_query");
			using var connection = await dataSource.OpenConnectionAsync();
			using var command = new MySqlCommand($"SELECT 0, 4000, {step}, 0;", connection) { CommandTimeout = 0 };
			using var source = new CancellationTokenSource(TimeSpan.FromSeconds(1));
			var ex = await ThrowsWithinAsync<OperationCanceledException>(command, method, source.Token, 900, 1500);
			var mySqlException = Assert.IsType<MySqlException>(ex.InnerException);
			Assert.Equal(MySqlErrorCode.QueryInterrupted, mySqlException.ErrorCode);
			Assert.Contains($"Query CALL mysql.rds_kill_query({connection.ServerThread})", m_server.ReceivedCommands);
			AssertConnectionIsUsable(command);
		}
	}

	public class CancelWithCommandTimeoutWithCustomKillQueryProcedure : CancellationTests
	{
		public CancelWithCommandTimeoutWithCustomKillQueryProcedure() =>
			// e.g., a SQL SECURITY DEFINER procedure, created by a user with CONNECTION_ADMIN, that executes KILL QUERY
			RequireKillQueryProcedure("admin.kill_query");

		[SkipCITheory]
		[MemberData(nameof(GetSyncMethodStepsSample))]
		public void Execute(int step, int method)
		{
			using var dataSource = CreateDataSource("admin.kill_query");
			using var connection = dataSource.OpenConnection();
			using var command = new MySqlCommand($"SELECT 0, 4000, {step}, 0;", connection) { CommandTimeout = 1 };
			var ex = ThrowsWithin<MySqlException>(command, method, 900, 1500);
			AssertCommandTimeoutInterruptedQuery(ex);
			Assert.Contains($"Query CALL admin.kill_query({connection.ServerThread})", m_server.ReceivedCommands);
			AssertConnectionIsUsable(command);
		}
	}

	public class CancelWithCommandTimeoutWhenKillQueryIsDenied : CancellationTests
	{
		public CancelWithCommandTimeoutWhenKillQueryIsDenied() =>
			RequireKillQueryProcedure("mysql.rds_kill_query");

		[SkipCITheory]
		[MemberData(nameof(GetSyncMethodStepsSample))]
		public void Execute(int step, int method)
		{
			// without UseKillQueryStatement, the soft cancellation fails, so the connection is closed when CancellationTimeout (two seconds) expires
			using var connection = OpenConnection();
			var serverThread = connection.ServerThread;
			using var command = new MySqlCommand($"SELECT 0, 10000, {step}, 0;", connection) { CommandTimeout = 1 };
			var ex = ThrowsWithin<MySqlException>(command, method, 2900, 3500);
			Assert.Equal(MySqlErrorCode.CommandTimeoutExpired, ex.ErrorCode);
			Assert.False(ex.InnerException is MySqlException { ErrorCode: MySqlErrorCode.QueryInterrupted });
			Assert.Contains($"Query KILL QUERY {serverThread}", m_server.ReceivedCommands);
			Assert.DoesNotContain($"Query CALL mysql.rds_kill_query({serverThread})", m_server.ReceivedCommands);

			// connection is unusable
			Assert.Equal(ConnectionState.Broken, connection.State);
		}
	}

	public class CancelWithCommandTimeoutWhenKillQueryStatementFails : CancellationTests
	{
		[SkipCITheory]
		[MemberData(nameof(GetSyncMethodStepsSample))]
		public void Execute(int step, int method)
		{
			// the server doesn't have mysql.rds_kill_query, and KILL QUERY isn't sent instead, so the connection is closed when CancellationTimeout expires
			using var dataSource = CreateDataSource("mysql.rds_kill_query");
			using var connection = dataSource.OpenConnection();
			var serverThread = connection.ServerThread;
			using var command = new MySqlCommand($"SELECT 0, 10000, {step}, 0;", connection) { CommandTimeout = 1 };
			var ex = ThrowsWithin<MySqlException>(command, method, 2900, 3500);
			Assert.Equal(MySqlErrorCode.CommandTimeoutExpired, ex.ErrorCode);
			Assert.Contains($"Query CALL mysql.rds_kill_query({serverThread})", m_server.ReceivedCommands);
			Assert.DoesNotContain($"Query KILL QUERY {serverThread}", m_server.ReceivedCommands);

			// connection is unusable
			Assert.Equal(ConnectionState.Broken, connection.State);
		}
	}

	public class CancelWithCommandTimeoutWhenKillQueryStatementThrows : CancellationTests
	{
		[SkipCITheory]
		[MemberData(nameof(GetSyncMethodStepsSample))]
		public void Execute(int step, int method)
		{
			// the exception isn't thrown from the timer, and KILL QUERY isn't sent instead, so the connection is closed when CancellationTimeout expires
			var calls = 0;
			using var dataSource = new MySqlDataSourceBuilder(m_csb.ConnectionString)
				.UseKillQueryStatement(id =>
				{
					Interlocked.Increment(ref calls);
					throw new InvalidOperationException("test");
				})
				.Build();
			using var connection = dataSource.OpenConnection();
			var serverThread = connection.ServerThread;
			using var command = new MySqlCommand($"SELECT 0, 10000, {step}, 0;", connection) { CommandTimeout = 1 };
			var ex = ThrowsWithin<MySqlException>(command, method, 2900, 3500);
			Assert.Equal(MySqlErrorCode.CommandTimeoutExpired, ex.ErrorCode);
			Assert.Equal(1, calls);
			Assert.DoesNotContain($"Query KILL QUERY {serverThread}", m_server.ReceivedCommands);

			// connection is unusable
			Assert.Equal(ConnectionState.Broken, connection.State);
		}

		[SkipCITheory]
		[MemberData(nameof(GetSyncMethodStepsSample))]
		public void Cancel(int step, int method)
		{
			// Cancel() doesn't throw the exception either
			using var dataSource = new MySqlDataSourceBuilder(m_csb.ConnectionString)
				.UseKillQueryStatement(id => throw new InvalidOperationException("test"))
				.Build();
			using var connection = dataSource.OpenConnection();
			using var command = new MySqlCommand($"SELECT 0, 10000, {step}, 0;", connection) { CommandTimeout = 1 };
			var task = CancelAfterAsync(command, 500);
			var ex = Assert.Throws<MySqlException>(() => s_executeMethods[method](command));
			Assert.Equal(MySqlErrorCode.CommandTimeoutExpired, ex.ErrorCode);
			task.Wait();
			Assert.Equal(ConnectionState.Broken, connection.State);
		}
	}

	public class CancelWhenServerSendsInvalidHandshake : CancellationTests
	{
		[Fact]
		public async Task Execute()
		{
			// the connection that's opened to cancel the query can't parse the server's handshake; that exception isn't thrown from Cancel() or
			// from the command timeout timer (where it would be unhandled), so the connection is closed when CancellationTimeout expires
			using var connection = OpenConnection();
			m_server.HandshakeHandler = async (conn, token) =>
			{
				await conn.SendAsync([9], token); // unsupported protocol version
				conn.Disconnect();
			};
			using var command = new MySqlCommand("SELECT 0, 10000, 1, 0;", connection) { CommandTimeout = 1 };
			var task = CancelAfterAsync(command, 500);
			var ex = Assert.Throws<MySqlException>(() => command.ExecuteScalar());
			Assert.Equal(MySqlErrorCode.CommandTimeoutExpired, ex.ErrorCode);
			await task;
			Assert.Equal(ConnectionState.Broken, connection.State);
		}
	}

	public static IEnumerable<object[]> GetSyncMethodSteps() => GetMethodSteps(s_executeMethods.Length);

	public static IEnumerable<object[]> GetAsyncMethodSteps() => GetMethodSteps(s_executeAsyncMethods.Length);

	// The step at which the command is cancelled doesn't affect which statement cancels it, so only a few steps are tested.
	public static IEnumerable<object[]> GetSyncMethodStepsSample() => GetSyncMethodSteps().Where(x => (int) x[0] is 1 or 6 or 12);

	public static IEnumerable<object[]> GetAsyncMethodStepsSample() => GetAsyncMethodSteps().Where(x => (int) x[0] is 1 or 6 or 12);

	private static IEnumerable<object[]> GetMethodSteps(int methodCount)
	{
		for (var step = 1; step <= 12; step++)
		{
			for (var method = 0; method < methodCount; method++)
			{
				yield return new object[] { step, method };
			}
		}
	}

	private MySqlConnection OpenConnection()
	{
		var connection = new MySqlConnection(m_csb.ConnectionString);
		connection.Open();
		return connection;
	}

	// Creates a data source that cancels a query by calling the specified stored procedure instead of executing KILL QUERY.
	private MySqlDataSource CreateDataSource(string killQueryProcedure) =>
		new MySqlDataSourceBuilder(m_csb.ConnectionString)
			.UseKillQueryStatement(id => $"CALL {killQueryProcedure}({id})")
			.Build();

	// Makes KILL QUERY fail with ER_KILL_DENIED_ERROR (as it does while the query is running inside a SQL SECURITY DEFINER stored routine
	// created by a different user) and provides a stored procedure (e.g., Amazon RDS's mysql.rds_kill_query) that takes a connection ID
	// and kills its query.
	private void RequireKillQueryProcedure(string killQueryProcedure)
	{
		m_server.AddQueryHandler(@"^KILL QUERY ([0-9]+)(;|$)", (conn, match, token) =>
			conn.SendAsync(ServerPayload.Error($"You are not owner of thread {match.Groups[1].Value}", MySqlErrorCode.KillDenied), token));
		m_server.AddQueryHandler($@"^CALL {Regex.Escape(killQueryProcedure)}\(([0-9]+)\)(;|$)", async (conn, match, token) =>
		{
			m_server.CancelQuery(int.Parse(match.Groups[1].Value));
			await conn.SendAsync(ServerPayload.Ok(), token);
		});
	}

	// Handles "SELECT {value}, {delay}, {pauseStep}, {flags}" by sending two result sets (as 12 packets), pausing for {delay} milliseconds before
	// packet {pauseStep} (or before every packet if it's -1); this lets a query be cancelled at each point in the server's response.
	private static async Task HandleCancellableQueryAsync(FakeMySqlServerConnection connection, Match match, CancellationToken token)
	{
		var number = match.Groups[1].Value;
		var delay = int.Parse(match.Groups[2].Value);
		var pauseStep = int.Parse(match.Groups[3].Value);
		var flags = int.Parse(match.Groups[4].Value);
		var ignoreCancellation = (flags & 1) == 1;
		var bufferOutput = (flags & 2) == 2;

		var column = ServerPayload.ColumnDefinition("_", ColumnType.Long, ColumnFlags.NotNull | ColumnFlags.Binary);

		// the error at index 0 is sent instead of the next packet if the query is cancelled
		byte[][] packets =
		[
			ServerPayload.Error("Query execution was interrupted", MySqlErrorCode.QueryInterrupted, "70100"),
			.. ServerPayload.ResultSet([column], [[number], ["-1"], ["-1"]], moreResults: true),
			.. ServerPayload.ResultSet([column], [["-1"]]),
		];

		// returns true if the query was cancelled during the delay
		async Task<bool> PauseAsync()
		{
			if (!ignoreCancellation)
				return await connection.WaitForQueryCanceledAsync(delay, token);
			await Task.Delay(delay, token);
			return false;
		}

		if (bufferOutput)
		{
			// if 'bufferOutput' is set, perform the delay immediately then send all the output afterwards, as though it were buffered on the server
			var queryInterrupted = await PauseAsync();
			for (var step = 1; step < pauseStep; step++)
				await connection.SendAsync(packets[step], token);
			await connection.SendAsync(packets[queryInterrupted ? 0 : pauseStep], token);
		}
		else
		{
			var queryInterrupted = false;
			for (var step = 1; step < packets.Length && !queryInterrupted; step++)
			{
				if (pauseStep == step || pauseStep == -1)
					queryInterrupted = await PauseAsync();
				await connection.SendAsync(packets[queryInterrupted ? 0 : step], token);
			}
		}
	}

	private static Task CancelAfterAsync(MySqlCommand command, int milliseconds) =>
		Task.Run(async () =>
		{
			await Task.Delay(milliseconds);
			command.Cancel();
		});

	// Executes the command (which must succeed) and asserts that it took the expected amount of time.
	private static int ExecuteWithin(MySqlCommand command, int method, int minimumMilliseconds, int maximumMilliseconds)
	{
		var stopwatch = Stopwatch.StartNew();
		var result = s_executeMethods[method](command);
		Assert.InRange(stopwatch.ElapsedMilliseconds, minimumMilliseconds, maximumMilliseconds);
		return result;
	}

	private static async Task<int> ExecuteWithinAsync(MySqlCommand command, int method, CancellationToken token, int minimumMilliseconds, int maximumMilliseconds)
	{
		var stopwatch = Stopwatch.StartNew();
		var result = await s_executeAsyncMethods[method](command, token);
		Assert.InRange(stopwatch.ElapsedMilliseconds, minimumMilliseconds, maximumMilliseconds);
		return result;
	}

	// Executes the command (which must throw) and asserts that it took the expected amount of time.
	private static TException ThrowsWithin<TException>(MySqlCommand command, int method, int minimumMilliseconds, int maximumMilliseconds)
		where TException : Exception
	{
		var stopwatch = Stopwatch.StartNew();
		var ex = Assert.Throws<TException>(() => s_executeMethods[method](command));
		Assert.InRange(stopwatch.ElapsedMilliseconds, minimumMilliseconds, maximumMilliseconds);
		return ex;
	}

	private static async Task<TException> ThrowsWithinAsync<TException>(MySqlCommand command, int method, CancellationToken token, int minimumMilliseconds, int maximumMilliseconds)
		where TException : Exception
	{
		var stopwatch = Stopwatch.StartNew();
		var ex = await Assert.ThrowsAsync<TException>(async () => await s_executeAsyncMethods[method](command, token));
		Assert.InRange(stopwatch.ElapsedMilliseconds, minimumMilliseconds, maximumMilliseconds);
		return ex;
	}

	// CommandTimeout expired, and the query was successfully cancelled on the server.
	private static void AssertCommandTimeoutInterruptedQuery(MySqlException ex)
	{
		Assert.Equal(MySqlErrorCode.CommandTimeoutExpired, ex.ErrorCode);
		var inner = Assert.IsType<MySqlException>(ex.InnerException);
		Assert.Equal(MySqlErrorCode.QueryInterrupted, inner.ErrorCode);
	}

	// MySqlCommand.Cancel was called, and the query was successfully cancelled on the server.
	private static void AssertQueryInterrupted(MySqlException ex)
	{
		Assert.Equal(MySqlErrorCode.QueryInterrupted, ex.ErrorCode);
		Assert.Null(ex.InnerException);
	}

	private static void AssertConnectionIsUsable(MySqlCommand command)
	{
		Assert.Equal(ConnectionState.Open, command.Connection.State);
		command.CommandText = "SELECT 1;";
		Assert.Equal(1, command.ExecuteScalar());
	}

	private static readonly Func<MySqlCommand, int>[] s_executeMethods = [ExecuteScalar, ExecuteNonQuery, ExecuteReader];
	private static readonly Func<MySqlCommand, CancellationToken, Task<int>>[] s_executeAsyncMethods = [ExecuteScalarAsync, ExecuteNonQueryAsync, ExecuteReaderAsync];

	private static int ExecuteScalar(MySqlCommand command) => (int) command.ExecuteScalar();
	private static async Task<int> ExecuteScalarAsync(MySqlCommand command, CancellationToken token) => (int) await command.ExecuteScalarAsync(token);

	private static int ExecuteNonQuery(MySqlCommand command)
	{
		command.ExecuteNonQuery();
		return 0;
	}

	private static async Task<int> ExecuteNonQueryAsync(MySqlCommand command, CancellationToken token)
	{
		await command.ExecuteNonQueryAsync(token);
		return 0;
	}

	private static int ExecuteReader(MySqlCommand command)
	{
		using var reader = command.ExecuteReader();
		int? value = null;
		do
		{
			while (reader.Read())
				value ??= reader.GetInt32(0);
		} while (reader.NextResult());
		return value.Value;
	}
	private static async Task<int> ExecuteReaderAsync(MySqlCommand command, CancellationToken token)
	{
		using var reader = await command.ExecuteReaderAsync(token);
		int? value = null;
		do
		{
			while (await reader.ReadAsync(token))
				value ??= reader.GetInt32(0);
		} while (await reader.NextResultAsync(token));
		return value.Value;
	}

	private readonly FakeMySqlServer m_server;
	private readonly MySqlConnectionStringBuilder m_csb;
}
