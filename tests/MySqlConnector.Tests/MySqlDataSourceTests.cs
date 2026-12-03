using Microsoft.Extensions.Logging;

namespace MySqlConnector.Tests;

public class MySqlDataSourceTests
{
	[Fact]
	public async Task DisposedDataSourceDoesNotRefreshPassword()
	{
		var loggerProvider = new CountingLoggerProvider();
		var loggerFactory = new CountingLoggerFactory(loggerProvider);

		var refreshCount = 0;
		var dataSource = new MySqlDataSourceBuilder("Server=localhost;User ID=test")
			.UseLoggerFactory(loggerFactory)
			.UsePeriodicPasswordProvider((_, _) =>
			{
				Interlocked.Increment(ref refreshCount);
				return new ValueTask<string>("password");
			}, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100))
			.Build();

		// wait for the initial refresh plus at least one timer-scheduled refresh
		var stopwatch = Stopwatch.StartNew();
		while (Volatile.Read(ref refreshCount) < 2 && stopwatch.Elapsed < TimeSpan.FromSeconds(10))
			await Task.Delay(10, TestContext.Current.CancellationToken);
		Assert.True(Volatile.Read(ref refreshCount) >= 2, "The periodic password provider was not invoked twice before disposal.");
		Assert.Equal(0, loggerProvider.PeriodicPasswordProviderFailedCount);

		var refreshCountAtDispose = Volatile.Read(ref refreshCount);
		dataSource.Dispose();

		// the timer must not fire again: no further provider invocations and no further failure logs
		await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
		Assert.Equal(refreshCountAtDispose, Volatile.Read(ref refreshCount));
		Assert.Equal(0, loggerProvider.PeriodicPasswordProviderFailedCount);
	}

	[Fact]
	public void DoubleDisposeWithPeriodicPasswordProviderDoesNotThrow()
	{
		using var dataSource = new MySqlDataSourceBuilder("Server=localhost;User ID=test")
			.UsePeriodicPasswordProvider((_, _) => new ValueTask<string>("password"), TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(1))
			.Build();

		dataSource.Dispose();

		// the 'using' declaration disposes a second time when this test method returns;
		// no exception must be thrown
	}

	private sealed class CountingLoggerFactory(CountingLoggerProvider provider) : ILoggerFactory
	{
		public ILogger CreateLogger(string categoryName) => provider.CreateLogger(categoryName);
		public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException();
		public void Dispose()
		{
		}
	}

	private sealed class CountingLoggerProvider : ILoggerProvider
	{
		public int PeriodicPasswordProviderFailedCount => Volatile.Read(ref m_periodicPasswordProviderFailedCount);

		public ILogger CreateLogger(string categoryName) => new CountingLogger(this);
		public void Dispose()
		{
		}

		internal void IncrementPeriodicPasswordProviderFailedCount() => Interlocked.Increment(ref m_periodicPasswordProviderFailedCount);

		private sealed class CountingLogger(CountingLoggerProvider provider) : ILogger
		{
			public IDisposable BeginScope<TState>(TState state)
				where TState : notnull
			{
				return NullScope.Instance;
			}

			public bool IsEnabled(LogLevel logLevel) => true;
			public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
			{
				// 1100 is the (internal) EventIds.PeriodicPasswordProviderFailed event id
				if (eventId.Id == 1100)
					provider.IncrementPeriodicPasswordProviderFailedCount();
			}

			private sealed class NullScope : IDisposable
			{
				public static readonly NullScope Instance = new();

				public void Dispose()
				{
				}
			}
		}

		private int m_periodicPasswordProviderFailedCount;
	}
}
