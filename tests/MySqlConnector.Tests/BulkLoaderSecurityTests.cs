using MySqlConnector.Tests.Fakes;

namespace MySqlConnector.Tests;

public class BulkLoaderSecurityTests
{
	[Fact]
	public async Task QuotesStringsWithNoBackslashEscapes()
	{
		using var server = new FakeMySqlServer();
		server.Start();
		var csb = new MySqlConnectionStringBuilder
		{
			Server = "localhost",
			Port = (uint) server.Port,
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
		var query = Assert.Single(server.ReceivedCommands, x => x.StartsWith("Query LOAD DATA ", StringComparison.Ordinal));
		Assert.Contains("INFILE 'a''b'", query, StringComparison.Ordinal);
		Assert.Contains("TERMINATED BY 'x''y'", query, StringComparison.Ordinal);
	}
}
