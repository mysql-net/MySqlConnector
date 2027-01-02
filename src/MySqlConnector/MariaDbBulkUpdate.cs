using MySqlConnector.Core;

namespace MySqlConnector;

/// <summary>
/// Prepares one UPDATE and sends typed rows using MariaDB's COM_STMT_BULK_EXECUTE protocol.
/// The connection and optional transaction belong to the caller.
/// </summary>
/// <remarks>
/// Add at least one column and one key, then call <see cref="PrepareAsync(CancellationToken)"/> once.
/// For each row, write all update values in column order followed by all key values in key order.
/// Use <see cref="MariaDbBulkBatch.WriteIgnore"/> to leave an update column unchanged for one row.
/// Every row matching all keys is updated. Use a primary or unique key to target a single row.
/// Missing rows are never inserted. Send returns the number of matched rows by default, or the number
/// of changed rows if <see cref="MySqlConnectionStringBuilder.UseAffectedRows"/> is enabled.
/// <para>Use one batch at a time. This class and its batches are not thread-safe. Use a transaction for
/// atomicity across packets. The buffer holds the entire batch until Send or SendAsync, up to 1,000,000,000
/// bytes including the initial packet header. Reuse the writer with bounded batch sizes.</para>
/// </remarks>
/// <example>
/// <code>
/// using var update = new MariaDbBulkUpdate(connection, "ticks");
/// update.AddColumn("price", MySqlDbType.Double);
/// update.AddColumn("volume", MySqlDbType.Int32);
/// update.AddKey("id", MySqlDbType.Int64);
/// await update.PrepareAsync(cancellationToken);
/// using var batch = update.GetBatch(1);
/// batch.WriteDouble(11.25);
/// batch.WriteIgnore(); // Keep the existing volume.
/// batch.WriteInt64(42);
/// long rows = await batch.SendAsync(cancellationToken);
/// </code>
/// </example>
public sealed class MariaDbBulkUpdate : IDisposable
#if NETCOREAPP3_0_OR_GREATER || NETSTANDARD2_1_OR_GREATER
	, IAsyncDisposable
#endif
{
	/// <summary>Creates a writer for an unquoted table name in the current database.</summary>
	public MariaDbBulkUpdate(MySqlConnection connection, string tableName, MySqlTransaction? transaction = null) =>
		m_writer = new BulkWriter(connection, tableName, transaction, isUpdate: true);

	/// <summary>Maximum command payload in bytes. The session's max_allowed_packet can lower this limit.</summary>
	public int BufferSize
	{
		get => m_writer.BufferSize;
		set => m_writer.BufferSize = value;
	}

	/// <summary>Timeout in seconds for each database command. Zero disables the timeout.</summary>
	public int CommandTimeout
	{
		get => m_writer.CommandTimeout;
		set => m_writer.CommandTimeout = value;
	}

	/// <summary>The caller-owned transaction for the next batch. It can be changed between batches.</summary>
	public MySqlTransaction? Transaction
	{
		get => m_writer.Transaction;
		set => m_writer.Transaction = value;
	}

	/// <summary>Adds a column to SET. Supply an unquoted column name and its value type.</summary>
	public void AddColumn(string name, MySqlDbType type) => m_writer.AddColumn(name, type);

	/// <summary>Adds an unquoted column to the WHERE clause. Multiple keys are matched with AND.</summary>
	/// <remarks>Each key requires a non-null value. A column cannot be both an update column and a key.</remarks>
	public void AddKey(string name, MySqlDbType type) => m_writer.AddColumn(name, type, isKey: true);

	/// <summary>Match only rows where the named column already has a non-null value.</summary>
	/// <remarks>Supply an unquoted column name before preparing. This condition takes no batch value.</remarks>
	public void RequireNotNull(string name) => m_writer.RequireNotNull(name);

	/// <summary>Prepares the UPDATE on the open connection.</summary>
	public void Prepare() => m_writer.Prepare();

	/// <summary>Prepares the UPDATE on the open connection.</summary>
	public Task PrepareAsync(CancellationToken cancellationToken = default) => m_writer.PrepareAsync(cancellationToken);

	/// <summary>Starts a batch of at most <paramref name="capacity"/> rows. Dispose an unsent batch to discard it.</summary>
	public MariaDbBulkBatch GetBatch(int capacity) => m_writer.GetBatch(capacity);

	/// <summary>Discards unsent rows and releases the rented buffer. The connection retains its prepared statement cache.</summary>
	/// <remarks>
	/// If a prepare or send is in progress, cleanup is deferred until it finishes. Disposal does not cancel it.
	/// Await the operation before reusing the connection.
	/// </remarks>
	public void Dispose() => m_writer.Dispose();

	/// <inheritdoc cref="Dispose"/>
	public ValueTask DisposeAsync()
	{
		Dispose();
		return default;
	}

	private readonly BulkWriter m_writer;
}
