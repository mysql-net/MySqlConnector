[assembly: AssemblyFixture(typeof(MySqlConnector.Tests.ThreadPoolFixture))]

namespace MySqlConnector.Tests;

// xunit runs one test collection per CPU in parallel, and a synchronous test that's waiting for FakeMySqlServer blocks a thread
// pool thread. This exhausts the default minimum (one thread per CPU), after which the thread pool only adds one or two threads
// per second; in the meantime, timer callbacks and socket continuations are delayed, which fails tests that measure elapsed time.
// The fixed minimum is for machines with few CPUs, where the threads used by timers and FakeMySqlServer outnumber the tests.
public sealed class ThreadPoolFixture
{
	public ThreadPoolFixture()
	{
		ThreadPool.GetMinThreads(out _, out var completionPortThreads);
		ThreadPool.SetMinThreads(Math.Max(32, Environment.ProcessorCount * 4), completionPortThreads);
	}
}
