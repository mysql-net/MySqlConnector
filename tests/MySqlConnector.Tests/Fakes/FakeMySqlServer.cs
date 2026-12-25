#nullable enable

using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using MySqlConnector.Protocol;

namespace MySqlConnector.Tests.Fakes;

internal sealed class FakeMySqlServer : IDisposable
{
	public FakeMySqlServer()
	{
		m_tcpListener = new(IPAddress.Any, 0);
		m_lock = new();
		m_connections = [];
		m_tasks = [];
		m_receivedCommands = [];
		m_commandHandlers = [];
		m_queryHandlers = [];
	}

	public void Start()
	{
		m_cts = new();
		m_tcpListener.Start();
		m_acceptTask = AcceptConnectionsAsync();
	}

	// Closes all the client connections; the server continues to accept new ones.
	public void Reset() => CloseConnections(new());

	public void Stop()
	{
		if (m_acceptTask is not null)
		{
			m_tcpListener.Stop();
			WaitAll(m_acceptTask);
			m_acceptTask = null;
			CloseConnections(null);
#if NET8_0_OR_GREATER
			m_tcpListener.Dispose();
#endif
		}
	}

	public void Dispose() => Stop();

	public int Port => ((IPEndPoint) m_tcpListener.LocalEndpoint).Port;

	public int ActiveConnections
	{
		get
		{
			lock (m_lock)
				return m_connections.Count;
		}
	}

	public string ServerVersion { get; set; } = "5.7.10-test";

	// The authentication method the server advertises in its initial handshake.
	public string AuthPluginName { get; set; } = "mysql_native_password";

	// When set, the server advertises TLS support in its initial handshake and performs the server side of a TLS
	// handshake (using this certificate) when the client requests it.
	public X509Certificate2? ServerCertificate { get; set; }

	public TimeSpan? ConnectDelay { get; set; }
	public TimeSpan? ResetDelay { get; set; }

	// The commands received from all clients, e.g., "ResetConnection", "Query SET NAMES utf8mb4;", "InitDatabase db1".
	public IReadOnlyList<string> ReceivedCommands
	{
		get
		{
			lock (m_lock)
				return [.. m_receivedCommands];
		}
	}

	public void ClearReceivedCommands()
	{
		lock (m_lock)
		{
			m_receivedCommands.Clear();
		}
	}

	// When set, this performs the server's side of the connection handshake (instead of sending an initial handshake, reading
	// the client's response, and replying with OK). Commands are then processed as usual unless it calls Disconnect.
	public Func<FakeMySqlServerConnection, CancellationToken, Task>? HandshakeHandler { get; set; }

	// Replaces the server's handling of every command of the specified kind.
	public void AddCommandHandler(CommandKind commandKind, Func<FakeMySqlServerConnection, CancellationToken, Task> handler)
	{
		lock (m_lock)
			m_commandHandlers[commandKind] = handler;
	}

	// Replaces the server's handling of queries that match 'pattern' (a regular expression, ignoring case). If more than
	// one handler matches a query, the one that was added last is used.
	public void AddQueryHandler(string pattern, Func<FakeMySqlServerConnection, Match, CancellationToken, Task> handler)
	{
		lock (m_lock)
			m_queryHandlers.Insert(0, (new Regex(pattern, RegexOptions.IgnoreCase), handler));
	}

	public void ClearHandlers()
	{
		lock (m_lock)
		{
			HandshakeHandler = null;
			m_commandHandlers.Clear();
			m_queryHandlers.Clear();
		}
	}

	public Func<FakeMySqlServerConnection, CancellationToken, Task>? GetCommandHandler(CommandKind commandKind)
	{
		lock (m_lock)
			return m_commandHandlers.TryGetValue(commandKind, out var handler) ? handler : null;
	}

	public (Func<FakeMySqlServerConnection, Match, CancellationToken, Task> Handler, Match Match)? FindQueryHandler(string query)
	{
		lock (m_lock)
		{
			foreach (var (regex, handler) in m_queryHandlers)
			{
				if (regex.Match(query) is { Success: true } match)
					return (handler, match);
			}
		}
		return null;
	}

	public void CancelQuery(int connectionId)
	{
		lock (m_lock)
		{
			if (m_connections.TryGetValue(connectionId, out var connection))
				connection.CancelQuery();
		}
	}

	public void ConnectionClosed(int connectionId)
	{
		lock (m_lock)
			m_connections.Remove(connectionId);
	}

	public void AddReceivedCommand(string command)
	{
		lock (m_lock)
		{
			m_receivedCommands.Add(command);
		}
	}

	private async Task AcceptConnectionsAsync()
	{
		while (true)
		{
			// throws when the listener is stopped
			var tcpClient = await m_tcpListener.AcceptTcpClientAsync();
			lock (m_lock)
			{
				var connection = new FakeMySqlServerConnection(this, ++m_lastConnectionId, tcpClient);
				m_connections.Add(connection.ConnectionId, connection);
				m_tasks.Add(connection.RunAsync(m_cts!.Token));
			}
		}
	}

	// Closes all the client connections; any that are accepted afterwards are closed when 'cts' is cancelled.
	private void CloseConnections(CancellationTokenSource? cts)
	{
		Task[] tasks;
		lock (m_lock)
		{
			(cts, m_cts) = (m_cts, cts);
			tasks = [.. m_tasks];
			m_tasks.Clear();
		}

		cts!.Cancel();
		WaitAll(tasks);
		cts.Dispose();
	}

	private static void WaitAll(params Task[] tasks)
	{
		try
		{
			Task.WaitAll(tasks);
		}
		catch (AggregateException)
		{
		}
	}

	private readonly object m_lock;
	private readonly TcpListener m_tcpListener;
	private readonly Dictionary<int, FakeMySqlServerConnection> m_connections;
	private readonly List<Task> m_tasks;
	private readonly List<string> m_receivedCommands;
	private readonly Dictionary<CommandKind, Func<FakeMySqlServerConnection, CancellationToken, Task>> m_commandHandlers;
	private readonly List<(Regex Regex, Func<FakeMySqlServerConnection, Match, CancellationToken, Task> Handler)> m_queryHandlers;
	private CancellationTokenSource? m_cts;
	private Task? m_acceptTask;
	private int m_lastConnectionId;
}
