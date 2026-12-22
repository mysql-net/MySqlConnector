#nullable enable

using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.RegularExpressions;
using MySqlConnector.Protocol;
using MySqlConnector.Protocol.Serialization;

namespace MySqlConnector.Tests.Fakes;

internal sealed class FakeMySqlServerConnection
{
	public FakeMySqlServerConnection(FakeMySqlServer server, int connectionId, TcpClient client)
	{
		Server = server ?? throw new ArgumentNullException(nameof(server));
		ConnectionId = connectionId;
		m_client = client;
		m_stream = client.GetStream();
		m_pendingCommands = new();
		m_queryCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
	}

	public FakeMySqlServer Server { get; }
	public int ConnectionId { get; }

	// The payload of the command that is being handled.
	public byte[] Command { get; private set; } = [];

	public void CancelQuery() => m_queryCancelled.TrySetResult(true);

	// Waits for another connection to cancel this connection's query; returns false if that doesn't happen within 'delay' milliseconds.
	public async Task<bool> WaitForQueryCanceledAsync(int delay, CancellationToken token)
	{
		var delayTask = Task.Delay(delay, token);
		if (await Task.WhenAny(m_queryCancelled.Task, delayTask) != delayTask)
			return true;
		token.ThrowIfCancellationRequested();
		return false;
	}

	// Sends one packet; the sequence number follows on from the last packet that was sent or received.
	public Task SendAsync(byte[] payload, CancellationToken token) =>
		SendRawAsync([(byte) payload.Length, (byte) (payload.Length >> 8), (byte) (payload.Length >> 16), m_sequenceNumber++, .. payload], token);

	public async Task SendAsync(IEnumerable<byte[]> payloads, CancellationToken token)
	{
		foreach (var payload in payloads)
			await SendAsync(payload, token);
	}

	// Sends bytes that aren't framed as a packet.
	public Task SendRawAsync(byte[] bytes, CancellationToken token) => m_stream.WriteAsync(bytes, 0, bytes.Length, token);

	public async Task<byte[]> ReadPayloadAsync(CancellationToken token)
	{
		var header = await ReadBytesAsync(4, token);
		m_sequenceNumber = (byte) (header[3] + 1);
		return await ReadBytesAsync(header[0] | (header[1] << 8) | (header[2] << 16), token);
	}

	// Reads the client's handshake response, first performing the server side of a TLS handshake if the client requests one.
	public async Task<byte[]> ReadHandshakeResponseAsync(CancellationToken token)
	{
		var payload = await ReadPayloadAsync(token);

		// to request TLS, the client first sends an SSLRequest, which is a handshake response that ends after its 32-byte header
		if (payload.Length == 32)
		{
			var sslStream = new SslStream(m_stream);
			m_stream = sslStream;
			await sslStream.AuthenticateAsServerAsync(Server.ServerCertificate!, clientCertificateRequired: false, SslProtocols.Tls12, checkCertificateRevocation: false);
			payload = await ReadPayloadAsync(token);
		}

		return payload;
	}

	// Reads 'count' commands that the client has pipelined after the current one (failing if they don't arrive within ten seconds); they are
	// handled after the current handler returns.
	public async Task ReadPipelinedCommandsAsync(int count, CancellationToken token)
	{
		using var pipelineTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
		pipelineTimeout.CancelAfter(TimeSpan.FromSeconds(10));
		for (var i = 0; i < count; i++)
			m_pendingCommands.Enqueue(await ReadPayloadAsync(pipelineTimeout.Token));
	}

	// Closes the connection when the current handler returns.
	public void Disconnect() => m_isDisconnecting = true;

	// A server that has MariaDB capabilities doesn't set LongPassword, and sends them at the end of the reserved bytes.
	public byte[] CreateInitialHandshake(bool nullTerminateAuthPluginName = true, uint mariaDbCapabilities = 0) =>
		ServerPayload.Create(writer =>
		{
			var random = new Random(1);
			var authData = new byte[20];
			random.NextBytes(authData);
			var capabilities =
				(mariaDbCapabilities == 0 ? ProtocolCapabilities.LongPassword : ProtocolCapabilities.None) |
				ProtocolCapabilities.FoundRows |
				ProtocolCapabilities.LongFlag |
				ProtocolCapabilities.IgnoreSpace |
				ProtocolCapabilities.Protocol41 |
				ProtocolCapabilities.Transactions |
				ProtocolCapabilities.SecureConnection |
				(Server.ServerCertificate is not null ? ProtocolCapabilities.Ssl : ProtocolCapabilities.None) |
				ProtocolCapabilities.MultiStatements |
				ProtocolCapabilities.MultiResults |
				ProtocolCapabilities.PluginAuth |
				ProtocolCapabilities.ConnectionAttributes |
				ProtocolCapabilities.PluginAuthLengthEncodedClientData;

			writer.Write((byte) 10); // protocol version
			writer.WriteNullTerminatedString(Server.ServerVersion); // server version
			writer.Write(ConnectionId); // connection ID
			writer.Write(authData.AsSpan(0, 8)); // auth plugin data part 1
			writer.Write((byte) 0); // filler
			writer.Write((ushort) capabilities);
			writer.Write((byte) CharacterSet.Utf8Mb3Binary); // character set
			writer.Write((ushort) 0); // status flags
			writer.Write((ushort) ((uint) capabilities >> 16));
			writer.Write((byte) authData.Length);
			writer.Write(new byte[6].AsSpan()); // reserved
			writer.Write(mariaDbCapabilities);
			writer.Write(authData.AsSpan(8));
			if (authData.Length - 8 < 13)
				writer.Write(new byte[13 - (authData.Length - 8)].AsSpan()); // have to write at least 13 bytes
			writer.Write(Server.AuthPluginName);
			if (nullTerminateAuthPluginName)
				writer.Write((byte) 0);
		});

	public async Task RunAsync(CancellationToken token)
	{
		try
		{
			using var registration = token.Register(m_client.Dispose);

			if (Server.ConnectDelay is { } connectDelay)
				await Task.Delay(connectDelay, token);

			if (Server.HandshakeHandler is { } handshakeHandler)
			{
				await handshakeHandler(this, token);
			}
			else
			{
				await SendAsync(CreateInitialHandshake(), token);
				await ReadHandshakeResponseAsync(token);
				await SendAsync(ServerPayload.Ok(), token);
			}

			while (!m_isDisconnecting)
			{
				byte[] bytes;
				try
				{
					bytes = m_pendingCommands.Count > 0 ? m_pendingCommands.Dequeue() : await ReadPayloadAsync(token);
				}
				catch (EndOfStreamException)
				{
					break;
				}

				// every command starts a new sequence (this resets the sequence number for a pipelined command, which was read earlier)
				m_sequenceNumber = 1;

				// record the command (with its text, for COM_QUERY and COM_INIT_DB)
				Command = bytes;
				var commandKind = (CommandKind) bytes[0];
				var receivedCommand = commandKind is CommandKind.Query or CommandKind.InitDatabase
					? $"{commandKind} {Encoding.UTF8.GetString(bytes, 1, bytes.Length - 1)}"
					: commandKind.ToString();
				Server.AddReceivedCommand(receivedCommand);

				if (Server.GetCommandHandler(commandKind) is { } commandHandler)
				{
					await commandHandler(this, token);
					continue;
				}

				switch (commandKind)
				{
					case CommandKind.Quit:
						await SendAsync(ServerPayload.Ok(), token);
						Disconnect();
						break;

					case CommandKind.Ping:
						await SendAsync(ServerPayload.Ok(), token);
						break;

					case CommandKind.ResetConnection:
						if (Server.ResetDelay is { } resetDelay)
							await Task.Delay(resetDelay, token);
						await SendAsync(ServerPayload.Ok(), token);
						break;

					case CommandKind.InitDatabase:
						await SendAsync(ServerPayload.Ok(), token);
						break;

					case CommandKind.ChangeUser:
						// accept any credentials
						await SendAsync(ServerPayload.Ok(), token);
						break;

					case CommandKind.Query:
						await HandleQueryAsync(Encoding.UTF8.GetString(bytes, 1, bytes.Length - 1), token);
						break;

					default:
						Console.WriteLine("** UNHANDLED ** {0}", commandKind);
						await SendAsync(ServerPayload.Error(), token);
						break;
				}
			}
		}
		finally
		{
			m_stream.Dispose();
			m_client.Dispose();
			Server.ConnectionClosed(ConnectionId);
		}
	}

	private async Task HandleQueryAsync(string query, CancellationToken token)
	{
		if (Server.FindQueryHandler(query) is { } found)
		{
			await found.Handler(this, found.Match, token);
		}
		else if (query == "SET NAMES utf8mb4;")
		{
			await SendAsync(ServerPayload.Ok(), token);
		}
		else if (Regex.IsMatch(query, @"^set session transaction isolation level (read uncommitted|read committed|repeatable read|serializable);$", RegexOptions.IgnoreCase))
		{
			await SendAsync(ServerPayload.Ok(), token);
		}
		else if (Regex.IsMatch(query, @"^start transaction(?: with consistent snapshot)?(?:, read (?:write|only)| read (?:write|only))?;$", RegexOptions.IgnoreCase))
		{
			await SendAsync(ServerPayload.Ok(), token);
		}
		else if (Regex.IsMatch(query, @"^(commit|rollback);?$", RegexOptions.IgnoreCase))
		{
			await SendAsync(ServerPayload.Ok(), token);
		}
		else if (Regex.IsMatch(query, "^XA (START|END|PREPARE|COMMIT|ROLLBACK) "))
		{
			await SendAsync(ServerPayload.Ok(), token);
		}
		else if (Regex.Match(query, @"^SELECT ([0-9]+)(;|$)") is { Success: true } selectMatch)
		{
			var column = ServerPayload.ColumnDefinition("_", ColumnType.Long, ColumnFlags.NotNull | ColumnFlags.Binary);
			await SendAsync(ServerPayload.ResultSet([column], [[selectMatch.Groups[1].Value]]), token);
		}
		else if (Regex.Match(query, @"^KILL QUERY ([0-9]+)(;|$)", RegexOptions.IgnoreCase) is { Success: true } killMatch)
		{
			Server.CancelQuery(int.Parse(killMatch.Groups[1].Value));
			await SendAsync(ServerPayload.Ok(), token);
		}
		else if (query == "SELECT SLEEP(0) INTO @__MySqlConnector__Sleep;")
		{
			await SendAsync(ServerPayload.Ok(), token);
		}
		else
		{
			await SendAsync(ServerPayload.Error("Unhandled query: " + query), token);
		}
	}

	private async Task<byte[]> ReadBytesAsync(int count, CancellationToken token)
	{
		var bytes = new byte[count];
		for (var totalBytesRead = 0; totalBytesRead < count;)
		{
			var bytesRead = await m_stream.ReadAsync(bytes, totalBytesRead, count - totalBytesRead, token);
			if (bytesRead == 0)
				throw new EndOfStreamException();
			totalBytesRead += bytesRead;
		}
		return bytes;
	}

	private readonly TcpClient m_client;
	private readonly Queue<byte[]> m_pendingCommands;
	private readonly TaskCompletionSource<bool> m_queryCancelled;
	private Stream m_stream;
	private byte m_sequenceNumber;
	private bool m_isDisconnecting;
}
