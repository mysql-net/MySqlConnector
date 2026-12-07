namespace MySqlConnector.Tests.Metrics;

public class ConnectionTimeTests : MetricsTestsBase
{
	[Fact(Skip = MetricsSkip)]
	public async Task ConnectionTime()
	{
		var csb = CreateConnectionStringBuilder();
		PoolName = csb.GetConnectionString(includePassword: false);
		using var connection = new MySqlConnection(csb.ConnectionString);
		await connection.OpenAsync(TestContext.Current.CancellationToken);
		var measurements = GetAndClearMeasurements("db.client.connections.create_time");
		var time = Assert.Single(measurements);
		Assert.InRange(time, 0, 0.3);
	}

	[Fact(Skip = MetricsSkip)]
	public async Task ConnectionTimeWithDelay()
	{
		var csb = CreateConnectionStringBuilder();
		PoolName = csb.GetConnectionString(includePassword: false);
		Server.ConnectDelay = TimeSpan.FromSeconds(1);

		using var connection = new MySqlConnection(csb.ConnectionString);
		await connection.OpenAsync(TestContext.Current.CancellationToken);
		var measurements = GetAndClearMeasurements("db.client.connections.create_time");
		var time = Assert.Single(measurements);
		Assert.InRange(time, 0.95, 1.3);
	}

	[Fact(Skip = MetricsSkip)]
	public async Task OpenFromPoolTime()
	{
		var csb = CreateConnectionStringBuilder();
		PoolName = csb.GetConnectionString(includePassword: false);

		using var connection = new MySqlConnection(csb.ConnectionString);
		await connection.OpenAsync(TestContext.Current.CancellationToken);
		connection.Close();

		await connection.OpenAsync(TestContext.Current.CancellationToken);
		var measurements = GetAndClearMeasurements("db.client.connections.wait_time");
		var time = Assert.Single(measurements);
		Assert.InRange(time, 0, 0.2);
	}

	[Fact(Skip = MetricsSkip)]
	public async Task OpenFromPoolTimeWithDelay()
	{
		var csb = CreateConnectionStringBuilder();
		PoolName = csb.GetConnectionString(includePassword: false);
		Server.ResetDelay = TimeSpan.FromSeconds(1);

		using var connection = new MySqlConnection(csb.ConnectionString);
		await connection.OpenAsync(TestContext.Current.CancellationToken);
		connection.Close();

		await connection.OpenAsync(TestContext.Current.CancellationToken);
		var measurements = GetAndClearMeasurements("db.client.connections.wait_time");
		var time = Assert.Single(measurements);
		Assert.InRange(time, 0.95, 1.2);
	}

	[Fact(Skip = MetricsSkip)]
	public async Task UseTime()
	{
		var csb = CreateConnectionStringBuilder();
		PoolName = csb.GetConnectionString(includePassword: false);

		using var connection = new MySqlConnection(csb.ConnectionString);
		await connection.OpenAsync(TestContext.Current.CancellationToken);
		connection.Close();

		var time = Assert.Single(GetAndClearMeasurements("db.client.connections.use_time"));
		Assert.InRange(time, 0, 0.1);
	}

	[Fact(Skip = MetricsSkip)]
	public async Task UseTimeWithDelay()
	{
		var csb = CreateConnectionStringBuilder();
		PoolName = csb.GetConnectionString(includePassword: false);

		using var connection = new MySqlConnection(csb.ConnectionString);
		await connection.OpenAsync(TestContext.Current.CancellationToken);
		await Task.Delay(500, TestContext.Current.CancellationToken);
		connection.Close();

		var time = Assert.Single(GetAndClearMeasurements("db.client.connections.use_time"));
		Assert.InRange(time, 0.45, 0.6);
	}
}
