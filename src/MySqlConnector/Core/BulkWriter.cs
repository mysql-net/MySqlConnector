using System.Globalization;
using System.Text;
using MySqlConnector.Protocol;
using MySqlConnector.Protocol.Payloads;
using MySqlConnector.Protocol.Serialization;
using MySqlConnector.Utilities;

namespace MySqlConnector.Core;

/// <summary>Owns the prepared statement and reusable batch storage for a MariaDB bulk insert or update.</summary>
internal sealed class BulkWriter : IDisposable
{
	public BulkWriter(MySqlConnection connection, string tableName, MySqlTransaction? transaction, bool isUpdate)
	{
		ArgumentNullException.ThrowIfNull(connection);
		m_table = QuoteIdentifier(tableName);
		if (isUpdate)
			m_keys = [];
		m_connection = connection;
		m_command = new MySqlCommand(null, connection, transaction);
	}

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

	public int CommandTimeout
	{
		get => m_command.CommandTimeout;
		set
		{
			VerifyIdle();
			m_command.CommandTimeout = value;
		}
	}

	public MySqlTransaction? Transaction
	{
		get => m_command.Transaction;
		set
		{
			VerifyIdle();
			m_command.Transaction = value;
		}
	}

	public void AddColumn(string name, MySqlDbType type, bool isKey = false)
	{
		VerifyConfigurable();
		if (ParameterCount == ushort.MaxValue)
			throw new InvalidOperationException("Too many parameters for a prepared statement.");
		var identifier = QuoteIdentifier(name);
		if (ContainsName(m_columns, identifier) || (m_keys is not null && ContainsName(m_keys, identifier)))
			throw new ArgumentException($"Duplicate column {identifier}.", nameof(name));
		(isKey ? m_keys! : m_columns).Add((identifier, BulkCommandBuffer.NormalizeType(type)));
	}

	private static bool ContainsName(List<(string Name, MySqlDbType Type)> columns, string name)
	{
		foreach (var column in columns)
		{
			if (string.Equals(column.Name, name, StringComparison.OrdinalIgnoreCase))
				return true;
		}
		return false;
	}

	public void RequireNotNull(string name)
	{
		VerifyConfigurable();
		(m_notNullColumns ??= []).Add(QuoteIdentifier(name));
	}

	public void Prepare() => PrepareAsync(IOBehavior.Synchronous, default).GetAwaiter().GetResult();

	public Task PrepareAsync(CancellationToken cancellationToken = default) =>
		PrepareAsync(m_connection.AsyncIOBehavior, cancellationToken);

	public MariaDbBulkBatch GetBatch(int capacity)
	{
		VerifyIdle();
		if (capacity <= 0)
			throw new ArgumentOutOfRangeException(nameof(capacity));
		if (m_buffer is null)
			throw new InvalidOperationException("Call Prepare or PrepareAsync before getting a batch.");

		m_buffer.Reset(capacity);
		m_buffer.ActiveBatch = ++m_nextBatch;
		return new MariaDbBulkBatch(m_buffer, m_nextBatch);
	}

	public void Dispose()
	{
		if (Interlocked.Exchange(ref m_state, Disposed) == Idle)
			ReleaseResources();
	}

	private void ReleaseResources()
	{
		if (m_buffer is { } buffer)
		{
			buffer.ActiveBatch = 0;
			buffer.Dispose();
		}
		m_buffer = null;
		m_command.Dispose();
	}

	internal async ValueTask<long> SendAsync(long id, bool useAsync, CancellationToken cancellationToken)
	{
		if (m_buffer is not { } buffer || buffer.ActiveBatch != id)
			throw new InvalidOperationException("The batch is no longer active.");
		BeginOperation();
		try
		{
			buffer.Complete();
			buffer.ActiveBatch = 0;
			cancellationToken.ThrowIfCancellationRequested();
			if (buffer.RowCount == 0)
				return 0;
			var session = m_connection.Session;
			var ioBehavior = useAsync ? m_connection.AsyncIOBehavior : IOBehavior.Synchronous;
			using var activity = session.StartActivity(ActivitySourceHelper.ExecuteActivityName, m_command.CommandText, operationName: m_keys is null ? "INSERT" : "UPDATE", batchSize: buffer.RowCount);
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
						throw new InvalidOperationException("The prepared statement is no longer valid for this session or database. Create a new bulk writer.");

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
			throw new InvalidOperationException("Add at least one column before preparing the bulk statement.");
		if (m_keys is { Count: 0 })
			throw new InvalidOperationException("Add at least one key before preparing the update.");
		var session = m_connection.Session;
		if (!session.SupportsBulkOperations || m_connection.IgnorePrepare)
			throw new NotSupportedException("MariaDB bulk operations require MARIADB_CLIENT_STMT_BULK_OPERATIONS and IgnorePrepare=false.");

		BeginOperation();
		try
		{
			if (session.BulkMaxAllowedPacket is not int maxPacket)
			{
				m_command.CommandText = "SELECT @@max_allowed_packet";
				maxPacket = Convert.ToInt32(await m_command.ExecuteScalarAsync(ioBehavior, cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
				session.BulkMaxAllowedPacket = maxPacket;
			}
			var types = new MySqlDbType[ParameterCount];
			m_command.CommandText = BuildSql(types);
			await m_command.PrepareAsync(ioBehavior, cancellationToken).ConfigureAwait(false);
			m_prepared = session.TryGetPreparedStatement(m_command.CommandText);
			if (m_prepared?.Statements.Count != 1 || m_prepared.Statements[0].Parameters?.Length != types.Length)
				throw new InvalidOperationException("The prepared parameter count does not match the bulk statement.");
			m_buffer = new BulkCommandBuffer(m_prepared.Statements[0].StatementId, types, Math.Min(m_bufferSize, maxPacket), m_connection.DateTimeKind, keyCount: m_keys?.Count ?? 0) { Writer = this };
		}
		finally
		{
			EndOperation();
		}
	}

	private int ParameterCount => m_columns.Count + (m_keys?.Count ?? 0);

	// Generate the SQL and its binary parameter layout together, with SET values before WHERE keys.
	private string BuildSql(MySqlDbType[] types)
	{
		var sql = m_keys is null ?
			new StringBuilder("INSERT INTO ").Append(m_table).Append(" (") :
			new StringBuilder("UPDATE ").Append(m_table).Append(" SET ");
		for (var i = 0; i < m_columns.Count; i++)
		{
			if (i != 0)
				sql.Append(',');
			sql.Append(m_columns[i].Name);
			if (m_keys is not null)
				sql.Append("=?");
			types[i] = m_columns[i].Type;
		}

		if (m_keys is null)
		{
			sql.Append(") VALUES (?");
			for (var i = 1; i < types.Length; i++)
				sql.Append(",?");
			sql.Append(')');
		}
		else
		{
			for (var i = 0; i < m_keys.Count; i++)
			{
				sql.Append(i == 0 ? " WHERE " : " AND ").Append(m_keys[i].Name).Append("=?");
				types[m_columns.Count + i] = m_keys[i].Type;
			}
			if (m_notNullColumns is not null)
			{
				foreach (var column in m_notNullColumns)
					sql.Append(" AND ").Append(column).Append(" IS NOT NULL");
			}
		}
		return sql.ToString();
	}

	private void BeginOperation() => VerifyState(Interlocked.CompareExchange(ref m_state, Busy, Idle));

	private void EndOperation()
	{
		// Either the operation or Dispose returns the pooled buffer, never both.
		if (Interlocked.CompareExchange(ref m_state, Idle, Busy) == Disposed)
			ReleaseResources();
	}

	private void VerifyState(int state)
	{
		if (state == Disposed)
			throw new ObjectDisposedException(m_keys is null ? nameof(MariaDbBulkInsert) : nameof(MariaDbBulkUpdate));
		if (state == Busy)
			throw new InvalidOperationException("Wait for the current operation to complete.");
	}

	private void VerifyIdle()
	{
		VerifyState(Volatile.Read(ref m_state));
		if (m_buffer is { ActiveBatch: not 0 })
			throw new InvalidOperationException("Finish or dispose the current batch first.");
	}

	private void VerifyConfigurable()
	{
		VerifyIdle();
		if (m_buffer is not null)
			throw new InvalidOperationException("The bulk statement has already been prepared.");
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

	// Null selects INSERT. An UPDATE must have at least one key by the time it is prepared.
	private readonly List<(string Name, MySqlDbType Type)>? m_keys;
	private List<string>? m_notNullColumns;
	private int m_bufferSize = 4 * 1024 * 1024;
	private PreparedStatements? m_prepared;
	private BulkCommandBuffer? m_buffer;
	private long m_nextBatch;
	private const int Idle = 0;
	private const int Busy = 1;
	private const int Disposed = 2;
	private int m_state;
}
