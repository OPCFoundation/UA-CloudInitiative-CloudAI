using System.Text.RegularExpressions;

namespace Opc.Ua.Cloud.AI.Clients
{
    /// <summary>
    /// Decides whether a Cypher statement written by a language model may be sent to Neo4j.
    ///
    /// <para>
    /// Neo4j itself refuses every WRITE, because <see cref="Neo4jClient"/> asks for the READ
    /// access mode. That is not enough for "harmless": in READ mode Neo4j 5 still executes
    /// LOAD CSV (which fetches any URL the database can reach), procedures such as
    /// dbms.killConnection, and SHOW / TERMINATE commands. Neo4j Community Edition has no
    /// roles that could forbid them, so they are refused here.
    /// </para>
    /// <para>
    /// The checks deliberately look at the raw text, including comments and string literals.
    /// Telling these apart would need a complete Cypher lexer, and any mistake in it would be
    /// a way around the check. The price is that a harmless statement is sometimes refused.
    /// </para>
    /// </summary>
    internal static class ReadOnlyCypher
    {
        // Far more than a sensible query needs; keeps the checks below fast.
        private const int MaxLength = 10_000;

        private const RegexOptions Options =
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;

        // Whitespace and comments. Atomic, so that the engine cannot backtrack into a comment
        // and take a character inside it for the token that follows.
        private const string Trivia = @"(?>(?:\s+|/\*[\s\S]*?\*/|//[^\r\n]*)*)";

        private static readonly Regex AllowedStart = new(
            @"\A" + Trivia + @"(?:MATCH|OPTIONAL|WITH|UNWIND|RETURN|CALL)(?![\p{L}\p{N}_$])", Options);

        // CALL { ... } and CALL (x) { ... } are subqueries; CALL some.name is a procedure.
        private static readonly Regex ProcedureCall = new(
            @"(?<![\p{L}_])CALL(?![\p{L}\p{N}_$])(?!" + Trivia + @"[\{\(])", Options);

        private static readonly Regex LoadKeyword = new(@"(?<![\p{L}_])LOAD(?![\p{L}\p{N}_$])", Options);

        private static readonly Regex CsvKeyword = new(@"(?<![\p{L}_])CSV(?![\p{L}\p{N}_$])", Options);

        /// <summary>
        /// Returns null when the statement may run, otherwise the reason why not, worded so that
        /// a model can correct the statement.
        /// </summary>
        public static string? GetViolation(string statement)
        {
            if (statement.Length > MaxLength)
            {
                return $"The statement is longer than {MaxLength} characters. Split it into smaller queries.";
            }

            // Neo4j replaces \uXXXX everywhere, even inside keywords, before it parses the text.
            if (statement.Contains(@"\u", StringComparison.OrdinalIgnoreCase))
            {
                return @"Unicode escapes (\uXXXX) are not allowed. Write the characters themselves.";
            }

            if (!AllowedStart.IsMatch(statement))
            {
                return "Only read queries are allowed. The statement has to start with MATCH, OPTIONAL MATCH, " +
                       "WITH, UNWIND, RETURN or a CALL { } subquery. To see what the graph contains use neo4j_get_schema.";
            }

            if (ProcedureCall.IsMatch(statement))
            {
                return "Calling procedures is not allowed, only CALL { } subqueries are. For labels, properties and " +
                       "relationship types use neo4j_get_schema. If 'call' is only a search text here, use neo4j_search.";
            }

            if (LoadKeyword.IsMatch(statement) && CsvKeyword.IsMatch(statement))
            {
                return "LOAD CSV is not allowed. Only data that is already in the graph can be queried.";
            }

            return null;
        }
    }
}
