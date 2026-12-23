using System.Transactions;

namespace MySqlConnector.Tests;

public sealed class EnlistedTransactionTests : IDisposable
{
	public EnlistedTransactionTests()
	{
		m_server = new();
		m_server.Start();
	}

	public void Dispose() => m_server.Stop();

	[Theory]
	[InlineData(false, false)]
	[InlineData(false, true)]
	[InlineData(true, false)]
	[InlineData(true, true)]
	public void RollbackAfterConnectionWasLost(bool useXaTransactions, bool closeConnection)
	{
		using var transaction = new CommittableTransaction();
		using var connection = OpenEnlistedConnection(useXaTransactions, transaction);
		using (var command = new MySqlCommand("select disconnect", connection))
			Assert.Throws<MySqlEndOfStreamException>(() => command.ExecuteNonQuery());
		Assert.Equal(ConnectionState.Broken, connection.State);
		if (closeConnection)
			connection.Close();

		transaction.Rollback();

		// the failed session must not be reused
		connection.Close();
		using var connection2 = new MySqlConnection(connection.ConnectionString);
		connection2.Open();
		using var command2 = new MySqlCommand("SELECT 1", connection2);
		Assert.Equal(1, command2.ExecuteScalar());
	}

	[Theory]
	[InlineData(false, false)]
	[InlineData(false, true)]
	[InlineData(true, false)]
	[InlineData(true, true)]
	public void RollbackWhenConnectionIsLost(bool useXaTransactions, bool closeConnection)
	{
		using var transaction = new CommittableTransaction();
		using var connection = OpenEnlistedConnection(useXaTransactions, transaction);
		if (closeConnection)
			connection.Close();
		m_server.Stop();

		transaction.Rollback();
	}

	[Fact]
	public void RollbackPreparedXaTransactionWhenConnectionIsLost()
	{
		using var transaction = new CommittableTransaction();
		using var connection = OpenEnlistedConnection(useXaTransactions: true, transaction);
		transaction.EnlistVolatile(new ForceRollbackEnlistment(m_server.Stop), EnlistmentOptions.None);

		// the prepared transaction still exists on the server, so the failure must be reported
		Assert.Throws<MySqlException>(transaction.Commit);
		Assert.Contains(m_server.ReceivedCommands, x => x.StartsWith("Query XA PREPARE", StringComparison.Ordinal));
	}

	private sealed class ForceRollbackEnlistment(Action onPrepare) : IEnlistmentNotification
	{
		public void Prepare(PreparingEnlistment preparingEnlistment)
		{
			onPrepare();
			preparingEnlistment.ForceRollback();
		}

		public void Commit(Enlistment enlistment) => enlistment.Done();
		public void Rollback(Enlistment enlistment) => enlistment.Done();
		public void InDoubt(Enlistment enlistment) => enlistment.Done();
	}

	private MySqlConnection OpenEnlistedConnection(bool useXaTransactions, Transaction transaction)
	{
		var csb = new MySqlConnectionStringBuilder
		{
			Server = "127.0.0.1",
			Port = (uint) m_server.Port,
			UseXaTransactions = useXaTransactions,
		};
		var connection = new MySqlConnection(csb.ConnectionString);
		connection.Open();
		connection.EnlistTransaction(transaction);
		return connection;
	}

	private readonly FakeMySqlServer m_server;
}
