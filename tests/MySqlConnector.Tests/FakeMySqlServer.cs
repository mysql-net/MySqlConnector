using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace MySqlConnector.Tests;

public sealed class FakeMySqlServer
{
	public FakeMySqlServer()
	{
		m_tcpListener = new(IPAddress.Any, 0);
		m_lock = new();
		m_connections = [];
		m_tasks = [];
		m_receivedCommands = [];
		m_clearPasswordResponse = new(TaskCreationOptions.RunContinuationsAsynchronously);
	}

	public void Start()
	{
		m_activeConnections = 0;
		m_cts = new();
		m_tcpListener.Start();
		m_tasks.Add(AcceptConnectionsAsync());
	}

	public void Reset()
	{
		m_cts.Cancel();
		try
		{
			Task.WaitAll(m_tasks.Skip(1).ToArray());
		}
		catch (AggregateException)
		{
		}
		m_connections.Clear();
		m_tasks.Clear();
		m_cts.Dispose();
		m_cts = new();
	}

	public void Stop()
	{
		if (m_cts is not null)
		{
			m_cts.Cancel();
			m_tcpListener.Stop();
			try
			{
				Task.WaitAll(m_tasks.ToArray());
			}
			catch (AggregateException)
			{
			}
			m_connections.Clear();
			m_tasks.Clear();
#if NET8_0_OR_GREATER
			m_tcpListener.Dispose();
#endif
			m_cts.Dispose();
			m_cts = null;
		}
	}

	public int Port => ((IPEndPoint) m_tcpListener.LocalEndpoint).Port;

	public int ActiveConnections => m_activeConnections;

	public string ServerVersion { get; set; } = "5.7.10-test";

	// Opt in to the MariaDB handshake and prepared insert responses.
	internal int? BulkMaxAllowedPacket { get; set; }
	internal bool BulkNegotiated { get; set; }
	internal string PreparedSql { get; set; }
	internal System.Collections.Concurrent.ConcurrentQueue<byte[]> BulkPackets { get; } = new();
	internal int FailBulkPacket { get; set; }
	internal int WarnBulkPacket { get; set; }
	internal TaskCompletionSource<bool> WaitForBulkCancellation { get; set; }

	public bool SuppressAuthPluginNameTerminatingNull { get; set; }
	public bool SendIncompletePostHandshakeResponse { get; set; }
	public TimeSpan? ConnectDelay { get; set; }
	public TimeSpan? ResetDelay { get; set; }

	// When set, COM_INIT_DB for this database name fails with ER_BAD_DB_ERROR (as though the database had been dropped).
	public string UnknownDatabase { get; set; }

	// When true, KILL QUERY fails with ER_KILL_DENIED_ERROR, as it does while the query is running inside a
	// SQL SECURITY DEFINER stored routine created by a different user.
	public bool DenyKillQuery { get; set; }

	// When set, the server provides a stored procedure with this name (e.g., Amazon RDS's mysql.rds_kill_query) that takes a
	// connection ID and kills its query, even when KILL QUERY is denied.
	public string KillQueryProcedure { get; set; }

	// The commands received from all clients, e.g., "ResetConnection", "Query SET NAMES utf8mb4;", "InitDatabase db1".
	public IReadOnlyList<string> ReceivedCommands
	{
		get
		{
			lock (m_lock)
				return [.. m_receivedCommands];
		}
	}

	// For the next reset, wait for this many commands before replying to prove pipelining.
	public int PipelinedResetCommandCount { get; set; }

	public void ClearReceivedCommands()
	{
		lock (m_lock)
		{
			m_receivedCommands.Clear();
		}
	}

	// When set, the server advertises TLS support in its initial handshake and performs the server side of a TLS
	// handshake (using this certificate) when the client requests it.
	public X509Certificate2 ServerCertificate { get; set; }

	// When true (and ServerCertificate is set), the server requests a switch to "mysql_clear_password" authentication
	// immediately after the TLS handshake, then records what the client sends in response (see ClearPasswordResponse).
	public bool RequestClearPasswordSwitch { get; set; }

	// Completes with the payload the client sends in response to a "mysql_clear_password" auth switch request, or with
	// null if the client refused to send its password and instead closed the connection.
	public Task<byte[]> ClearPasswordResponse => m_clearPasswordResponse.Task;

	internal void CancelQuery(int connectionId)
	{
		lock (m_lock)
		{
			if (connectionId >= 1 && connectionId <= m_connections.Count)
				m_connections[connectionId - 1].CancelQuery();
		}
	}

	internal void ClientDisconnected() => Interlocked.Decrement(ref m_activeConnections);

	internal void AddReceivedCommand(string command)
	{
		lock (m_lock)
		{
			m_receivedCommands.Add(command);
		}
	}

	internal void SetClearPasswordResponse(byte[] response) => m_clearPasswordResponse.TrySetResult(response);

	internal void SetServerException(Exception exception) => m_clearPasswordResponse.TrySetException(exception);

	private async Task AcceptConnectionsAsync()
	{
		while (true)
		{
			var tcpClient = await m_tcpListener.AcceptTcpClientAsync();
			Interlocked.Increment(ref m_activeConnections);
			lock (m_lock)
			{
				var connection = new FakeMySqlServerConnection(this, m_tasks.Count);
				m_connections.Add(connection);
				m_tasks.Add(connection.RunAsync(tcpClient, m_cts.Token));
			}
		}
	}

	private readonly object m_lock;
	private readonly TcpListener m_tcpListener;
	private readonly List<FakeMySqlServerConnection> m_connections;
	private readonly List<Task> m_tasks;
	private readonly List<string> m_receivedCommands;
	private readonly TaskCompletionSource<byte[]> m_clearPasswordResponse;
	private CancellationTokenSource m_cts;
	private int m_activeConnections;
}
