namespace MySqlConnector.Protocol;

internal enum BulkIndicator : byte
{
	None = 0,
	Null = 1,
	Default = 2,
	Ignore = 3,
}
