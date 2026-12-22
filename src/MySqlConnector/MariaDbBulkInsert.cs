using System.Globalization;
using System.Text;
using MySqlConnector.Core;
using MySqlConnector.Protocol;
using MySqlConnector.Protocol.Payloads;
using MySqlConnector.Protocol.Serialization;
using MySqlConnector.Utilities;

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
	public MariaDbBulkInsert(MySqlConnection connection, string tableName, MySqlTransaction? transaction = null)
	{
		ArgumentNullException.ThrowIfNull(connection);
		m_table = QuoteIdentifier(tableName);
		m_connection = connection;
		m_command = new MySqlCommand(null, connection, transaction);
	}

	/// <summary>Maximum command payload in bytes. The session's max_allowed_packet can lower this limit.</summary>
	public int BufferSize
	{
		get => m_bufferSize;
		set
		{
			VerifyConfigurable();
			if (value <= 0 || value >= ProtocolUtility.MaxPacketSize)
				throw new ArgumentOutOfRangeException(nameof(value));
			m_bufferSize = value;
		}
	}

	/// <summary>Timeout in seconds for each database command. Zero disables the timeout.</summary>
	public int CommandTimeout
	{
		get => m_command.CommandTimeout;
		set
		{
			VerifyIdle();
			m_command.CommandTimeout = value;
		}
	}

	/// <summary>Adds an unquoted column name and the type of the values that the caller will write.</summary>
	public void AddColumn(string name, MySqlDbType type)
	{
		VerifyConfigurable();
		if (m_columns.Count == ushort.MaxValue)
			throw new InvalidOperationException("Too many parameters for a prepared statement.");
		var identifier = QuoteIdentifier(name);
		if (m_columns.Exists(column => string.Equals(column.Name, identifier, StringComparison.OrdinalIgnoreCase)))
			throw new ArgumentException($"Duplicate column {identifier}.", nameof(name));
		m_columns.Add((identifier, BulkInsertBuffer.NormalizeType(type)));
	}

	/// <summary>Prepares the INSERT on the open connection.</summary>
	public void Prepare() => PrepareAsync(IOBehavior.Synchronous, default).GetAwaiter().GetResult();

	/// <summary>Prepares the INSERT on the open connection.</summary>
	public Task PrepareAsync(CancellationToken cancellationToken = default) =>
		PrepareAsync(m_connection.AsyncIOBehavior, cancellationToken);

	/// <summary>Starts a batch of at most <paramref name="capacity"/> rows. Dispose an unsent batch to discard it.</summary>
	public MariaDbBulkBatch GetBatch(int capacity)
	{
		VerifyIdle();
		if (capacity <= 0)
			throw new ArgumentOutOfRangeException(nameof(capacity));
		if (m_buffer is null)
			throw new InvalidOperationException("Call Prepare or PrepareAsync before getting a batch.");

		m_buffer.Reset(capacity);
		m_activeBatch = ++m_nextBatch;
		return new MariaDbBulkBatch(this, m_activeBatch);
	}

	/// <summary>Discards unsent rows and releases the rented buffer. The connection retains its prepared statement cache.</summary>
	/// <remarks>
	/// If a prepare or send is in progress, cleanup is deferred until it finishes. Disposal does not cancel it.
	/// Await the operation before reusing the connection.
	/// </remarks>
	public void Dispose()
	{
		if (Interlocked.Exchange(ref m_state, Disposed) == Idle)
			ReleaseResources();
	}

	private void ReleaseResources()
	{
		m_activeBatch = 0;
		m_buffer?.Dispose();
		m_buffer = null;
		m_command.Dispose();
	}

	/// <inheritdoc cref="Dispose"/>
	public ValueTask DisposeAsync()
	{
		Dispose();
		return default;
	}

	internal BulkInsertBuffer GetBuffer(long id) =>
		m_activeBatch == id ? m_buffer! : throw new InvalidOperationException("The batch is no longer active.");

	internal void Discard(long id)
	{
		if (m_activeBatch == id)
			m_activeBatch = 0;
	}

	internal async ValueTask<long> SendAsync(long id, bool useAsync, CancellationToken cancellationToken)
	{
		var buffer = GetBuffer(id);
		BeginOperation();
		try
		{
			buffer.Complete();
			m_activeBatch = 0;
			cancellationToken.ThrowIfCancellationRequested();
			if (buffer.RowCount == 0)
				return 0;
			var session = m_connection.Session;
			var ioBehavior = useAsync ? m_connection.AsyncIOBehavior : IOBehavior.Synchronous;
			using var activity = session.StartActivity(ActivitySourceHelper.ExecuteActivityName, m_command.CommandText, operationName: "INSERT", batchSize: buffer.RowCount);
			var cancellable = (ICancellableCommand) m_command;
			try
			{
				long affected = 0;
				for (var i = 0; i < buffer.PacketCount; i++)
				{
					// A warning handler can change the transaction or connection between packets.
					cancellationToken.ThrowIfCancellationRequested();
					if (!m_command.IsValid(out var exception))
						throw exception;
					if (m_connection.Session != session || session.TryGetPreparedStatement(m_command.CommandText) != m_prepared)
						throw new InvalidOperationException("The prepared statement is no longer valid for this session or database. Create a new bulk insert.");

					var hasWarnings = false;
					session.StartQuerying(cancellable);
					try
					{
						m_command.BeginCommandTimeout();
						using var registration = cancellable.RegisterCancel(cancellationToken);
						cancellationToken.ThrowIfCancellationRequested();
						await session.SendPacketAsync(buffer.GetPacket(i), ioBehavior).ConfigureAwait(false);
						var reply = await session.ReceiveReplyAsync(ioBehavior, CancellationToken.None).ConfigureAwait(false);
						var (rows, warnings) = ReadResponse(reply, session);
						hasWarnings = warnings != 0;
						affected = checked(affected + (long) rows);
					}
					finally
					{
						cancellable.SetTimeout(Constants.InfiniteTimeout);
						session.SetTimeout(Constants.InfiniteTimeout);
						m_connection.FinishQuerying(hasWarnings);
					}
				}
				return affected;
			}
			catch (Exception ex)
			{
				if (activity is { IsAllDataRequested: true })
					activity.SetException(ex);
				if (ex is MySqlException { ErrorCode: MySqlErrorCode.QueryInterrupted } interrupted)
				{
					if (cancellationToken.IsCancellationRequested)
						throw new OperationCanceledException(ex.Message, ex, cancellationToken);
					if (cancellable.IsTimedOut)
						throw MySqlException.CreateForTimeout(interrupted);
				}
				throw;
			}
		}
		finally
		{
			EndOperation();
		}
	}

	private static (ulong Rows, int Warnings) ReadResponse(PayloadData payload, ServerSession session)
	{
		try
		{
			var reader = new ByteArrayReader(payload.Span);
			var (rows, _, status, warnings) = OkPayload.ReadHeader(ref reader, session);
			if ((status & ServerStatus.MoreResultsExist) != 0)
				throw new FormatException("Unexpected result set from COM_STMT_BULK_EXECUTE.");
			return (rows, warnings);
		}
		catch (Exception ex)
		{
			session.SetFailed(ex);
			throw;
		}
	}

	private async Task PrepareAsync(IOBehavior ioBehavior, CancellationToken cancellationToken)
	{
		VerifyConfigurable();
		cancellationToken.ThrowIfCancellationRequested();
		if (m_columns.Count == 0)
			throw new InvalidOperationException("Add at least one column before preparing the insert.");
		var session = m_connection.Session;
		if (!session.SupportsBulkOperations || m_connection.IgnorePrepare)
			throw new NotSupportedException("MariaDB bulk inserts require MARIADB_CLIENT_STMT_BULK_OPERATIONS and IgnorePrepare=false.");

		BeginOperation();
		try
		{
			if (session.BulkMaxAllowedPacket is not int maxPacket)
			{
				m_command.CommandText = "SELECT @@max_allowed_packet";
				maxPacket = Convert.ToInt32(await m_command.ExecuteScalarAsync(ioBehavior, cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
				session.BulkMaxAllowedPacket = maxPacket;
			}
			var sql = new StringBuilder("INSERT INTO ").Append(m_table).Append(" (");
			var types = new MySqlDbType[m_columns.Count];
			for (var i = 0; i < m_columns.Count; i++)
			{
				if (i != 0)
					sql.Append(',');
				sql.Append(m_columns[i].Name);
				types[i] = m_columns[i].Type;
			}
			sql.Append(") VALUES (?");
			for (var i = 1; i < types.Length; i++)
				sql.Append(",?");
			m_command.CommandText = sql.Append(')').ToString();
			await m_command.PrepareAsync(ioBehavior, cancellationToken).ConfigureAwait(false);
			m_prepared = session.TryGetPreparedStatement(m_command.CommandText);
			if (m_prepared?.Statements.Count != 1 || m_prepared.Statements[0].Parameters?.Length != types.Length)
				throw new InvalidOperationException("The prepared parameter count does not match the bulk insert columns.");
			m_buffer = new BulkInsertBuffer(m_prepared.Statements[0].StatementId, types, Math.Min(m_bufferSize, maxPacket), m_connection.DateTimeKind);
		}
		finally
		{
			EndOperation();
		}
	}

	private void BeginOperation() => VerifyState(Interlocked.CompareExchange(ref m_state, Busy, Idle));

	private void EndOperation()
	{
		// Either the operation or Dispose returns the pooled buffer, never both.
		if (Interlocked.CompareExchange(ref m_state, Idle, Busy) == Disposed)
			ReleaseResources();
	}

	private static void VerifyState(int state)
	{
		if (state == Disposed)
			throw new ObjectDisposedException(nameof(MariaDbBulkInsert));
		if (state == Busy)
			throw new InvalidOperationException("Wait for the current operation to complete.");
	}

	private void VerifyIdle()
	{
		VerifyState(Volatile.Read(ref m_state));
		if (m_activeBatch != 0)
			throw new InvalidOperationException("Finish or dispose the current batch first.");
	}

	private void VerifyConfigurable()
	{
		VerifyIdle();
		if (m_buffer is not null)
			throw new InvalidOperationException("The insert has already been prepared.");
	}

	private static string QuoteIdentifier(string name)
	{
		if (string.IsNullOrWhiteSpace(name) || name.IndexOf('\0') >= 0)
			throw new ArgumentException("Expected a non-empty SQL identifier without NUL characters.", nameof(name));
		return "`" + name.Replace("`", "``") + "`";
	}

	private readonly MySqlConnection m_connection;
	private readonly MySqlCommand m_command;
	private readonly string m_table;
	private readonly List<(string Name, MySqlDbType Type)> m_columns = [];
	private int m_bufferSize = 4 * 1024 * 1024;
	private PreparedStatements? m_prepared;
	private BulkInsertBuffer? m_buffer;
	private long m_nextBatch;
	private long m_activeBatch;
	private const int Idle = 0;
	private const int Busy = 1;
	private const int Disposed = 2;
	private int m_state;
}
