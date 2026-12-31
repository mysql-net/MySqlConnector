namespace MySqlConnector.Tests;

public class MySqlHelperTests
{
	[Theory]
	[InlineData("", "")]
	[InlineData("test", "test")]
	[InlineData("\"", "\\\"")]
	[InlineData(@"'", @"\'")]
	[InlineData(@"\", @"\\")]
	[InlineData(@"''", @"\'\'")]
	[InlineData(@"'begin", @"\'begin")]
	[InlineData(@"end'", @"end\'")]
	[InlineData(@"mid'dle", @"mid\'dle")]
	[InlineData(@"doub''led", @"doub\'\'led")]
	[InlineData(@"'a'b'", @"\'a\'b\'")]
	public void EscapeString(string input, string expected)
	{
#pragma warning disable CS0618 // EscapeString is obsolete
		var actual = MySqlHelper.EscapeString(input);
#pragma warning restore CS0618
		Assert.Equal(expected, actual);
		if (expected == input)
			Assert.Same(input, actual);
	}
}
