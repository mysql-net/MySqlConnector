using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;

namespace MySqlConnector.Tests;

public class MySqlDataSourceTests
{
	[Fact]
	public async Task DisposeStopsPeriodicPasswordProvider()
	{
		var loggerProvider = new FakeLoggerProvider();
		using var loggerFactory = new LoggerFactory([loggerProvider]);
		var callCount = 0;
		var dataSource = new MySqlDataSourceBuilder("Server=localhost;User ID=test")
			.UseLoggerFactory(loggerFactory)
			.UsePeriodicPasswordProvider((_, _) =>
			{
				Interlocked.Increment(ref callCount);
				return new ValueTask<string>("password");
			}, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10))
			.Build();

		// wait for the timer to refresh the password at least once
		while (Volatile.Read(ref callCount) < 2)
			await Task.Delay(10, TestContext.Current.CancellationToken);

		dataSource.Dispose();

		await Task.Delay(250, TestContext.Current.CancellationToken);
		Assert.DoesNotContain(loggerProvider.Collector.GetSnapshot(), x => x.Level >= LogLevel.Error);
	}

	[Fact]
	public async Task DisposeDuringPeriodicPasswordProviderCall()
	{
		var loggerProvider = new FakeLoggerProvider();
		using var loggerFactory = new LoggerFactory([loggerProvider]);
		var providerStarted = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
		var providerCanceled = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
		var dataSource = new MySqlDataSourceBuilder("Server=localhost;User ID=test")
			.UseLoggerFactory(loggerFactory)
			.UsePeriodicPasswordProvider(async (_, cancellationToken) =>
			{
				providerStarted.TrySetResult(null);
				try
				{
					await Task.Delay(Timeout.Infinite, cancellationToken);
				}
				finally
				{
					providerCanceled.TrySetResult(null);
				}
				return "password";
			}, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10))
			.Build();

		await providerStarted.Task;
		dataSource.Dispose();
		await providerCanceled.Task;

		await Task.Delay(250, TestContext.Current.CancellationToken);
		Assert.DoesNotContain(loggerProvider.Collector.GetSnapshot(), x => x.Level >= LogLevel.Error);
	}
}
