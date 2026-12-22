using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Opc.Ua.Cloud.AI.Configuration;

namespace Opc.Ua.Cloud.AI.Clients
{
    /// <summary>
    /// Client for the Neo4j Query API (<c>POST /db/{database}/query/v2</c>, Neo4j 5.19 or later).
    ///
    /// <para>
    /// The graph holds what the time series cannot: which OPC UA node, information model and
    /// ISA-95 equipment a published value belongs to. It contains no telemetry.
    /// </para>
    /// <para>
    /// Every statement runs in the READ access mode, in which Neo4j rejects all writes,
    /// including user management. Statements that were not written in this code base must also
    /// pass <see cref="ReadOnlyCypher"/> first.
    /// </para>
    /// </summary>
    public sealed class Neo4jClient
    {
        /// <summary>Largest response accepted from Neo4j, before any capping for the model.</summary>
        public const int MaxResponseBytes = 8 * 1024 * 1024;

        public const string HttpClientName = "neo4j";

        private const string QueryIdParameter = "uaCloudAIQueryId";

        private static readonly TimeSpan TerminateTimeout = TimeSpan.FromSeconds(10);

        private readonly HttpClient _http;
        private readonly ServerSettings _settings;
        private readonly ILogger<Neo4jClient> _logger;
        private readonly string _path;

        public Neo4jClient(IHttpClientFactory factory, ServerSettings settings, ILogger<Neo4jClient> logger)
        {
            _http = factory.CreateClient(HttpClientName);
            _settings = settings;
            _logger = logger;
            _path = "db/" + Uri.EscapeDataString(settings.Neo4jDatabase) + "/query/v2";
        }

        /// <summary>
        /// Runs a read-only statement and returns its rows as objects keyed by column name.
        /// </summary>
        public async Task<Neo4jResult> QueryAsync(string statement, IReadOnlyDictionary<string, object?>? parameters, CancellationToken ct)
        {
            // Neo4j keeps executing a statement after the HTTP client has gone away. The id
            // makes it possible to find and stop it again.
            string queryId = Guid.NewGuid().ToString("N");
            Dictionary<string, object?> allParameters = new(parameters ?? new Dictionary<string, object?>())
            {
                [QueryIdParameter] = queryId
            };

            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(_settings.Neo4jQueryTimeoutSeconds));

            JsonNode? response;
            try
            {
                response = await SendAsync(statement, allParameters, "READ", timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await TerminateAsync(queryId).ConfigureAwait(false);
                throw;
            }
            catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
            {
                await TerminateAsync(queryId).ConfigureAwait(false);
                throw;
            }

            string[] fields = response?["data"]?["fields"]?.AsArray().Select(f => f!.GetValue<string>()).ToArray() ?? [];
            List<JsonObject> rows = [];
            foreach (JsonNode? values in response?["data"]?["values"]?.AsArray() ?? [])
            {
                JsonObject row = [];
                for (int i = 0; i < fields.Length; i++)
                {
                    row[fields[i]] = Simplify(values![i]);
                }

                rows.Add(row);
            }

            // For example "the label X does not exist", which explains an empty result.
            string[] notifications = response?["notifications"]?.AsArray()
                .Select(n => n?["description"]?.GetValue<string>())
                .OfType<string>()
                .Distinct()
                .Take(5)
                .ToArray() ?? [];

            return new Neo4jResult(rows, notifications);
        }

        private async Task<JsonNode?> SendAsync(string statement, object parameters, string accessMode, CancellationToken ct)
        {
            using HttpRequestMessage request = new(HttpMethod.Post, _path)
            {
                Content = JsonContent.Create(new { statement, parameters, accessMode })
            };
            request.Headers.Accept.ParseAdd("application/json");

            using HttpResponseMessage response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            string content = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            JsonNode? body = null;
            try
            {
                body = string.IsNullOrWhiteSpace(content) ? null : JsonNode.Parse(content);
            }
            catch (JsonException) when (!response.IsSuccessStatusCode)
            {
                // An error page from something in between; reported below.
            }

            // An error that occurs while the statement runs is reported with a success status.
            JsonNode? error = body is JsonObject ? body["errors"]?.AsArray().FirstOrDefault() : null;
            if (!response.IsSuccessStatusCode || (error != null))
            {
                string code = error?["code"]?.GetValue<string>() ?? string.Empty;
                string message = error?["message"]?.GetValue<string>() ?? Truncate(content);
                _logger.LogWarning("Neo4j returned {Status} {Code}: {Message}", (int)response.StatusCode, code, Truncate(message));
                throw new Neo4jRequestException((int)response.StatusCode, code, Truncate(message));
            }

            return body;
        }

        private async Task TerminateAsync(string queryId)
        {
            try
            {
                using CancellationTokenSource timeout = new(TerminateTimeout);
                await SendAsync(
                    $"SHOW TRANSACTIONS YIELD transactionId AS id, parameters WHERE parameters.{QueryIdParameter} = $target " +
                    "TERMINATE TRANSACTIONS id YIELD message RETURN message",
                    new { target = queryId },
                    "READ",
                    timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or Neo4jRequestException or JsonException)
            {
                _logger.LogWarning("Could not stop an abandoned Neo4j query: {Message}", ex.Message);
            }
        }

        /// <summary>
        /// Shortens nodes and relationships. Neo4j calls its internal ids "elementId", which a
        /// model would confuse with the I3X elementId, so they are also renamed.
        /// </summary>
        private static JsonNode? Simplify(JsonNode? value)
        {
            switch (value)
            {
                case JsonArray array:
                    return new JsonArray(array.Select(Simplify).ToArray());

                case JsonObject o when (o.Count == 3) && o.ContainsKey("elementId") && o.ContainsKey("labels") && o.ContainsKey("properties"):
                    return new JsonObject
                    {
                        ["neo4jId"] = ShortId(o["elementId"]),
                        ["labels"] = o["labels"]!.DeepClone(),
                        ["properties"] = Simplify(o["properties"])
                    };

                case JsonObject o when o.ContainsKey("elementId") && o.ContainsKey("startNodeElementId") && o.ContainsKey("endNodeElementId"):
                    return new JsonObject
                    {
                        ["type"] = o["type"]?.DeepClone(),
                        ["fromNeo4jId"] = ShortId(o["startNodeElementId"]),
                        ["toNeo4jId"] = ShortId(o["endNodeElementId"]),
                        ["properties"] = Simplify(o["properties"])
                    };

                case JsonObject o:
                    return new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, Simplify(p.Value))));

                default:
                    return value?.DeepClone();
            }
        }

        // "4:<database uuid>:880" -> "880"
        private static string? ShortId(JsonNode? elementId)
        {
            string? id = elementId?.ToString();
            return id?[(id.LastIndexOf(':') + 1)..];
        }

        private static string Truncate(string value) =>
            (value.Length <= 500) ? value : value[..500] + "...";
    }

    public sealed record Neo4jResult(IReadOnlyList<JsonObject> Rows, IReadOnlyList<string> Notifications);

    public sealed class Neo4jRequestException : Exception
    {
        public Neo4jRequestException(int statusCode, string code, string message)
            : base(string.IsNullOrEmpty(code) ? $"Neo4j request failed with HTTP {statusCode}: {message}" : $"{code}: {message}")
        {
            StatusCode = statusCode;
            Code = code;
        }

        public int StatusCode { get; }

        /// <summary>The Neo4j status code, such as Neo.ClientError.Statement.SyntaxError.</summary>
        public string Code { get; }
    }
}
