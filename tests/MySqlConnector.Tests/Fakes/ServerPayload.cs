#nullable enable

using MySqlConnector.Protocol;
using MySqlConnector.Protocol.Payloads;
using MySqlConnector.Protocol.Serialization;

namespace MySqlConnector.Tests.Fakes;

// Creates the payloads that a server sends to a client; send them with FakeMySqlServerConnection.SendAsync.
internal static class ServerPayload
{
	public static byte[] Ok(ushort warningCount = 0) =>
		Create(writer =>
		{
			writer.Write(OkPayload.Signature);
			writer.Write((byte) 0); // 0 rows affected
			writer.Write((byte) 0); // last insert ID
			writer.Write((ushort) 0); // server status
			writer.Write(warningCount);
		});

	public static byte[] Error(string message = "An unknown error occurred", MySqlErrorCode errorCode = MySqlErrorCode.UnknownError, string sqlState = "ERROR") =>
		Create(writer =>
		{
			writer.Write(ErrorPayload.Signature);
			writer.Write((ushort) errorCode);
			writer.Write("#" + sqlState);
			writer.Write(message);
		});

	public static byte[] Eof(bool moreResults = false) =>
		Create(writer =>
		{
			writer.Write(EofPayload.Signature);
			writer.Write((ushort) 0); // warning count
			writer.Write((ushort) (moreResults ? ServerStatus.AutoCommit | ServerStatus.MoreResultsExist : ServerStatus.AutoCommit));
		});

	public static byte[] AuthSwitchRequest(string name, byte[] data) =>
		Create(writer =>
		{
			writer.Write(AuthenticationMethodSwitchRequestPayload.Signature);
			writer.WriteNullTerminatedString(name);
			writer.Write(data.AsSpan()); // auth plugin data
			writer.Write((byte) 0);
		});

	public static byte[] ColumnDefinition(string name, ColumnType columnType, ColumnFlags flags = ColumnFlags.NotNull, byte decimals = 0) =>
		Create(writer =>
		{
			writer.WriteLengthEncodedString("def"); // catalog
			writer.WriteLengthEncodedString(""); // schema
			writer.WriteLengthEncodedString(""); // table
			writer.WriteLengthEncodedString(""); // physical table
			writer.WriteLengthEncodedString(name);
			writer.WriteLengthEncodedString(""); // physical name
			writer.Write((byte) 0x0C); // length of fixed-length fields
			writer.Write((ushort) CharacterSet.Binary);
			writer.Write(1u); // column length
			writer.Write((byte) columnType);
			writer.Write((ushort) flags);
			writer.Write(decimals);
			writer.Write((ushort) 0); // reserved
		});

	// A row in the text protocol.
	public static byte[] Row(params string[] values) =>
		Create(writer =>
		{
			foreach (var value in values)
				writer.WriteLengthEncodedString(value);
		});

	// All the payloads for a result set in the text protocol; 'columns' are created by ColumnDefinition.
	public static byte[][] ResultSet(byte[][] columns, string[][] rows, bool moreResults = false) =>
		[[(byte) columns.Length], .. columns, Eof(), .. rows.Select(Row), Eof(moreResults)];

	public static byte[] Create(Action<ByteBufferWriter> write)
	{
		var writer = new ByteBufferWriter();
		write(writer);
		using var payload = writer.ToPayloadData(); // returns the writer's buffer to the pool
		return payload.Span.ToArray();
	}
}
