using MySqlConnector.Protocol.Payloads;

namespace MySqlConnector.Tests;

public class OkPayloadTests
{
	[Fact]
	public void ParsesValidSessionTrackingItem()
	{
		byte[] packet = [0, 0, 0, 0, 0, 0, 0, 0, 5, 1, 3, 2, (byte) 'd', (byte) 'b'];
		var payload = OkPayload.Create(packet, new SessionTrackCapabilities());
		Assert.Equal("db", payload.NewSchema);
	}

	[Fact]
	public async Task RejectsSessionTrackingLengthThatRewindsParser()
	{
		byte[] packet = [0, 0, 0, 0, 0, 0, 0, 0, 10, 127, 254, 246, 255, 255, 255, 0, 0, 0, 0];
		var parse = Task.Run(() => OkPayload.Create(packet, new SessionTrackCapabilities()));
		var completed = await Task.WhenAny(parse, Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken));
		Assert.Same(parse, completed);
		Assert.Throws<FormatException>(() => parse.GetAwaiter().GetResult());
	}

	private sealed class SessionTrackCapabilities : IServerCapabilities
	{
		public bool SupportsDeprecateEof => false;
		public bool SupportsSessionTrack => true;
	}
}
