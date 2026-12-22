using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using MySqlConnector.Protocol;
using MySqlConnector.Protocol.Payloads;

namespace MySqlConnector.Tests;

internal sealed class FakeMySqlServerConnection
{
	public FakeMySqlServerConnection(FakeMySqlServer server, int connectionId)
	{
		m_server = server ?? throw new ArgumentNullException(nameof(server));
		m_connectionId = connectionId;
		m_queryCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
	}

	public void CancelQuery() => m_queryCancelled.TrySetResult(true);

	public async Task RunAsync(TcpClient client, CancellationToken token)
	{
		try
		{
			using (token.Register(client.Dispose))
			using (client)
			using (var stream = client.GetStream())
			{
				if (m_server.ConnectDelay is { } connectDelay)
					await Task.Delay(connectDelay);

				await SendAsync(stream, 0, WriteInitialHandshake);
				var response = await ReadPayloadAsync(stream, token);
				if (m_server.BulkMaxAllowedPacket.HasValue)
					m_server.BulkNegotiated = (response[28] & 4) != 0;

				if (m_server.ServerCertificate is { } serverCertificate)
				{
					await RunWithTlsAsync(stream, serverCertificate, token);
					return;
				}

				if (m_server.SendIncompletePostHandshakeResponse)
				{
					await stream.WriteAsync([1, 0, 0, 2], 0, 4);
					return;
				}

				await SendAsync(stream, 2, WriteOk);

				var pendingCommands = new Queue<byte[]>();
				var keepRunning = true;
				while (keepRunning)
				{
					byte[] bytes;
					try
					{
						bytes = pendingCommands.Count > 0 ? pendingCommands.Dequeue() : await ReadPayloadAsync(stream, token);
					}
					catch (EndOfStreamException)
					{
						break;
					}

					// record the command (with its text, for COM_QUERY and COM_INIT_DB)
					var commandKind = (CommandKind) bytes[0];
					var receivedCommand = commandKind is CommandKind.Query or CommandKind.InitDatabase
						? $"{commandKind} {Encoding.UTF8.GetString(bytes, 1, bytes.Length - 1)}"
						: commandKind.ToString();
					m_server.AddReceivedCommand(receivedCommand);

					if (commandKind == CommandKind.ResetConnection && m_server.PipelinedResetCommandCount > 1)
					{
						var commandCount = m_server.PipelinedResetCommandCount;
						m_server.PipelinedResetCommandCount = 0;
						using var pipelineTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
						pipelineTimeout.CancelAfter(TimeSpan.FromSeconds(10));

						// Withhold the first reply until the entire batch arrives. TCP read boundaries do not identify client writes.
						for (var i = 1; i < commandCount; i++)
							pendingCommands.Enqueue(await ReadPayloadAsync(stream, pipelineTimeout.Token));
					}

					switch (commandKind)
					{
						case CommandKind.Quit:
							await SendAsync(stream, 1, WriteOk);
							keepRunning = false;
							break;

						case CommandKind.Ping:
							await SendAsync(stream, 1, WriteOk);
							break;

						case CommandKind.ResetConnection:
							if (m_server.ResetDelay is { } resetDelay)
								await Task.Delay(resetDelay);
							await SendAsync(stream, 1, WriteOk);
							break;

						case CommandKind.InitDatabase:
							var databaseName = Encoding.UTF8.GetString(bytes, 1, bytes.Length - 1);
							if (databaseName == m_server.UnknownDatabase)
								await SendAsync(stream, 1, x => WriteError(x, $"Unknown database '{databaseName}'", MySqlErrorCode.UnknownDatabase));
							else
								await SendAsync(stream, 1, WriteOk);
							break;

						case CommandKind.ChangeUser:
							// accept any credentials
							await SendAsync(stream, 1, WriteOk);
							break;

						case CommandKind.StatementPrepare when m_server.BulkNegotiated:
							m_server.PreparedSql = Encoding.UTF8.GetString(bytes, 1, bytes.Length - 1);
							var count = m_server.PreparedSql.Count(c => c == '?');
							await SendAsync(stream, 1, x =>
							{
								x.Write((byte) 0);
								x.Write(0x12345678);
								x.Write((ushort) 0);
								x.Write((ushort) count);
								x.Write(new byte[3]);
							});
							for (var i = 0; i < count; i++)
								await SendAsync(stream, i + 2, x => x.Write(new byte[] { 3, 0x64, 0x65, 0x66, 0, 0, 0, 1, 0x3F, 0, 0x0C, 0x3F, 0, 0, 0, 0, 0, 6, 0, 0, 0, 0, 0 }));
							await SendAsync(stream, count + 2, x => x.Write(new byte[] { 0xFE, 0, 0, 2, 0 }));
							break;

						case CommandKind.StatementBulkExecute when m_server.BulkNegotiated:
							m_server.BulkPackets.Enqueue(bytes);
							if (m_server.WaitForBulkCancellation is { } pending && pending.TrySetResult(true))
							{
								if (await WaitForQueryCanceledAsync(10000, token))
									await SendAsync(stream, 1, x => WriteError(x, "Interrupted", MySqlErrorCode.QueryInterrupted));
								else
									await SendAsync(stream, 1, WriteOk);
							}
							else if (m_server.FailBulkPacket == m_server.BulkPackets.Count)
							{
								await SendAsync(stream, 1, x => WriteError(x, "Bulk insert failed", MySqlErrorCode.DuplicateKeyEntry));
							}
							else if (m_server.WarnBulkPacket == m_server.BulkPackets.Count)
							{
								await SendAsync(stream, 1, x => x.Write(new byte[] { 0, 1, 0, 2, 0, 1, 0 }));
							}
							else
							{
								await SendAsync(stream, 1, x => x.Write(new byte[] { 0, 0xFC, 0x01, 0x02, 0, 2, 0, 0, 0 }));
							}
							break;

						case CommandKind.Query:
							var query = Encoding.UTF8.GetString(bytes, 1, bytes.Length - 1);
							Match match;
							if (query == "SET NAMES utf8mb4;" || (query == "SHOW WARNINGS;" && m_server.WarnBulkPacket > 0))
							{
								await SendAsync(stream, 1, WriteOk);
							}
							else if (Regex.IsMatch(query, @"^set session transaction isolation level (read uncommitted|read committed|repeatable read|serializable);$", RegexOptions.IgnoreCase))
							{
								await SendAsync(stream, 1, WriteOk);
							}
							else if (Regex.IsMatch(query, @"^start transaction(?: with consistent snapshot)?(?:, read (?:write|only)| read (?:write|only))?;$", RegexOptions.IgnoreCase))
							{
								await SendAsync(stream, 1, WriteOk);
							}
							else if (query.Equals("commit", StringComparison.OrdinalIgnoreCase) || query.Equals("rollback", StringComparison.OrdinalIgnoreCase))
							{
								await SendAsync(stream, 1, WriteOk);
							}
							else if (query == "SELECT @@max_allowed_packet" && m_server.BulkMaxAllowedPacket is int packetSize)
							{
								var digits = Encoding.ASCII.GetBytes(packetSize.ToString(System.Globalization.CultureInfo.InvariantCulture));
								await SendAsync(stream, 1, x => x.Write((byte) 1));
								await SendAsync(stream, 2, x => x.Write(new byte[] { 3, 0x64, 0x65, 0x66, 0, 0, 0, 1, 0x5F, 0, 0x0c, 0x3f, 0, 10, 0, 0, 0, 3, 0x81, 0, 0, 0, 0 }));
								await SendAsync(stream, 3, x => x.Write(new byte[] { 0xFE, 0, 0, 2, 0 }));
								await SendAsync(stream, 4, x =>
								{
									x.Write((byte) digits.Length);
									x.Write(digits);
								});
								await SendAsync(stream, 5, x => x.Write(new byte[] { 0xFE, 0, 0, 2, 0 }));
							}
							else if ((match = Regex.Match(query, @"^SELECT ([0-9])(;|$)")).Success)
							{
								var number = match.Groups[1].Value;
								var data = new byte[number.Length + 1];
								data[0] = (byte) number.Length;
								Encoding.UTF8.GetBytes(number, 0, number.Length, data, 1);

								await SendAsync(stream, 1, x => x.Write((byte) 1)); // one column
								await SendAsync(stream, 2, x => x.Write(new byte[] { 3, 0x64, 0x65, 0x66, 0, 0, 0, 1, 0x5F, 0, 0x0c, 0x3f, 0, 1, 0, 0, 0, 3, 0x81, 0, 0, 0, 0 })); // column definition
								await SendAsync(stream, 3, x => x.Write(new byte[] { 0xFE, 0, 0, 2, 0 })); // EOF
								await SendAsync(stream, 4, x => x.Write(data));
								await SendAsync(stream, 5, x => x.Write(new byte[] { 0xFE, 0, 0, 2, 0 })); // EOF
							}
							else if ((match = Regex.Match(query, @"^SELECT ([0-9]+), ([0-9]+), ([0-9-]+), ([0-9]+)(;|$)")).Success)
							{
								// command is "SELECT {value}, {delay}, {pauseStep}, {flags}"
								var number = match.Groups[1].Value;
								var value = int.Parse(number);
								var delay = int.Parse(match.Groups[2].Value);
								var pauseStep = int.Parse(match.Groups[3].Value);
								var flags = int.Parse(match.Groups[4].Value);
								var ignoreCancellation = (flags & 1) == 1;
								var bufferOutput = (flags & 2) == 2;

								var data = new byte[number.Length + 1];
								data[0] = (byte) number.Length;
								Encoding.UTF8.GetBytes(number, 0, number.Length, data, 1);

								var negativeOne = new byte[] { 2, 0x2D, 0x31 };
								var packets = new[]
								{
									new byte[] { 0xFF, 0x25, 0x05, 0x23, 0x37, 0x30, 0x31, 0x30, 0x30 }.Concat(Encoding.ASCII.GetBytes("Query execution was interrupted")).ToArray(), // error
									[1], // one column
									[3, 0x64, 0x65, 0x66, 0, 0, 0, 1, 0x5F, 0, 0x0c, 0x3f, 0, 1, 0, 0, 0, 3, 0x81, 0, 0, 0, 0], // column definition
									[0xFE, 0, 0, 2, 0], // EOF
									data,
									negativeOne,
									negativeOne,
									[0xFE, 0, 0, 10, 0], // EOF, more results exist
									[1], // one column
									[3, 0x64, 0x65, 0x66, 0, 0, 0, 1, 0x5F, 0, 0x0c, 0x3f, 0, 1, 0, 0, 0, 3, 0x81, 0, 0, 0, 0], // column definition
									[0xFE, 0, 0, 2, 0], // EOF
									negativeOne,
									[0xFE, 0, 0, 2, 0], // EOF
								};

								if (bufferOutput)
								{
									// if 'bufferOutput' is set, perform the delay immediately then send all the output afterwards, as though it were buffered on the server
									var queryInterrupted = false;
									if (ignoreCancellation)
										await Task.Delay(delay, token);
									else
										queryInterrupted = await WaitForQueryCanceledAsync(delay, token);

									for (var step = 1; step < pauseStep; step++)
										await SendAsync(stream, step, x => x.Write(packets[step]));
									await SendAsync(stream, pauseStep, x => x.Write(packets[queryInterrupted ? 0 : pauseStep]));
								}
								else
								{
									var queryInterrupted = false;
									for (var step = 1; step < packets.Length && !queryInterrupted; step++)
									{
										if (pauseStep == step || pauseStep == -1)
										{
											if (ignoreCancellation)
												await Task.Delay(delay, token);
											else
												queryInterrupted = await WaitForQueryCanceledAsync(delay, token);
										}

										await SendAsync(stream, step, x => x.Write(packets[queryInterrupted ? 0 : step]));
									}
								}
							}
							else if ((match = Regex.Match(query, @"^KILL QUERY ([0-9]+)(;|$)", RegexOptions.IgnoreCase)).Success)
							{
								var connectionId = int.Parse(match.Groups[1].Value);
								if (m_server.DenyKillQuery)
								{
									await SendAsync(stream, 1, x => WriteError(x, $"You are not owner of thread {connectionId}", MySqlErrorCode.KillDenied));
								}
								else
								{
									m_server.CancelQuery(connectionId);
									await SendAsync(stream, 1, WriteOk);
								}
							}
							else if ((match = Regex.Match(query, @"^CALL ([A-Za-z0-9_.]+)\(([0-9]+)\)(;|$)", RegexOptions.IgnoreCase)).Success)
							{
								var procedureName = match.Groups[1].Value;
								if (string.Equals(procedureName, m_server.KillQueryProcedure, StringComparison.OrdinalIgnoreCase))
								{
									m_server.CancelQuery(int.Parse(match.Groups[2].Value));
									await SendAsync(stream, 1, WriteOk);
								}
								else
								{
									await SendAsync(stream, 1, x => WriteError(x, $"PROCEDURE {procedureName} does not exist", MySqlErrorCode.StoredProcedureDoesNotExist));
								}
							}
							else if (query == "SELECT SLEEP(0) INTO @__MySqlConnector__Sleep;")
							{
								await SendAsync(stream, 1, WriteOk);
							}
							else if (query == "select infinity")
							{
								var packets = new[]
								{
									new byte[] { 2 }, // two columns
									[3, 0x64, 0x65, 0x66, 0, 0, 0, 1, 0x46, 0, 0x0c, 0x3f, 0, 1, 0, 0, 0, 4, 0x01, 0, 0x1F, 0, 0], // column definition (float)
									[3, 0x64, 0x65, 0x66, 0, 0, 0, 1, 0x44, 0, 0x0c, 0x3f, 0, 1, 0, 0, 0, 5, 0x01, 0, 0x1F, 0, 0], // column definition (double)
									[0xFE, 0, 0, 2, 0], // EOF
									[3, 0x6e, 0x61, 0x6e, 3, 0x6e, 0x61, 0x6e], // nan
									[3, 0x69, 0x6e, 0x66, 3, 0x69, 0x6e, 0x66], // inf
									[4, 0x2d, 0x69, 0x6e, 0x66, 4, 0x2d, 0x69, 0x6e, 0x66], // -inf
									[0xFE, 0, 0, 2, 0], // EOF
								};
								for (var packetIndex = 0; packetIndex < packets.Length; packetIndex++)
									await SendAsync(stream, packetIndex + 1, x => x.Write(packets[packetIndex]));
							}
							else if (query == "select disconnect")
							{
								var packets = new[]
								{
									new byte[] { 1 }, // one column
									[3, 0x64, 0x65, 0x66, 0, 0, 0, 1, 0x41, 0, 0x0c, 0x3f, 0, 1, 0, 0, 0, 3, 0x01, 0, 0x1F, 0, 0], // column definition (int)
									[0xFE, 0, 0, 2, 0], // EOF
									[1, 0x31], // 1
								};
								for (var packetIndex = 0; packetIndex < packets.Length; packetIndex++)
									await SendAsync(stream, packetIndex + 1, x => x.Write(packets[packetIndex]));
								stream.Close();
								client.Close();
							}
							else
							{
								await SendAsync(stream, 1, x => WriteError(x, "Unhandled query: " + query));
							}
							break;

						default:
							Console.WriteLine("** UNHANDLED ** {0}", commandKind);
							await SendAsync(stream, 1, x => WriteError(x));
							break;
					}
				}
			}
		}
		finally
		{
			m_server.ClientDisconnected();
		}
	}

	// Emulates a (potentially malicious) server that supports TLS. This implements just enough of the protocol to
	// complete a TLS handshake and then request cleartext-password authentication, in order to verify that the client
	// will not transmit its password to a server whose certificate it hasn't verified; see GHSA-473q-m89c-ghf8.
	private async Task RunWithTlsAsync(NetworkStream networkStream, X509Certificate2 serverCertificate, CancellationToken cancellationToken)
	{
		try
		{
			// perform the server side of the TLS handshake
			using var sslStream = new SslStream(networkStream, leaveInnerStreamOpen: true);
			await sslStream.AuthenticateAsServerAsync(serverCertificate, clientCertificateRequired: false, SslProtocols.Tls12, checkCertificateRevocation: false);

			// the client now sends its real handshake response (sequence number 2), encrypted
			await ReadPayloadAsync(sslStream, cancellationToken);

			if (m_server.RequestClearPasswordSwitch)
			{
				// request a switch to cleartext-password authentication (sequence number 3)
				await SendAsync(sslStream, 3, WriteClearPasswordSwitchRequest);

				// A vulnerable client sends the NUL-terminated plaintext password (sequence number 4) even though the
				// server's certificate has not been verified; a fixed client refuses and closes the connection instead.
				try
				{
					var response = await ReadPayloadAsync(sslStream, cancellationToken);
					m_server.SetClearPasswordResponse(response);
				}
				catch (Exception ex) when (ex is EndOfStreamException or IOException or OperationCanceledException or ObjectDisposedException)
				{
					m_server.SetClearPasswordResponse(null);
				}
			}
		}
		catch (Exception ex)
		{
			m_server.SetServerException(ex);
		}
	}

	// Waits for another connection to cancel this connection's query; returns false if that doesn't happen within 'delay' milliseconds.
	private async Task<bool> WaitForQueryCanceledAsync(int delay, CancellationToken token)
	{
		var delayTask = Task.Delay(delay, token);
		if (await Task.WhenAny(m_queryCancelled.Task, delayTask) != delayTask)
			return true;
		token.ThrowIfCancellationRequested();
		return false;
	}

	private static async Task SendAsync(Stream stream, int sequenceNumber, Action<BinaryWriter> writePayload)
	{
		var packet = MakePayload(sequenceNumber, writePayload);
		await stream.WriteAsync(packet, 0, packet.Length);
	}

	private static byte[] MakePayload(int sequenceNumber, Action<BinaryWriter> writePayload)
	{
		using var memoryStream = new MemoryStream();
		using (var writer = new BinaryWriter(memoryStream, Encoding.UTF8, leaveOpen: true))
		{
			writer.Write(default(int));
			writePayload(writer);
			memoryStream.Position = 0;
			writer.Write(((int) (memoryStream.Length - 4)) | ((sequenceNumber % 256) << 24));
		}
		return memoryStream.ToArray();
	}

	private static async Task<byte[]> ReadPayloadAsync(Stream stream, CancellationToken token)
	{
		var header = await ReadBytesAsync(stream, 4, token);
		var length = header[0] | (header[1] << 8) | (header[2] << 16);
		var sequenceNumber = header[3];
		return await ReadBytesAsync(stream, length, token);
	}

	private static async Task<byte[]> ReadBytesAsync(Stream stream, int count, CancellationToken token)
	{
		var bytes = new byte[count];
		for (var totalBytesRead = 0; totalBytesRead < count;)
		{
			var bytesRead = await stream.ReadAsync(bytes, totalBytesRead, count - totalBytesRead, token);
			if (bytesRead == 0)
				throw new EndOfStreamException();
			totalBytesRead += bytesRead;
		}
		return bytes;
	}

	private void WriteInitialHandshake(BinaryWriter writer)
	{
		var random = new Random(1);
		var authData = new byte[20];
		random.NextBytes(authData);
		var capabilities =
			(m_server.BulkMaxAllowedPacket.HasValue ? ProtocolCapabilities.None : ProtocolCapabilities.LongPassword) |
			ProtocolCapabilities.FoundRows |
			ProtocolCapabilities.LongFlag |
			ProtocolCapabilities.IgnoreSpace |
			ProtocolCapabilities.Protocol41 |
			ProtocolCapabilities.Transactions |
			ProtocolCapabilities.SecureConnection |
			(m_server.ServerCertificate is not null ? ProtocolCapabilities.Ssl : ProtocolCapabilities.None) |
			ProtocolCapabilities.MultiStatements |
			ProtocolCapabilities.MultiResults |
			ProtocolCapabilities.PluginAuth |
			ProtocolCapabilities.ConnectionAttributes |
			ProtocolCapabilities.PluginAuthLengthEncodedClientData;

		writer.Write((byte) 10); // protocol version
		writer.WriteNullTerminated(m_server.ServerVersion); // server version
		writer.Write(m_connectionId); // conection ID
		writer.Write(authData, 0, 8); // auth plugin data part 1
		writer.Write((byte) 0); // filler
		writer.Write((ushort) capabilities);
		writer.Write((byte) CharacterSet.Utf8Mb3Binary); // character set
		writer.Write((ushort) 0); // status flags
		writer.Write((ushort) ((uint) capabilities >> 16));
		writer.Write((byte) authData.Length);
		writer.Write(new byte[6]);
		writer.Write(m_server.BulkMaxAllowedPacket.HasValue ? 4 : 0); // high capability bits
		writer.Write(authData, 8, authData.Length - 8);
		if (authData.Length - 8 < 13)
			writer.Write(new byte[13 - (authData.Length - 8)]); // have to write at least 13 bytes
		writer.Write(Encoding.UTF8.GetBytes("mysql_native_password"));
		if (!m_server.SuppressAuthPluginNameTerminatingNull)
			writer.Write((byte) 0);
	}

	private static void WriteOk(BinaryWriter writer)
	{
		writer.Write((byte) 0); // signature
		writer.Write((byte) 0); // 0 rows affected
		writer.Write((byte) 0); // last insert ID
		writer.Write((ushort) 0); // server status
		writer.Write((ushort) 0); // warning count
	}

	private static void WriteError(BinaryWriter writer, string message = "An unknown error occurred", MySqlErrorCode errorCode = MySqlErrorCode.UnknownError)
	{
		writer.Write((byte) 0xFF); // signature
		writer.Write((ushort) errorCode); // error code
		writer.WriteRaw("#ERROR");
		writer.WriteRaw(message);
	}

	private static void WriteClearPasswordSwitchRequest(BinaryWriter writer)
	{
		writer.Write(AuthenticationMethodSwitchRequestPayload.Signature);
		writer.WriteNullTerminated("mysql_clear_password");
	}

	private readonly FakeMySqlServer m_server;
	private readonly int m_connectionId;
	private readonly TaskCompletionSource<bool> m_queryCancelled;
}
