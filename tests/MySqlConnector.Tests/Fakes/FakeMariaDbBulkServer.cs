#nullable enable

using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MySqlConnector.Protocol;

namespace MySqlConnector.Tests.Fakes;

// A fake MariaDB server that negotiates bulk operations, prepares any statement, and records the COM_STMT_BULK_EXECUTE commands it receives.
internal sealed class FakeMariaDbBulkServer
{
	public FakeMariaDbBulkServer()
	{
		m_server = new() { ServerVersion = "11.4.0-MariaDB", HandshakeHandler = HandshakeAsync };
		m_server.AddCommandHandler(CommandKind.StatementPrepare, PrepareAsync);
		m_server.AddCommandHandler(CommandKind.StatementBulkExecute, BulkExecuteAsync);
		m_server.AddQueryHandler(@"^SELECT @@max_allowed_packet$", (connection, _, token) =>
		{
			if (BulkMaxAllowedPacket is not int maxAllowedPacket)
				return connection.SendAsync(ServerPayload.Error("Unhandled query"), token);
			var column = ServerPayload.ColumnDefinition("_", ColumnType.Long, ColumnFlags.NotNull | ColumnFlags.Binary);
			return connection.SendAsync(ServerPayload.ResultSet([column], [[maxAllowedPacket.ToString(CultureInfo.InvariantCulture)]]), token);
		});
		m_server.AddQueryHandler(@"^SHOW WARNINGS;$", (connection, _, token) =>
			connection.SendAsync(WarnBulkPacket > 0 ? ServerPayload.Ok() : ServerPayload.Error("Unhandled query"), token));
	}

	// The value of @@max_allowed_packet; when null, the server doesn't offer bulk operations.
	public int? BulkMaxAllowedPacket { get; set; }

	// Whether the client asked for bulk operations in its handshake response.
	public bool BulkNegotiated { get; private set; }

	public string? PreparedSql { get; private set; }

	public ConcurrentQueue<byte[]> BulkPackets { get; } = new();

	// The one-based number of the bulk command that fails, or is answered with a warning.
	public int FailBulkPacket { get; set; }
	public int WarnBulkPacket { get; set; }

	// When set, the first bulk command completes this and is answered once the client cancels it.
	public TaskCompletionSource<bool>? WaitForBulkCancellation { get; set; }

	public int Port => m_server.Port;
	public IReadOnlyList<string> ReceivedCommands => m_server.ReceivedCommands;

	public void Start() => m_server.Start();
	public void Stop() => m_server.Stop();
	public void ClearReceivedCommands() => m_server.ClearReceivedCommands();

	// Answers 'query' with one integer, after a delay.
	public void AddDelayedQuery(string query, int value, TimeSpan delay) =>
		m_server.AddQueryHandler($"^{Regex.Escape(query)}$", async (connection, _, token) =>
		{
			await Task.Delay(delay, token);
			var column = ServerPayload.ColumnDefinition("_", ColumnType.Long, ColumnFlags.NotNull | ColumnFlags.Binary);
			await connection.SendAsync(ServerPayload.ResultSet([column], [[value.ToString(CultureInfo.InvariantCulture)]]), token);
		});

	private async Task HandshakeAsync(FakeMySqlServerConnection connection, CancellationToken token)
	{
		var offersBulk = BulkMaxAllowedPacket.HasValue;
		await connection.SendAsync(connection.CreateInitialHandshake(mariaDbCapabilities: offersBulk ? StatementBulkOperations : 0), token);
		var response = await connection.ReadHandshakeResponseAsync(token);

		// the client sends its MariaDB capabilities in the last four of the 23 reserved bytes
		if (offersBulk)
			BulkNegotiated = (response[28] & StatementBulkOperations) != 0;
		await connection.SendAsync(ServerPayload.Ok(), token);
	}

	private async Task PrepareAsync(FakeMySqlServerConnection connection, CancellationToken token)
	{
		if (!BulkNegotiated)
		{
			await connection.SendAsync(ServerPayload.Error(), token);
			return;
		}

		var sql = Encoding.UTF8.GetString(connection.Command, 1, connection.Command.Length - 1);
		PreparedSql = sql;
		var parameterCount = sql.Count(static x => x == '?');
		await connection.SendAsync(ServerPayload.Create(writer =>
		{
			writer.Write((byte) 0);
			writer.Write(0x12345678); // statement ID
			writer.Write((ushort) 0); // column count
			writer.Write((ushort) parameterCount);
			writer.Write((byte) 0); // filler
			writer.Write((ushort) 0); // warning count
		}), token);
		for (var i = 0; i < parameterCount; i++)
			await connection.SendAsync(ServerPayload.ColumnDefinition("?", ColumnType.Null, flags: 0), token);
		await connection.SendAsync(ServerPayload.Eof(), token);
	}

	private async Task BulkExecuteAsync(FakeMySqlServerConnection connection, CancellationToken token)
	{
		if (!BulkNegotiated)
		{
			await connection.SendAsync(ServerPayload.Error(), token);
			return;
		}

		BulkPackets.Enqueue(connection.Command);
		if (WaitForBulkCancellation is { } pending && pending.TrySetResult(true))
		{
			var isCancelled = await connection.WaitForQueryCanceledAsync(10000, token);
			await connection.SendAsync(isCancelled ? ServerPayload.Error("Interrupted", MySqlErrorCode.QueryInterrupted) : ServerPayload.Ok(), token);
		}
		else if (FailBulkPacket == BulkPackets.Count)
		{
			await connection.SendAsync(ServerPayload.Error("Bulk insert failed", MySqlErrorCode.DuplicateKeyEntry), token);
		}
		else if (WarnBulkPacket == BulkPackets.Count)
		{
			// one affected row, AutoCommit, one warning
			await connection.SendAsync([0, 1, 0, 2, 0, 1, 0], token);
		}
		else
		{
			// 513 affected rows, AutoCommit, no warnings
			await connection.SendAsync([0, 0xFC, 0x01, 0x02, 0, 2, 0, 0, 0], token);
		}
	}

	// MARIADB_CLIENT_STMT_BULK_OPERATIONS, as a bit of the MariaDB capabilities
	private const uint StatementBulkOperations = 4;

	private readonly FakeMySqlServer m_server;
}
