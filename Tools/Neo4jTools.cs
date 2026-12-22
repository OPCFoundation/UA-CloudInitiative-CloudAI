using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using Opc.Ua.Cloud.AI.Clients;
using Opc.Ua.Cloud.AI.Configuration;

namespace Opc.Ua.Cloud.AI.Tools
{
    /// <summary>
    /// MCP tools over the Neo4j graph that the Cloud Initiative Reference Solution builds from
    /// the OPC UA metadata messages, OPC UA nodesets and the ISA-95 Thing Models.
    ///
    /// Three of the tools answer the common questions with a fixed statement, so that a model
    /// does not have to know Cypher or the graph's layout. <c>neo4j_query</c> covers the rest.
    /// </summary>
    [McpServerToolType]
    public sealed class Neo4jTools
    {
        private const int MaxSearchResults = 50;

        // Most nodes carry several labels, for example UANode and UAVariable. These are the ones
        // that identify the kind of node.
        private static readonly string[] PrimaryLabels =
        [
            "Equipment", "EquipmentClass", "EquipmentProperty", "HierarchyScope", "Publisher", "UAServer",
            "DataSetWriter", "DataSetField", "UANode", "InformationModel", "ThingModel", "ThingProperty"
        ];

        private readonly Neo4jClient _client;
        private readonly ServerSettings _settings;

        public Neo4jTools(Neo4jClient client, ServerSettings settings)
        {
            _client = client;
            _settings = settings;
        }

        [McpServerTool(Name = "neo4j_describe_equipment")]
        [Description(
            "Explains what a machine or station IS and which values it publishes: its place in the ISA-95 " +
            "hierarchy, its equipment class and OPC UA type, its OPC UA server, and every published value with " +
            "data type and description. Each value comes with the 'opcUaNodeId' to pass to opcua_read_values / " +
            "opcua_read_history and the 'i3xElementId' to pass to i3x_read_current_values / i3x_read_history, so " +
            "this is the quickest way from a station name to its data. Call it without arguments to list all " +
            "equipment. It returns no live values itself.")]
        public Task<string> DescribeEquipmentAsync(
            [Description("Name of the equipment (for example 'assembly'), its path ('contoso/munich/building1/line1/assembly'), or the name or path of a line, area or site to get everything in it. Omit to list all equipment.")]
            string? equipment = null,
            [Description("Optional: only return values whose name contains this text, for example 'pressure'.")]
            string? valueName = null,
            CancellationToken cancellationToken = default)
        {
            return SafeAsync(async () =>
            {
                if (string.IsNullOrWhiteSpace(equipment) && string.IsNullOrWhiteSpace(valueName))
                {
                    Neo4jResult all = await _client.QueryAsync(
                        """
                        MATCH (e:Equipment)
                        RETURN e.id AS path, e.name AS name, e.equipmentLevel AS level,
                               COLLECT { MATCH (e)-[:definedBy]->(c:EquipmentClass) RETURN c.name } AS equipmentClasses,
                               COUNT { (e)-[:hasValuesOf]->() } AS valueCount
                        ORDER BY path
                        """,
                        null,
                        cancellationToken).ConfigureAwait(false);
                    return ToolResult.RowsCapped(all.Rows, NotesFor(all, "The graph contains no equipment yet. It is filled from the OPC UA metadata messages."), _settings.MaxResults);
                }

                // The i3xElementId follows from how Telegraf names the InfluxDB fields and how the
                // I3X server builds its ids: "<DataSetWriterId>::Payload_<field>_Value".
                Neo4jResult result = await _client.QueryAsync(
                    """
                    MATCH (e:Equipment)
                    WHERE $equipment IS NULL
                       OR toLower(e.id) = $equipment
                       OR toLower(e.id) STARTS WITH $equipment + '/'
                       OR $equipment IN split(toLower(e.id), '/')
                    WITH e, COUNT {
                      MATCH (e)-[:hasValuesOf]->(p:EquipmentProperty)
                      WHERE $valueName IS NULL OR toLower(p.name) CONTAINS $valueName
                    } AS matchingValues
                    WHERE $valueName IS NULL OR matchingValues > 0
                    RETURN e.id AS path, e.name AS name, e.equipmentLevel AS level,
                           COLLECT {
                             MATCH (scope:HierarchyScope)-[:site|area|workCenter|workUnit*0..4]->(:HierarchyScope)<-[:hierarchyScopeRel]-(e)
                             RETURN scope.equipmentLevel + ': ' + scope.name ORDER BY size(scope.id)
                           } AS location,
                           COLLECT {
                             MATCH (e)-[:definedBy]->(c:EquipmentClass)
                             OPTIONAL MATCH (c)-[:MAPS_TO]->(t:UANode)
                             RETURN {name: c.name, opcUaTypeNodeId: t.nodeId, description: t.description}
                           } AS equipmentClasses,
                           COLLECT { MATCH (e)-[:INSTANCE_OF]->(m:ThingModel) RETURN m.id } AS thingModels,
                           COLLECT { MATCH (s:UAServer)-[:REPRESENTS]->(e) RETURN s.applicationUri } AS opcUaServers,
                           matchingValues AS valueCount,
                           COLLECT {
                             MATCH (e)-[:hasValuesOf]->(p:EquipmentProperty)-[:SOURCED_FROM]->(f:DataSetField)<-[:HAS_FIELD]-(w:DataSetWriter)
                             WHERE $valueName IS NULL OR toLower(p.name) CONTAINS $valueName
                             OPTIONAL MATCH (w)-[:DESCRIBES]->(n:UANode)
                             RETURN {
                               name: p.name, dataType: f.dataType,
                               description: coalesce(CASE f.description WHEN '' THEN null ELSE f.description END, n.description),
                               opcUaNodeId: w.dataSetName,
                               i3xElementId: toString(w.dataSetWriterId) + '::Payload_' + f.name + '_Value',
                               metadataLastSeen: w.lastSeen
                             } ORDER BY p.name LIMIT toInteger($maxValues)
                           } AS values
                    ORDER BY path
                    """,
                    new Dictionary<string, object?>
                    {
                        ["equipment"] = Normalize(equipment)?.Trim('/'),
                        ["valueName"] = Normalize(valueName),
                        ["maxValues"] = _settings.MaxResults
                    },
                    cancellationToken).ConfigureAwait(false);

                List<string> notes = NotesFor(result, "No equipment matches. Call neo4j_describe_equipment without arguments to list all equipment, or use neo4j_search.");
                if (result.Rows.Any(r => (r["valueCount"]?.GetValue<long>() ?? 0) > _settings.MaxResults))
                {
                    notes.Add($"At most {_settings.MaxResults} values per equipment are listed; 'valueCount' is the real number. Use valueName to narrow the list.");
                }

                return ToolResult.RowsCapped(result.Rows, notes, _settings.MaxResults);
            });
        }

        [McpServerTool(Name = "neo4j_search")]
        [Description(
            "Finds nodes of the plant's knowledge graph by a piece of text in their name, title, description or " +
            "identifier. Use it when you know a word but not where it belongs: it searches equipment, published " +
            "values, OPC UA nodes and types from the nodesets, OPC UA servers, and the ISA-95 models and their " +
            "properties. Every hit has its labels (what kind of node it is) and its 'key'.")]
        public Task<string> SearchAsync(
            [Description("Text to look for, not case-sensitive, for example 'pressure' or 'StationType'.")]
            string text,
            [Description("Optional: only return this kind of node, for example Equipment, EquipmentProperty, UANode, UAServer, ThingModel or ThingProperty.")]
            string? label = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return Task.FromResult(ToolResult.Guidance("No search text supplied."));
            }

            return SafeAsync(async () =>
            {
                int limit = Math.Min(MaxSearchResults, _settings.MaxResults);

                // One more than the limit, to notice when there would have been more.
                Neo4jResult result = await _client.QueryAsync(
                    """
                    MATCH (n)
                    WHERE $label IS NULL OR any(l IN labels(n) WHERE toLower(l) = $label)
                    WITH n, coalesce(n.id, n.nodeId, n.applicationUri, n.modelUri) AS key
                    WITH n, key, CASE
                      WHEN toLower(n.name) = $text THEN 0
                      WHEN toLower(n.name) CONTAINS $text OR toLower(n.title) CONTAINS $text THEN 1
                      WHEN toLower(n.description) CONTAINS $text THEN 2
                      WHEN toLower(key) CONTAINS $text THEN 3
                    END AS rank
                    WHERE rank IS NOT NULL
                    RETURN labels(n) AS labels, n.name AS name, n.title AS title, n.description AS description, key
                    ORDER BY rank, name, key
                    LIMIT toInteger($limit)
                    """,
                    new Dictionary<string, object?>
                    {
                        ["text"] = Normalize(text),
                        ["label"] = Normalize(label),
                        ["limit"] = limit + 1
                    },
                    cancellationToken).ConfigureAwait(false);

                return ToolResult.RowsCapped(
                    result.Rows.Take(limit).ToList(),
                    NotesFor(result, "Nothing in the graph matches. Try a shorter text, or leave out the label."),
                    limit,
                    moreAvailable: result.Rows.Count > limit);
            });
        }

        [McpServerTool(Name = "neo4j_get_schema")]
        [Description(
            "Describes the knowledge graph: the node labels with their properties, the relationships between them, " +
            "how the parts are connected, and example queries. ALWAYS call this before neo4j_query, because " +
            "guessed labels or relationship names just return nothing.")]
        public Task<string> GetSchemaAsync(CancellationToken cancellationToken)
        {
            return SafeAsync(async () =>
            {
                Dictionary<string, object?> parameters = new() { ["primary"] = PrimaryLabels };

                Neo4jResult nodes = await _client.QueryAsync(
                    """
                    MATCH (n)
                    WITH n, coalesce([l IN labels(n) WHERE l IN $primary][0], labels(n)[0]) AS label
                    WITH label, count(n) AS count, collect(DISTINCT keys(n)) AS keySets, collect(DISTINCT labels(n)) AS labelSets
                    RETURN label, count,
                           COLLECT { UNWIND keySets AS keySet UNWIND keySet AS key RETURN DISTINCT key ORDER BY key } AS properties,
                           COLLECT { UNWIND labelSets AS labelSet UNWIND labelSet AS l WITH DISTINCT l WHERE l <> label RETURN l ORDER BY l } AS additionalLabels
                    ORDER BY label
                    """,
                    parameters,
                    cancellationToken).ConfigureAwait(false);

                Neo4jResult relationships = await _client.QueryAsync(
                    """
                    MATCH (a)-[r]->(b)
                    WITH coalesce([l IN labels(a) WHERE l IN $primary][0], labels(a)[0]) AS source,
                         coalesce([l IN labels(b) WHERE l IN $primary][0], labels(b)[0]) AS target, type(r) AS type
                    WITH DISTINCT source, target, type ORDER BY type
                    RETURN source AS `from`, target AS `to`, collect(type) AS types
                    ORDER BY `from`, `to`
                    """,
                    parameters,
                    cancellationToken).ConfigureAwait(false);

                if (nodes.Rows.Count == 0)
                {
                    return ToolResult.Guidance("The graph is empty. It is filled by the neo4j-seed Job and by the OPC UA metadata messages.");
                }

                return ToolResult.Json(new
                {
                    howItFitsTogether = new[]
                    {
                        "What a value means: (Equipment)-[:hasValuesOf]->(EquipmentProperty)-[:SOURCED_FROM]->(DataSetField)<-[:HAS_FIELD]-(DataSetWriter)-[:DESCRIBES]->(UANode)-[:IN_NAMESPACE]->(InformationModel).",
                        "Where equipment is: (Equipment)-[:hierarchyScopeRel]->(HierarchyScope). Scopes are connected downwards: (Enterprise)-[:site]->(Site)-[:area]->(Area)-[:workCenter]->(ProductionLine)-[:workUnit]->(WorkCell).",
                        "What kind of equipment it is: (Equipment)-[:definedBy]->(EquipmentClass)-[:MAPS_TO]->(UANode), the OPC UA object type from the nodeset.",
                        "The ISA-95 meaning: anything with [:INSTANCE_OF] points to a ThingModel, which has [:HAS_PROPERTY] ThingProperty and is linked to other ThingModels.",
                        "DataSetWriter.dataSetName is the nodeId for the opcua_ tools. The graph contains no measured values."
                    },
                    nodes = nodes.Rows,
                    relationships = relationships.Rows,
                    exampleQueries = new[]
                    {
                        "MATCH (e:Equipment)-[:definedBy]->(:EquipmentClass)-[:MAPS_TO]->(t:UANode) RETURN t.name AS opcUaType, collect(e.name) AS equipment",
                        "MATCH (l:ProductionLine {name: 'line1'})-[:workUnit]->(:WorkCell)<-[:hierarchyScopeRel]-(e:Equipment)-[:hasValuesOf]->(p) RETURN p.name AS value, collect(e.name) AS publishedBy ORDER BY value",
                        "MATCH (v:UAVariable) WHERE v.source = 'nodeset' AND v.modellingRule IS NULL AND NOT (v)<-[:DESCRIBES]-(:DataSetWriter) RETURN v.name AS neverPublished, v.nodeId AS nodeId",
                        "MATCH (m:ThingModel {name: 'Equipment'})-[r]->(t:ThingModel) RETURN type(r) AS relationship, t.name AS model"
                    }
                });
            });
        }

        [McpServerTool(Name = "neo4j_query")]
        [Description(
            "Runs a read-only Cypher query on the knowledge graph (Neo4j 5) for questions the other neo4j_ tools do " +
            "not answer, such as comparing stations, following relationships over several steps, or finding values " +
            "that no station publishes. Call neo4j_get_schema first. Return named properties rather than whole nodes, " +
            "and use LIMIT. Writing, LOAD CSV and procedure calls are refused. The graph has no measured values; read " +
            "those with the i3x_ or opcua_ tools.")]
        public Task<string> QueryAsync(
            [Description("One Cypher statement starting with MATCH, OPTIONAL MATCH, WITH, UNWIND, RETURN or CALL { }, for example: MATCH (e:Equipment)-[:hasValuesOf]->(p) RETURN e.name, collect(p.name) LIMIT 20")]
            string cypher,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(cypher))
            {
                return Task.FromResult(ToolResult.Guidance("No Cypher statement supplied. Call neo4j_get_schema for examples."));
            }

            string? violation = ReadOnlyCypher.GetViolation(cypher);
            if (violation != null)
            {
                return Task.FromResult(ToolResult.Guidance(violation));
            }

            return SafeAsync(async () =>
            {
                Neo4jResult result = await _client.QueryAsync(cypher, null, cancellationToken).ConfigureAwait(false);
                return ToolResult.RowsCapped(
                    result.Rows,
                    NotesFor(result, "The query returned no rows. Check labels, relationship types and their direction with neo4j_get_schema."),
                    _settings.MaxResults);
            });
        }

        private static string? Normalize(string? value) =>
            string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant();

        private static List<string> NotesFor(Neo4jResult result, string whenEmpty)
        {
            List<string> notes = [.. result.Notifications];
            if (result.Rows.Count == 0)
            {
                notes.Add(whenEmpty);
            }

            return notes;
        }

        /// <summary>
        /// Turns failures into a description the model can act on, rather than letting an
        /// exception surface as an opaque MCP protocol error.
        /// </summary>
        private async Task<string> SafeAsync(Func<Task<string>> action)
        {
            try
            {
                return await action().ConfigureAwait(false);
            }
            catch (Neo4jRequestException ex) when (ex.StatusCode == 401)
            {
                return ToolResult.Guidance(
                    "Neo4j rejected the credentials (HTTP 401). NEO4J_USERNAME / NEO4J_PASSWORD of this server do not " +
                    "match the Neo4j deployment. Do not retry: Neo4j locks the user for a while after several failed logins.");
            }
            catch (Neo4jRequestException ex) when (ex.Code == "Neo.ClientError.Statement.AccessMode")
            {
                return ToolResult.Guidance("The graph is read-only for this server; the statement tried to change it. Nothing was changed.");
            }
            catch (Neo4jRequestException ex)
            {
                return ToolResult.Guidance(ex.Message);
            }
            catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
            {
                return ToolResult.Guidance("The result was too large and was discarded. Return named properties instead of whole nodes, and add a LIMIT.");
            }
            catch (HttpRequestException ex)
            {
                return ToolResult.Guidance(
                    "Could not reach Neo4j: " + ex.Message + ". Check NEO4J_BASE_URL and that the neo4j container is " +
                    "running. The i3x_ and opcua_ tools do not depend on it and can still be used.");
            }
            catch (OperationCanceledException)
            {
                return ToolResult.Guidance(
                    $"The graph query did not finish within {_settings.Neo4jQueryTimeoutSeconds} seconds and was stopped. " +
                    "Start from a specific node, limit the length of variable paths, and add a LIMIT.");
            }
            catch (JsonException)
            {
                return ToolResult.Guidance("NEO4J_BASE_URL did not answer like the Neo4j Query API. Neo4j 5.19 or later is required.");
            }
        }
    }
}
