namespace MySqlConnector.Tests;

public class BulkLoaderSecurityTests
{
	[Fact]
	public async Task QuotesStringsWithNoBackslashEscapes()
	{
		using var server = new FakeServerScope();
		var csb = new MySqlConnectionStringBuilder
		{
			Server = "localhost",
			Port = (uint) server.Server.Port,
			NoBackslashEscapes = true,
			Pooling = false,
			SslMode = MySqlSslMode.None,
		};
		using var connection = new MySqlConnection(csb.ConnectionString);
		await connection.OpenAsync(TestContext.Current.CancellationToken);
		var loader = new MySqlBulkLoader(connection)
		{
			Local = false,
			FileName = "a'b",
			TableName = "t",
			FieldTerminator = "x'y",
		};
		await Assert.ThrowsAsync<MySqlException>(() => loader.LoadAsync(TestContext.Current.CancellationToken));
		var query = Assert.Single(server.Server.ReceivedCommands, x => x.StartsWith("Query LOAD DATA ", StringComparison.Ordinal));
		Assert.Contains("INFILE 'a''b'", query, StringComparison.Ordinal);
		Assert.Contains("TERMINATED BY 'x''y'", query, StringComparison.Ordinal);
	}

	private sealed class FakeServerScope : IDisposable
	{
		public FakeServerScope() => Server.Start();
		public FakeMySqlServer Server { get; } = new();
		public void Dispose() => Server.Stop();
	}
}
