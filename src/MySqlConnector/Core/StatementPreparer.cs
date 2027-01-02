using MySqlConnector.Protocol;
using MySqlConnector.Protocol.Serialization;
using MySqlConnector.Utilities;

namespace MySqlConnector.Core;

internal sealed class StatementPreparer(string commandText, MySqlParameterCollection? parameters, StatementPreparerOptions options)
{
	public StatementPreparerOptions Options { get; } = options;

	public ParsedStatements SplitStatements()
	{
		var statements = new List<ParsedStatement>();
		var statementStartEndIndexes = new List<int>();
		var writer = new ByteBufferWriter(CommandText.Length + 1);
		var parser = new PreparedCommandSqlParser(this, statements, statementStartEndIndexes, writer);
		parser.Parse(CommandText);
		for (var i = 0; i < statements.Count; i++)
#if NETSTANDARD2_1_OR_GREATER || NETCOREAPP3_1_OR_GREATER
			statements[i].StatementBytes = writer.ArraySegment[statementStartEndIndexes[i * 2]..statementStartEndIndexes[(i * 2) + 1]];
#else
			statements[i].StatementBytes = writer.ArraySegment.Slice(statementStartEndIndexes[i * 2], statementStartEndIndexes[(i * 2) + 1] - statementStartEndIndexes[i * 2]);
#endif
		return new ParsedStatements(statements, writer.ToPayloadData());
	}

	public bool ParseAndBindParameters(ByteBufferWriter writer)
	{
		if (!string.IsNullOrWhiteSpace(CommandText))
		{
			var parser = new ParameterSqlParser(this, writer);
			parser.Parse(CommandText);
			return parser.IsComplete;
		}
		return true;
	}

	private int GetParameterIndex(string name, int statementStartIndex)
	{
		var index = parameters?.NormalizedIndexOf(name) ?? -1;
		if (index == -1 && (Options & StatementPreparerOptions.AllowUserVariables) == 0 && !IsAccountManagementStatement(statementStartIndex))
			throw new MySqlException($"Parameter '{name}' must be defined. To use this as a variable, set 'Allow User Variables=true' in the connection string.");
		return index;
	}

	private bool HasParameter(string name) => (parameters?.NormalizedIndexOf(name) ?? -1) != -1;

	// MySQL doesn't allow user variables in account-management statements, so in those statements, an '@' that isn't followed by the name
	// of a parameter must be part of an account name (e.g., user@localhost or 'user' @'%') and is left as-is.
	private bool IsAccountManagementStatement(int statementStartIndex)
	{
		var sql = CommandText.AsSpan(statementStartIndex);
		var first = ReadKeyword(ref sql);
		var second = ReadKeyword(ref sql);
		return IsKeyword(first, "GRANT") || IsKeyword(first, "REVOKE") ||
			((IsKeyword(first, "CREATE") || IsKeyword(first, "DROP")) && (IsKeyword(second, "USER") || IsKeyword(second, "ROLE"))) ||
			((IsKeyword(first, "ALTER") || IsKeyword(first, "RENAME")) && IsKeyword(second, "USER")) ||
			(IsKeyword(first, "SET") && (IsKeyword(second, "PASSWORD") || IsKeyword(second, "ROLE") || IsKeyword(second, "DEFAULT"))) ||
			(IsKeyword(first, "SHOW") && (IsKeyword(second, "GRANTS") || IsKeyword(second, "CREATE")));

		static ReadOnlySpan<char> ReadKeyword(ref ReadOnlySpan<char> sql)
		{
			sql = sql.TrimStart();
			var length = 0;
			while (length < sql.Length && sql[length] is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '_')
				length++;
			var keyword = sql[..length];
			sql = sql[length..];
			return keyword;
		}

		static bool IsKeyword(ReadOnlySpan<char> word, string keyword) => word.Equals(keyword.AsSpan(), StringComparison.OrdinalIgnoreCase);
	}

	private MySqlParameter GetInputParameter(int index)
	{
		if (index >= (parameters?.Count ?? 0))
			throw new MySqlException($"Parameter index {index} is invalid when only {parameters?.Count ?? 0} parameter{(parameters?.Count == 1 ? " is" : "s are")} defined.");
		var parameter = parameters![index];
		if (parameter.Direction != ParameterDirection.Input && (Options & StatementPreparerOptions.AllowOutputParameters) == 0)
			throw new MySqlException($"Only ParameterDirection.Input is supported when CommandType is Text (parameter name: {parameter.ParameterName})");
		return parameter;
	}

	private sealed class ParameterSqlParser(StatementPreparer preparer, ByteBufferWriter writer)
		: SqlParser(preparer)
	{
		public bool IsComplete { get; private set; }

		protected override void OnStatementBegin(int index) => m_statementStartIndex = index;

		protected override void OnNamedParameter(int index, int length)
		{
			var parameterIndex = Preparer.GetParameterIndex(Preparer.CommandText.Substring(index, length), m_statementStartIndex);
			if (parameterIndex != -1)
				DoAppendParameter(parameterIndex, index, length);
		}

		protected override void OnPositionalParameter(int index)
		{
			DoAppendParameter(m_currentParameterIndex, index, 1);
			m_currentParameterIndex++;
		}

		private void DoAppendParameter(int parameterIndex, int textIndex, int textLength)
		{
			Writer.Write(Preparer.CommandText, m_lastIndex, textIndex - m_lastIndex);
			var parameter = Preparer.GetInputParameter(parameterIndex);
			parameter.AppendSqlString(Writer, Preparer.Options);
			m_lastIndex = textIndex + textLength;
		}

		protected override void OnParsed(FinalParseStates states)
		{
			Writer.Write(Preparer.CommandText, m_lastIndex, Preparer.CommandText.Length - m_lastIndex);
			if ((states & FinalParseStates.NeedsNewline) == FinalParseStates.NeedsNewline)
				Writer.Write((byte) '\n');
			if ((states & FinalParseStates.NeedsSemicolon) == FinalParseStates.NeedsSemicolon && (Preparer.Options & StatementPreparerOptions.AppendSemicolon) == StatementPreparerOptions.AppendSemicolon)
				Writer.Write((byte) ';');
			IsComplete = (states & FinalParseStates.Complete) == FinalParseStates.Complete;
		}

		private ByteBufferWriter Writer { get; } = writer;

		private int m_currentParameterIndex;
		private int m_lastIndex;
		private int m_statementStartIndex;
	}

	private sealed class PreparedCommandSqlParser(StatementPreparer preparer, List<ParsedStatement> statements, List<int> statementStartEndIndexes, ByteBufferWriter writer)
		: SqlParser(preparer)
	{
		protected override void OnStatementBegin(int index)
		{
			Statements.Add(new ParsedStatement());
			StatementStartEndIndexes.Add(Writer.Position);
			Writer.Write((byte) CommandKind.StatementPrepare);
			m_lastIndex = index;
			m_isAccountManagementStatement = Preparer.IsAccountManagementStatement(index);
		}

		protected override void OnNamedParameter(int index, int length)
		{
			var parameterName = Preparer.CommandText.Substring(index, length);
			if (!m_isAccountManagementStatement || Preparer.HasParameter(parameterName))
				DoAppendParameter(parameterName, -1, index, length);
		}

		protected override void OnPositionalParameter(int index)
		{
			DoAppendParameter(null, m_currentParameterIndex, index, 1);
			m_currentParameterIndex++;
		}

		private void DoAppendParameter(string? parameterName, int parameterIndex, int textIndex, int textLength)
		{
			// write all SQL up to the parameter
			Writer.Write(Preparer.CommandText, m_lastIndex, textIndex - m_lastIndex);
			m_lastIndex = textIndex + textLength;

			// replace the parameter with a ? placeholder
			Writer.Write((byte) '?');

			// store the parameter index
			Statements[^1].ParameterNames.Add(parameterName);
			Statements[^1].NormalizedParameterNames.Add(parameterName == null ? null : MySqlParameter.NormalizeParameterName(parameterName));
			var statement = Statements[^1];
			statement.HasOrderedParameters &= parameterIndex == statement.ParameterIndexes.Count;
			statement.ParameterIndexes.Add(parameterIndex);
		}

		protected override void OnStatementEnd(int index)
		{
			Writer.Write(Preparer.CommandText, m_lastIndex, index - m_lastIndex);
			m_lastIndex = index;
			StatementStartEndIndexes.Add(Writer.Position);
		}

		private List<ParsedStatement> Statements { get; } = statements;
		private List<int> StatementStartEndIndexes { get; } = statementStartEndIndexes;
		private ByteBufferWriter Writer { get; } = writer;

		private int m_currentParameterIndex;
		private int m_lastIndex;
		private bool m_isAccountManagementStatement;
	}

	private string CommandText { get; } = commandText;
}
