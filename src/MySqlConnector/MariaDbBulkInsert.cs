using MySqlConnector.Core;

namespace MySqlConnector;

/// <summary>
/// Prepares one INSERT and sends typed rows using MariaDB's COM_STMT_BULK_EXECUTE protocol.
/// The connection and optional transaction belong to the caller.
/// </summary>
/// <remarks>
/// Add columns in write order and call <see cref="PrepareAsync(CancellationToken)"/> once. Use one batch
/// at a time. This class and its batches are not thread-safe. Use a transaction for atomicity across packets.
/// The buffer holds the entire batch until Send or SendAsync, up to 1,000,000,000 bytes including the
/// initial packet header. Reuse the writer with bounded batch sizes.
/// </remarks>
/// <example>
/// <code>
/// using var insert = new MariaDbBulkInsert(connection, "ticks");
/// insert.AddColumn("id", MySqlDbType.Int32);
/// insert.AddColumn("price", MySqlDbType.Double);
/// await insert.PrepareAsync(cancellationToken);
/// using var batch = insert.GetBatch(2);
/// batch.WriteInt32(1);
/// batch.WriteDouble(11.25);
/// batch.WriteInt32(2);
/// batch.WriteDouble(12.50);
/// long rows = await batch.SendAsync(cancellationToken);
/// </code>
/// </example>
public sealed class MariaDbBulkInsert : IDisposable
#if NETCOREAPP3_0_OR_GREATER || NETSTANDARD2_1_OR_GREATER
	, IAsyncDisposable
#endif
{
	/// <summary>Creates a writer for an unquoted table name in the current database.</summary>
	public MariaDbBulkInsert(MySqlConnection connection, string tableName, MySqlTransaction? transaction = null) =>
		m_writer = new BulkWriter(connection, tableName, transaction, isUpdate: false);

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

	/// <summary>Adds an unquoted column name and the type of the values that the caller will write.</summary>
	public void AddColumn(string name, MySqlDbType type) => m_writer.AddColumn(name, type);

	/// <summary>Prepares the INSERT on the open connection.</summary>
	public void Prepare() => m_writer.Prepare();

	/// <summary>Prepares the INSERT on the open connection.</summary>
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
