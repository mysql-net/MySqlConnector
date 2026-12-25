using System.Transactions;

namespace IntegrationTests;

public class TransactionScopeTests : IClassFixture<DatabaseFixture>
{
	public TransactionScopeTests(DatabaseFixture database)
	{
		m_database = database;
	}

	public static IEnumerable<object[]> ConnectionStrings { get; } = new[]
	{
#if MYSQL_DATA
		new object[] { "" },
#else
		new object[] { "UseXaTransactions=False" },
		new object[] { "UseXaTransactions=True" },
#endif
	};

	public static IEnumerable<object[]> ConnectionStringsAndIsolationLevels { get; } =
		ConnectionStrings.SelectMany(x => new (System.Transactions.IsolationLevel IsolationLevel, string Expected)[]
		{
			(System.Transactions.IsolationLevel.ReadUncommitted, "READ-UNCOMMITTED"),
			(System.Transactions.IsolationLevel.ReadCommitted, "READ-COMMITTED"),
			(System.Transactions.IsolationLevel.RepeatableRead, "REPEATABLE-READ"),
			(System.Transactions.IsolationLevel.Serializable, "SERIALIZABLE"),
#if !MYSQL_DATA
			(System.Transactions.IsolationLevel.Snapshot, "REPEATABLE-READ"),
#endif
		}.Select(y => new object[] { x[0], y.IsolationLevel, y.Expected })).ToList();

	[Theory]
	[MemberData(nameof(ConnectionStringsAndIsolationLevels))]
	public void SetsIsolationLevel(string connectionString, System.Transactions.IsolationLevel isolationLevel, string expectedIsolationLevel)
	{
		using var scope = new TransactionScope(TransactionScopeOption.Required, new TransactionOptions { IsolationLevel = isolationLevel });
		using var connection = new MySqlConnection(AppConfig.ConnectionString + ";" + connectionString);
		connection.Open();

		// MySQL 8.0 only has 'transaction_isolation' and MariaDB 11.0 and earlier only have 'tx_isolation'; servers that have both report the same value
		// (match the names exactly because MariaDB also has 'innodb_snapshot_isolation')
		using var command = new MySqlCommand("show session variables where variable_name in ('transaction_isolation', 'tx_isolation');", connection);
		using var reader = command.ExecuteReader();
		Assert.True(reader.Read());
		Assert.Equal(expectedIsolationLevel, reader.GetString(1));
	}

	[Theory]
	[MemberData(nameof(ConnectionStrings))]
	public void EnlistTransactionWhenClosed(string connectionString)
	{
		using (new TransactionScope())
		using (var connection = new MySqlConnection(AppConfig.ConnectionString + ";" + connectionString))
		{
#if !MYSQL_DATA
			Assert.Throws<InvalidOperationException>(() => connection.EnlistTransaction(System.Transactions.Transaction.Current));
#else
			Assert.Throws<NullReferenceException>(() => connection.EnlistTransaction(System.Transactions.Transaction.Current));
#endif
		}
	}

	[Theory]
	[MemberData(nameof(ConnectionStrings))]
	public void EnlistSameTransaction(string connectionString)
	{
		using (new TransactionScope())
		using (var connection = new MySqlConnection(AppConfig.ConnectionString + ";" + connectionString))
		{
			connection.Open();
			connection.EnlistTransaction(System.Transactions.Transaction.Current);
			connection.EnlistTransaction(System.Transactions.Transaction.Current);
		}
	}

	[Theory]
	[MemberData(nameof(ConnectionStrings))]
	public void EnlistTwoTransactions(string connectionString)
	{
		using var connection = new MySqlConnection(AppConfig.ConnectionString + ";" + connectionString);
		connection.Open();

		using var transaction1 = new CommittableTransaction();
		using var transaction2 = new CommittableTransaction();
		connection.EnlistTransaction(transaction1);
		Assert.Throws<MySqlException>(() => connection.EnlistTransaction(transaction2));
	}

	[Theory]
	[MemberData(nameof(ConnectionStrings))]
	public void BeginTransactionInScope(string connectionString)
	{
		using var transactionScope = new TransactionScope();
		using var connection = new MySqlConnection(AppConfig.ConnectionString + ";" + connectionString);
		connection.Open();
		Assert.Throws<InvalidOperationException>(() => connection.BeginTransaction());
	}

	[Theory]
	[MemberData(nameof(ConnectionStrings))]
	public void BeginTransactionThenEnlist(string connectionString)
	{
		using var connection = new MySqlConnection(AppConfig.ConnectionString + ";" + connectionString);
		connection.Open();

		using var dbTransaction = connection.BeginTransaction();
		using var transaction = new CommittableTransaction();
		Assert.Throws<InvalidOperationException>(() => connection.EnlistTransaction(transaction));
	}

	[Theory]
	[MemberData(nameof(ConnectionStrings))]
	public void CommitOneTransactionWithTransactionScope(string connectionString)
	{
		m_database.Connection.Execute(@"drop table if exists transaction_scope_test;
			create table transaction_scope_test(value integer not null);");

		using (var transactionScope = new TransactionScope())
		{
			using var conn = new MySqlConnection(AppConfig.ConnectionString + ";" + connectionString);
			conn.Open();
			conn.Execute("insert into transaction_scope_test(value) values(1), (2);");

			transactionScope.Complete();
		}

		var values = m_database.Connection.Query<int>(@"select value from transaction_scope_test order by value;").ToList();
		Assert.Equal(new[] { 1, 2 }, values);
	}

	[Theory]
	[MemberData(nameof(ConnectionStrings))]
	public void CommitOneTransactionWithEnlistTransaction(string connectionString)
	{
		m_database.Connection.Execute(@"drop table if exists transaction_scope_test;
			create table transaction_scope_test(value integer not null);");

		using (var conn = new MySqlConnection(AppConfig.ConnectionString + ";" + connectionString))
		{
			conn.Open();
			using var transaction = new CommittableTransaction();
			conn.EnlistTransaction(transaction);
			conn.Execute("insert into transaction_scope_test(value) values(1), (2);");
			transaction.Commit();
		}

		var values = m_database.Connection.Query<int>(@"select value from transaction_scope_test order by value;").ToList();
		Assert.Equal(new[] { 1, 2 }, values);
	}

	[Theory]
	[MemberData(nameof(ConnectionStrings))]
	public void RollBackOneTransactionWithTransactionScope(string connectionString)
	{
		m_database.Connection.Execute(@"drop table if exists transaction_scope_test;
			create table transaction_scope_test(value integer not null);");

		using (var transactionScope = new TransactionScope())
		{
			using var conn = new MySqlConnection(AppConfig.ConnectionString + ";" + connectionString);
			conn.Open();
			conn.Execute("insert into transaction_scope_test(value) values(1), (2);");
		}

		var values = m_database.Connection.Query<int>(@"select value from transaction_scope_test order by value;").ToList();
		Assert.Equal(new int[0], values);
	}

	[Theory]
	[MemberData(nameof(ConnectionStrings))]
	public void RollBackOneTransactionWithEnlistTransaction(string connectionString)
	{
		m_database.Connection.Execute(@"drop table if exists transaction_scope_test;
			create table transaction_scope_test(value integer not null);");

		using (var conn = new MySqlConnection(AppConfig.ConnectionString + ";" + connectionString))
		{
			conn.Open();
			using var transaction = new CommittableTransaction();
			conn.EnlistTransaction(transaction);
			conn.Execute("insert into transaction_scope_test(value) values(1), (2);");
		}

		var values = m_database.Connection.Query<int>(@"select value from transaction_scope_test order by value;").ToList();
		Assert.Equal(new int[0], values);
	}

	[Theory]
	[MemberData(nameof(ConnectionStrings))]
	public void ThrowExceptionInTransaction(string connectionString)
	{
		m_database.Connection.Execute(@"drop table if exists transaction_scope_test;
			create table transaction_scope_test(value integer not null);");

		try
		{
			using var transactionScope = new TransactionScope();
			using var conn = new MySqlConnection(AppConfig.ConnectionString + ";" + connectionString);
			conn.Open();
			conn.Execute("insert into transaction_scope_test(value) values(1), (2);");

			throw new ApplicationException();
		}
		catch (ApplicationException)
		{
		}

		var values = m_database.Connection.Query<int>(@"select value from transaction_scope_test order by value;").ToList();
		Assert.Equal(new int[0], values);
	}

	[Theory]
	[MemberData(nameof(ConnectionStrings))]
	public void ThrowExceptionAfterCompleteInTransaction(string connectionString)
	{
		m_database.Connection.Execute(@"drop table if exists transaction_scope_test;
			create table transaction_scope_test(value integer not null);");

		try
		{
			using var transactionScope = new TransactionScope();
			using var conn = new MySqlConnection(AppConfig.ConnectionString + ";" + connectionString);
			conn.Open();
			conn.Execute("insert into transaction_scope_test(value) values(1), (2);");

			transactionScope.Complete();

			throw new ApplicationException();
		}
		catch (ApplicationException)
		{
		}

		var values = m_database.Connection.Query<int>(@"select value from transaction_scope_test order by value;").ToList();
		Assert.Equal(new[] { 1, 2 }, values);
	}

	[Theory]
	[MemberData(nameof(ConnectionStrings))]
	public void AutoEnlistFalseWithCommit(string connectionString)
	{
		m_database.Connection.Execute(@"drop table if exists transaction_scope_test;
			create table transaction_scope_test(value integer not null);");

		using (var transactionScope = new TransactionScope())
		using (var conn = new MySqlConnection(AppConfig.ConnectionString + ";auto enlist=false;" + connectionString))
		{
			conn.Open();
			using var dbTransaction = conn.BeginTransaction();
			conn.Execute("insert into transaction_scope_test(value) values(1), (2);", transaction: dbTransaction);

			dbTransaction.Commit();
			transactionScope.Complete();
		}

		var values = m_database.Connection.Query<int>(@"select value from transaction_scope_test order by value;").ToList();
		Assert.Equal(new[] { 1, 2 }, values);
	}

	[Theory]
	[MemberData(nameof(ConnectionStrings))]
	public void AutoEnlistFalseWithoutCommit(string connectionString)
	{
		m_database.Connection.Execute(@"drop table if exists transaction_scope_test;
			create table transaction_scope_test(value integer not null);");

		using (var transactionScope = new TransactionScope())
		using (var conn = new MySqlConnection(AppConfig.ConnectionString + ";auto enlist=false;" + connectionString))
		{
			conn.Open();
			using var dbTransaction = conn.BeginTransaction();
			conn.Execute("insert into transaction_scope_test(value) values(1), (2);", transaction: dbTransaction);

#if MYSQL_DATA
			// With Connector/NET a MySqlTransaction can't roll back after TransactionScope has been completed;
			// workaround is to explicitly dispose it first. In MySqlConnector (with AutoEnlist=false) they have
			// independent lifetimes.
			dbTransaction.Dispose();
#endif
			transactionScope.Complete();
		}

		var values = m_database.Connection.Query<int>(@"select value from transaction_scope_test order by value;").ToList();
		Assert.Equal(new int[0], values);
	}

	[Theory]
	[MemberData(nameof(ConnectionStrings))]
	public void UsingSequentialConnectionsInOneTransactionDoesNotDeadlock(string connectionString)
	{
		connectionString = AppConfig.ConnectionString + ";" + connectionString;
		using (var connection = new MySqlConnection(connectionString))
		{
			connection.Open();
			connection.Execute(@"drop table if exists transaction_scope_test;
create table transaction_scope_test(rowid integer not null auto_increment primary key, value text);
insert into transaction_scope_test(value) values('one'),('two'),('three');");
		}

		var transactionOptions = new TransactionOptions
		{
			IsolationLevel = System.Transactions.IsolationLevel.ReadCommitted,
			Timeout = TransactionManager.MaximumTimeout,
		};
		using (var scope = new TransactionScope(TransactionScopeOption.Required, transactionOptions, TransactionScopeAsyncFlowOption.Enabled))
		{
			using (var connection = new MySqlConnection(connectionString))
			{
				connection.Open();
				connection.Execute("insert into transaction_scope_test(value) values('four'),('five'),('six');");
			}

			using (var connection = new MySqlConnection(connectionString))
			{
				connection.Open();
				connection.Execute("update transaction_scope_test set value = @newValue where rowid = @id", new { newValue = "new value", id = 4 });
			}

			scope.Complete();
		}

		using (var connection = new MySqlConnection(connectionString))
		{
			connection.Open();
			Assert.Equal(new[] { "one", "two", "three", "new value", "five", "six" }, connection.Query<string>(@"select value from transaction_scope_test order by rowid;"));
		}
	}

	[Theory]
	[MemberData(nameof(ConnectionStrings))]
	public void UsingSequentialConnectionsInOneTransactionDoesNotDeadlockWithoutComplete(string connectionString)
	{
		connectionString = AppConfig.ConnectionString + ";" + connectionString;
		using (var connection = new MySqlConnection(connectionString))
		{
			connection.Open();
			connection.Execute(@"drop table if exists transaction_scope_test;
create table transaction_scope_test(rowid integer not null auto_increment primary key, value text);
insert into transaction_scope_test(value) values('one'),('two'),('three');");
		}

		var transactionOptions = new TransactionOptions
		{
			IsolationLevel = System.Transactions.IsolationLevel.ReadCommitted,
			Timeout = TransactionManager.MaximumTimeout,
		};
		using (new TransactionScope(TransactionScopeOption.Required, transactionOptions, TransactionScopeAsyncFlowOption.Enabled))
		{
			using (var connection = new MySqlConnection(connectionString))
			{
				connection.Open();
				connection.Execute("insert into transaction_scope_test(value) values('four'),('five'),('six');");
			}

			using (var connection = new MySqlConnection(connectionString))
			{
				connection.Open();
				connection.Execute("update transaction_scope_test set value = @newValue where rowid = @id", new { newValue = "new value", id = 4 });
			}
		}

		using (var connection = new MySqlConnection(connectionString))
		{
			connection.Open();
			Assert.Equal(new[] { "one", "two", "three" }, connection.Query<string>(@"select value from transaction_scope_test order by rowid;"));
		}
	}

	[Theory]
	[MemberData(nameof(ConnectionStrings))]
	public void UsingSequentialConnectionsInOneTransactionWithoutAutoEnlistDoesNotDeadlock(string connectionString)
	{
		connectionString = AppConfig.ConnectionString + ";AutoEnlist=false;" + connectionString;
		using (var connection = new MySqlConnection(connectionString))
		{
			connection.Open();
			connection.Execute(@"drop table if exists transaction_scope_test;
create table transaction_scope_test(rowid integer not null auto_increment primary key, value text);
insert into transaction_scope_test(value) values('one'),('two'),('three');");
		}

		using (var transaction = new CommittableTransaction())
		{
			using (var connection = new MySqlConnection(connectionString))
			{
				connection.Open();
				connection.EnlistTransaction(transaction);
				connection.Execute("insert into transaction_scope_test(value) values('four'),('five'),('six');");
			}

			using (var connection = new MySqlConnection(connectionString))
			{
				connection.Open();
				connection.EnlistTransaction(transaction);
				connection.Execute("update transaction_scope_test set value = @newValue where rowid = @id", new { newValue = "new value", id = 4 });
			}

			transaction.Commit();
		}

		using (var connection = new MySqlConnection(connectionString))
		{
			connection.Open();
			Assert.Equal(new[] { "one", "two", "three", "new value", "five", "six" }, connection.Query<string>(@"select value from transaction_scope_test order by rowid;"));
		}
	}

	[Theory]
	[MemberData(nameof(ConnectionStrings))]
	public void UsingSequentialConnectionsInOneTransactionWithoutAutoEnlistDoesNotDeadlockWithRollback(string connectionString)
	{
		connectionString = AppConfig.ConnectionString + ";AutoEnlist=false;" + connectionString;
		using (var connection = new MySqlConnection(connectionString))
		{
			connection.Open();
			connection.Execute(@"drop table if exists transaction_scope_test;
create table transaction_scope_test(rowid integer not null auto_increment primary key, value text);
insert into transaction_scope_test(value) values('one'),('two'),('three');");
		}

		using (var transaction = new CommittableTransaction())
		{
			using (var connection = new MySqlConnection(connectionString))
			{
				connection.Open();
				connection.EnlistTransaction(transaction);
				connection.Execute("insert into transaction_scope_test(value) values('four'),('five'),('six');");
			}

			using (var connection = new MySqlConnection(connectionString))
			{
				connection.Open();
				connection.EnlistTransaction(transaction);
				connection.Execute("update transaction_scope_test set value = @newValue where rowid = @id", new { newValue = "new value", id = 4 });
			}

			transaction.Rollback();
		}

		using (var connection = new MySqlConnection(connectionString))
		{
			connection.Open();
			Assert.Equal(new[] { "one", "two", "three" }, connection.Query<string>(@"select value from transaction_scope_test order by rowid;"));
		}
	}

	[Theory]
	[MemberData(nameof(ConnectionStrings))]
	public void UsingSequentialConnectionsInOneTransactionReusesPhysicalConnection(string connectionString)
	{
		connectionString = AppConfig.ConnectionString + ";AutoEnlist=false;" + connectionString;
		using var transaction = new CommittableTransaction();
		using var connection1 = new MySqlConnection(connectionString);
		connection1.Open();
		connection1.EnlistTransaction(transaction);
		var sessionId1 = connection1.ServerThread;

		using var connection2 = new MySqlConnection(connectionString);
		connection2.Open();
		Assert.NotEqual(sessionId1, connection2.ServerThread);

		connection1.Close();
		connection2.EnlistTransaction(transaction);
		Assert.Equal(sessionId1, connection2.ServerThread);
	}

	[Theory]
	[MemberData(nameof(ConnectionStrings))]
	public void ReusingConnectionInOneTransactionDoesNotDeadlock(string connectionString)
	{
		connectionString = AppConfig.ConnectionString + ";" + connectionString;
		using (var connection = new MySqlConnection(connectionString))
		{
			connection.Open();
			connection.Execute(@"drop table if exists transaction_scope_test;
create table transaction_scope_test(rowid integer not null auto_increment primary key, value text);
insert into transaction_scope_test(value) values('one'),('two'),('three');");
		}

		var transactionOptions = new TransactionOptions
		{
			IsolationLevel = System.Transactions.IsolationLevel.ReadCommitted,
			Timeout = TransactionManager.MaximumTimeout,
		};
		using (var scope = new TransactionScope(TransactionScopeOption.Required, transactionOptions, TransactionScopeAsyncFlowOption.Enabled))
		{
			using (var connection = new MySqlConnection(connectionString))
			{
				connection.Open();
				connection.Execute("insert into transaction_scope_test(value) values('four'),('five'),('six');");
				connection.Close();

				connection.Open();
				connection.Execute("update transaction_scope_test set value = @newValue where rowid = @id", new { newValue = "new value", id = 4 });
			}

			scope.Complete();
		}

		using (var connection = new MySqlConnection(connectionString))
		{
			connection.Open();
			Assert.Equal(new[] { "one", "two", "three", "new value", "five", "six" }, connection.Query<string>(@"select value from transaction_scope_test order by rowid;"));
		}
	}

	[Theory]
	[MemberData(nameof(ConnectionStrings))]
	public void ReusingConnectionInOneTransactionDoesNotDeadlockWithoutComplete(string connectionString)
	{
		connectionString = AppConfig.ConnectionString + ";" + connectionString;
		using (var connection = new MySqlConnection(connectionString))
		{
			connection.Open();
			connection.Execute(@"drop table if exists transaction_scope_test;
create table transaction_scope_test(rowid integer not null auto_increment primary key, value text);
insert into transaction_scope_test(value) values('one'),('two'),('three');");
		}

		var transactionOptions = new TransactionOptions
		{
			IsolationLevel = System.Transactions.IsolationLevel.ReadCommitted,
			Timeout = TransactionManager.MaximumTimeout,
		};
		using (new TransactionScope(TransactionScopeOption.Required, transactionOptions, TransactionScopeAsyncFlowOption.Enabled))
		{
			using (var connection = new MySqlConnection(connectionString))
			{
				connection.Open();
				connection.Execute("insert into transaction_scope_test(value) values('four'),('five'),('six');");
				connection.Close();

				connection.Open();
				connection.Execute("update transaction_scope_test set value = @newValue where rowid = @id", new { newValue = "new value", id = 4 });
			}
		}

		using (var connection = new MySqlConnection(connectionString))
		{
			connection.Open();
			Assert.Equal(new[] { "one", "two", "three" }, connection.Query<string>(@"select value from transaction_scope_test order by rowid;"));
		}
	}

	[Theory]
	[MemberData(nameof(ConnectionStrings))]
	public void ReusingConnectionInOneTransactionWithoutAutoEnlistDoesNotDeadlock(string connectionString)
	{
		connectionString = AppConfig.ConnectionString + ";AutoEnlist=false;" + connectionString;
		using (var connection = new MySqlConnection(connectionString))
		{
			connection.Open();
			connection.Execute(@"drop table if exists transaction_scope_test;
create table transaction_scope_test(rowid integer not null auto_increment primary key, value text);
insert into transaction_scope_test(value) values('one'),('two'),('three');");
		}

		using (var transaction = new CommittableTransaction())
		{
			using (var connection = new MySqlConnection(connectionString))
			{
				connection.Open();
				connection.EnlistTransaction(transaction);
				connection.Execute("insert into transaction_scope_test(value) values('four'),('five'),('six');");
				connection.Close();

				connection.Open();
				connection.EnlistTransaction(transaction);
				connection.Execute("update transaction_scope_test set value = @newValue where rowid = @id", new { newValue = "new value", id = 4 });
			}

			transaction.Commit();
		}

		using (var connection = new MySqlConnection(connectionString))
		{
			connection.Open();
			Assert.Equal(new[] { "one", "two", "three", "new value", "five", "six" }, connection.Query<string>(@"select value from transaction_scope_test order by rowid;"));
		}
	}

	[Theory]
	[MemberData(nameof(ConnectionStrings))]
	public void ReusingConnectionInOneTransactionWithoutAutoEnlistDoesNotDeadlockWithRollback(string connectionString)
	{
		connectionString = AppConfig.ConnectionString + ";AutoEnlist=false;" + connectionString;
		using (var connection = new MySqlConnection(connectionString))
		{
			connection.Open();
			connection.Execute(@"drop table if exists transaction_scope_test;
create table transaction_scope_test(rowid integer not null auto_increment primary key, value text);
insert into transaction_scope_test(value) values('one'),('two'),('three');");
		}

		using (var transaction = new CommittableTransaction())
		{
			using (var connection = new MySqlConnection(connectionString))
			{
				connection.Open();
				connection.EnlistTransaction(transaction);
				connection.Execute("insert into transaction_scope_test(value) values('four'),('five'),('six');");
				connection.Close();

				connection.Open();
				connection.EnlistTransaction(transaction);
				connection.Execute("update transaction_scope_test set value = @newValue where rowid = @id", new { newValue = "new value", id = 4 });
			}

			transaction.Rollback();
		}

		using (var connection = new MySqlConnection(connectionString))
		{
			connection.Open();
			Assert.Equal(new[] { "one", "two", "three" }, connection.Query<string>(@"select value from transaction_scope_test order by rowid;"));
		}
	}

	[SkippableTheory(MySqlData = "Different results")]
	[MemberData(nameof(ConnectionStrings))]
	public void ReusingConnectionInOneTransactionReusesPhysicalConnection(string connectionString)
	{
		connectionString = AppConfig.ConnectionString + ";" + connectionString;
		using (var transactionScope = new TransactionScope())
		{
			using (var connection = new MySqlConnection(connectionString))
			{
				connection.Open();
				var sessionId = connection.ServerThread;
				connection.Close();

				connection.Open();
				Assert.Equal(sessionId, connection.ServerThread);
			}
		}
	}

	[Theory]
	[MemberData(nameof(ConnectionStrings))]
	public async Task CommandBehaviorCloseConnection(string connectionString)
	{
		using (var connection = new MySqlConnection(AppConfig.ConnectionString + ";" + connectionString))
		using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
		{
			using (var command1 = new MySqlCommand("SELECT 1"))
			using (var command2 = new MySqlCommand("SELECT 2"))
			{
				command1.Connection = connection;
				command2.Connection = connection;

				await connection.OpenAsync(TestContext.Current.CancellationToken);
				using (var reader = await command1.ExecuteReaderAsync(CommandBehavior.CloseConnection, CancellationToken.None))
				{
					Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
					Assert.Equal(1, reader.GetInt32(0));
					Assert.False(await reader.ReadAsync(TestContext.Current.CancellationToken));
				}

				Assert.Equal(ConnectionState.Closed, connection.State);

				await connection.OpenAsync(TestContext.Current.CancellationToken);
				using (var reader = await command2.ExecuteReaderAsync(CommandBehavior.CloseConnection, CancellationToken.None))
				{
					Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
					Assert.Equal(2, reader.GetInt32(0));
					Assert.False(await reader.ReadAsync(TestContext.Current.CancellationToken));
				}
			}
		}
	}

	[Theory]
	[MemberData(nameof(ConnectionStrings))]
	public async Task CancelExecuteNonQueryAsync(string connectionString)
	{
		using var connection = new MySqlConnection(AppConfig.ConnectionString + ";" + connectionString);
		using var transactionScope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
		await connection.OpenAsync(TestContext.Current.CancellationToken);

		using var command = new MySqlCommand("DO SLEEP(3);", connection);
		using var tokenSource = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
		await command.ExecuteNonQueryAsync(tokenSource.Token);
	}

	[Theory]
	[MemberData(nameof(ConnectionStrings))]
	public void TransactionScopeTimeout(string connectionString)
	{
		connectionString = AppConfig.ConnectionString + ";" + connectionString;

		// System.Transactions aborts the transaction after a number of thread pool timer callbacks, which can take much longer than 2 seconds when the thread pool is busy.
		// It also occasionally never aborts the transaction at all (seen only on .NET 8 in CI), even though a transaction created afterwards times out normally, so start over.
		for (var attempt = 0; attempt < 3; attempt++)
		{
			using var transactionCompleted = new ManualResetEventSlim();
			using var transaction = new TransactionScope(TransactionScopeOption.Required, TimeSpan.FromSeconds(2));
			System.Transactions.Transaction.Current.TransactionCompleted += (_, _) => transactionCompleted.Set();
			if (!transactionCompleted.Wait(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken))
				continue;

			using var connection = new MySqlConnection(connectionString);
			var transactionException = Assert.Throws<TransactionException>(connection.Open);
			Assert.IsType<TimeoutException>(transactionException.InnerException);
			return;
		}

		Assert.Fail("System.Transactions didn't time out the transaction.");
	}

	[SkippableFact(MySqlData = "Multiple simultaneous connections or connections with different connection strings inside the same transaction are not currently supported.")]
	public void CommitTwoTransactions()
	{
		m_database.Connection.Execute(@"drop table if exists transaction_scope_test_1;
			drop table if exists transaction_scope_test_2;
			create table transaction_scope_test_1(value integer not null);
			create table transaction_scope_test_2(value integer not null);");

		using (var transactionScope = new TransactionScope())
		{
			using var conn1 = new MySqlConnection(AppConfig.ConnectionString);
			conn1.Open();
			conn1.Execute("insert into transaction_scope_test_1(value) values(1), (2);");

			using var conn2 = new MySqlConnection(AppConfig.ConnectionString);
			conn2.Open();
			conn2.Execute("insert into transaction_scope_test_2(value) values(3), (4);");

			transactionScope.Complete();
		}

		var values1 = m_database.Connection.Query<int>(@"select value from transaction_scope_test_1 order by value;").ToList();
		var values2 = m_database.Connection.Query<int>(@"select value from transaction_scope_test_2 order by value;").ToList();
		Assert.Equal(new[] { 1, 2 }, values1);
		Assert.Equal(new[] { 3, 4 }, values2);
	}

	[SkippableTheory(MySqlData = "https://bugs.mysql.com/bug.php?id=109476")]
	[MemberData(nameof(ConnectionStrings))]
	public void TransactionScopeNullReference(string connectionString)
	{
		// see https://bugs.mysql.com/bug.php?id=107110
		using var scope = new TransactionScope();
		using var connection = new MySqlConnection($"{AppConfig.ConnectionString};{connectionString}");
		connection.Open();

		using var command = connection.CreateCommand();
		command.CommandText = "SELECT * from INFORMATION_SCHEMA.TABLES LIMIT 1; SELECT SLEEP(5);";
		command.CommandTimeout = 1;
		if (connection.ServerVersion.IndexOf("MariaDB") == -1)
			command.ExecuteNonQuery();
		else
			Assert.Throws<MySqlException>(() => command.ExecuteNonQuery());
	}

	[SkippableFact(MySqlData = "Multiple simultaneous connections or connections with different connection strings inside the same transaction are not currently supported.")]
	public void RollBackTwoTransactions()
	{
		m_database.Connection.Execute(@"drop table if exists transaction_scope_test_1;
			drop table if exists transaction_scope_test_2;
			create table transaction_scope_test_1(value integer not null);
			create table transaction_scope_test_2(value integer not null);");

		using (var transactionScope = new TransactionScope())
		{
			using var conn1 = new MySqlConnection(AppConfig.ConnectionString);
			conn1.Open();
			conn1.Execute("insert into transaction_scope_test_1(value) values(1), (2);");

			using var conn2 = new MySqlConnection(AppConfig.ConnectionString);
			conn2.Open();
			conn2.Execute("insert into transaction_scope_test_2(value) values(3), (4);");
		}

		var values1 = m_database.Connection.Query<int>(@"select value from transaction_scope_test_1 order by value;").ToList();
		var values2 = m_database.Connection.Query<int>(@"select value from transaction_scope_test_2 order by value;").ToList();
		Assert.Equal(new int[0], values1);
		Assert.Equal(new int[0], values2);
	}

	[Fact]
	public void TwoSimultaneousConnectionsThrowsWithNonXaTransactions()
	{
		var connectionString = AppConfig.ConnectionString;
#if !MYSQL_DATA
		connectionString += ";UseXaTransactions=False";
#endif

		using (new TransactionScope())
		{
			using var conn1 = new MySqlConnection(connectionString);
			conn1.Open();

			using var conn2 = new MySqlConnection(connectionString);
			Assert.Throws<NotSupportedException>(() => conn2.Open());
		}
	}

	[Fact]
	public void SimultaneousConnectionsWithTransactionScopeReadCommittedWithNonXaTransactions()
	{
		var connectionString = AppConfig.ConnectionString;
#if !MYSQL_DATA
		connectionString += ";UseXaTransactions=False";
#endif

		// from https://github.com/mysql-net/MySqlConnector/issues/605
		using (var connection = new MySqlConnection(connectionString))
		{
			connection.Open();
			connection.Execute(@"DROP TABLE IF EXISTS orders;
				CREATE TABLE `orders`(
					`id` BIGINT UNSIGNED NOT NULL AUTO_INCREMENT,
					`description` VARCHAR(50),
					PRIMARY KEY (`id`)
				);");
		}

		var task = Task.Run(() => UseTransaction(), TestContext.Current.CancellationToken);
		UseTransaction();
#pragma warning disable xUnit1031 // Do not use blocking task operations in test method
		task.Wait(TestContext.Current.CancellationToken);
#pragma warning restore xUnit1031 // Do not use blocking task operations in test method

		void UseTransaction()
		{
			// This TransactionScope may be overly configured, but let's stick with the one I am actually using
			using (var transactionScope = new TransactionScope(TransactionScopeOption.Required,
				new TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.ReadCommitted },
				TransactionScopeAsyncFlowOption.Enabled))
			{
				using (var connection = new MySqlConnection(connectionString))
				using (var command = connection.CreateCommand())
				{
					command.CommandText = @"SELECT MAX(id) FROM orders FOR UPDATE;";
					connection.Open();
					command.ExecuteScalar();
				}

				using (var connection = new MySqlConnection(connectionString))
				using (var command = connection.CreateCommand())
				{
					command.CommandText = @"INSERT INTO orders (description) VALUES ('blabla'), ('blablabla');";
					connection.Open();
					command.ExecuteNonQuery();
				}

				transactionScope.Complete();
			}
		}
	}

	[Fact]
	public void TwoDifferentConnectionStringsThrowsWithNonXaTransactions()
	{
		var connectionString = AppConfig.ConnectionString;
#if !MYSQL_DATA
		connectionString += ";UseXaTransactions=False";
#endif

		using (new TransactionScope())
		{
			using var conn1 = new MySqlConnection(connectionString);
			conn1.Open();

			using var conn2 = new MySqlConnection(connectionString + ";MaxPoolSize=6");
			Assert.Throws<NotSupportedException>(() => conn2.Open());
		}
	}

#if !MYSQL_DATA
	[Fact]
	public void CannotMixXaAndNonXaTransactions()
	{
		using (new TransactionScope())
		{
			using var conn1 = new MySqlConnection(AppConfig.ConnectionString);
			conn1.Open();

			using var conn2 = new MySqlConnection(AppConfig.ConnectionString + ";UseXaTransactions=False");
			Assert.Throws<NotSupportedException>(() => conn2.Open());
		}
	}

	[Fact]
	public void CannotMixNonXaAndXaTransactions()
	{
		using (new TransactionScope())
		{
			using var conn1 = new MySqlConnection(AppConfig.ConnectionString + ";UseXaTransactions=False");
			conn1.Open();

			using var conn2 = new MySqlConnection(AppConfig.ConnectionString);
			Assert.Throws<NotSupportedException>(() => conn2.Open());
		}
	}

	[Fact]
	public void Bug1348()
	{
		var xid = string.Empty;

		// TransactionAbortedException、MySqlException
		Assert.ThrowsAny<Exception>(() =>
		{
			using (TransactionScope scope = new())
			{
				xid = System.Transactions.Transaction.Current.TransactionInformation.LocalIdentifier;
				using var conn1 = new MySqlConnection(AppConfig.ConnectionString);
				conn1.Open();

				using var conn2 = new MySqlConnection(AppConfig.ConnectionString);
				conn2.Open();

				// Rolling back the second branch transaction early so that it has an exception in the preparation phase
				var command2 = conn2.CreateCommand();
				command2.CommandText = $"XA END '{xid}','2';XA ROLLBACK '{xid}','2'";
				command2.ExecuteNonQuery();

				scope.Complete();
			}
		});

		// Asserts whether the first branch transaction is rolled back
		using var conn = new MySqlConnection(AppConfig.ConnectionString);
		conn.Open();
		var command = conn.CreateCommand();
		command.CommandText = $"XA RECOVER;";
		using var reader = command.ExecuteReader();
		var rollbacked = true;
		while (reader.Read())
		{
			var branchID = reader.GetString(3);
			if (branchID == $"{xid}1")
			{
				rollbacked = false;
				break;
			}
		}

		Assert.True(rollbacked, $"First branch transaction '{xid}1' not rolled back");
	}

	[Theory]
	[MemberData(nameof(ConnectionStrings))]
	public async Task RollBackWhileCommandIsRunning(string connectionString)
	{
		m_database.Connection.Execute(@"drop table if exists transaction_scope_test;
			create table transaction_scope_test(value integer not null);");

		using (var conn = new MySqlConnection(AppConfig.ConnectionString + ";" + connectionString))
		using (var transaction = new CommittableTransaction())
		{
			conn.Open();
			conn.EnlistTransaction(transaction);
			conn.Execute("insert into transaction_scope_test(value) values(1), (2);");

			Task commandTask;
			using (var lockConnection = new MySqlConnection(AppConfig.ConnectionString + ";Pooling=False"))
			{
				lockConnection.Open();
				lockConnection.Execute("do get_lock('transaction_scope_test', 0);");

				// this command runs until 'lockConnection' is closed
				commandTask = conn.ExecuteScalarAsync("select get_lock('transaction_scope_test', 30);");

				// don't query INFORMATION_SCHEMA.PROCESSLIST, which can fail while other tests are running: https://bugs.mysql.com/bug.php?id=121434
				while (!lockConnection.GetSchema("ProcessList").Rows.Cast<DataRow>().Any(x => (long) x["ID"] == conn.ServerThread && x["STATE"] as string == "User lock"))
				{
					Assert.False(commandTask.IsCompleted);
					await Task.Delay(10, TestContext.Current.CancellationToken);
				}

				// unlike a timeout, this calls IEnlistmentNotification.Rollback on this thread, so an escaping exception fails the test instead of ending the process
				transaction.Rollback();
			}

			await Assert.ThrowsAnyAsync<Exception>(() => commandTask);
		}

		// this locking read waits until the server has rolled back the transaction
		Assert.Empty(m_database.Connection.Query<int>("select value from transaction_scope_test for update;"));
	}

	[Theory]
	[MemberData(nameof(ConnectionStrings))]
	public void CommandFailsAfterTransactionTimeout(string connectionString)
	{
		m_database.Connection.Execute(@"drop table if exists transaction_scope_test;
			create table transaction_scope_test(value integer not null);");

		using (var transactionScope = new TransactionScope(TransactionScopeOption.Required, TimeSpan.FromSeconds(1)))
		using (var conn = new MySqlConnection(AppConfig.ConnectionString + ";" + connectionString))
		{
			conn.Open();
			conn.Execute("insert into transaction_scope_test(value) values(1);");

			// wait for the transaction to time out, which rolls it back
			using var completed = new ManualResetEventSlim();
			var transaction = System.Transactions.Transaction.Current;
			transaction.TransactionCompleted += (s, e) => completed.Set();
			Assert.True(completed.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
			Assert.Equal(TransactionStatus.Aborted, transaction.TransactionInformation.Status);

			// this statement must not be executed (and committed) outside the transaction
			Assert.Throws<InvalidOperationException>(() => conn.Execute("insert into transaction_scope_test(value) values(2);"));
		}

		Assert.Empty(m_database.Connection.Query<int>("select value from transaction_scope_test;"));
	}

	[Fact]
	public void ConnectionOpenedCallbackAutoEnlistInTransaction()
	{
		var connectionOpenedCallbackCount = 0;
		var connectionOpenedConditions = MySqlConnectionOpenedConditions.None;
		using var dataSource = new MySqlDataSourceBuilder(AppConfig.ConnectionString)
			.UseConnectionOpenedCallback((ctx, token) =>
			{
				connectionOpenedCallbackCount++;
				connectionOpenedConditions = ctx.Conditions;
				return default;
			})
			.Build();

		using (var transactionScope = new TransactionScope())
		{
			using (var conn = dataSource.OpenConnection())
			{
				Assert.Equal(1, connectionOpenedCallbackCount);
				Assert.Equal(MySqlConnectionOpenedConditions.New, connectionOpenedConditions);
			}

			using (var conn = dataSource.OpenConnection())
			{
				Assert.Equal(2, connectionOpenedCallbackCount);
				Assert.Equal(MySqlConnectionOpenedConditions.None, connectionOpenedConditions);
			}

			transactionScope.Complete();
		}
	}
#endif

	private readonly DatabaseFixture m_database;
}
