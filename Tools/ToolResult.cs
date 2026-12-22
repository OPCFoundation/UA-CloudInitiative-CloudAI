using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Opc.Ua.Cloud.AI.Tools
{
    /// <summary>
    /// Shapes tool return values.
    ///
    /// <para>
    /// Everything a tool returns is injected into a language model's context window, so two
    /// things matter beyond correctness: the payload must be bounded, and a failure must read
    /// as an instruction rather than a stack trace. <see cref="JsonCapped"/> handles the first
    /// by truncating long arrays and saying so explicitly - a silently shortened list would
    /// lead the model to conclude the plant has fewer assets than it does.
    /// </para>
    /// </summary>
    internal static class ToolResult
    {
        /// <summary>Roughly 15,000 tokens.</summary>
        private const int MaxRowCharacters = 60_000;

        private static readonly JsonSerializerOptions Options = new()
        {
            WriteIndented = false,

            // The default encoder protects HTML pages. Here it would only turn "->" in a Cypher
            // pattern into "-\u003E".
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        public static string Json(object value)
        {
            return JsonSerializer.Serialize(value, Options);
        }

        /// <summary>
        /// Serializes query rows. Limits both their number and their total size, because a single
        /// row can already contain a large list or a whole path.
        /// </summary>
        /// <param name="moreAvailable">True when the query itself already left out rows.</param>
        public static string RowsCapped(IReadOnlyList<JsonObject> rows, IReadOnlyList<string> notes, int maxItems, bool moreAvailable = false)
        {
            StringBuilder items = new();
            int returned = 0;
            foreach (JsonObject row in rows.Take(maxItems))
            {
                string json = row.ToJsonString(Options);
                if (items.Length + json.Length > MaxRowCharacters)
                {
                    break;
                }

                items.Append(returned == 0 ? string.Empty : ",").Append(json);
                returned++;
            }

            string total = moreAvailable ? $"more than {rows.Count}" : rows.Count.ToString();
            bool truncated = moreAvailable || (returned < rows.Count);
            List<string> allNotes = [.. notes];
            if ((returned == 0) && (rows.Count > 0) && (maxItems > 0))
            {
                allNotes.Insert(0, "The first row alone is too large to return. Return individual properties instead of whole nodes or paths, and avoid collect() over many nodes.");
            }
            else if (truncated)
            {
                allNotes.Insert(0, $"Only the first {returned} of {total} rows are shown. Narrow the query, or return fewer properties, to see the rest.");
            }

            return $"{{\"truncated\":{(truncated ? "true" : "false")},\"returned\":{returned}," +
                   (moreAvailable ? string.Empty : $"\"total\":{total},") +
                   (allNotes.Count > 0 ? $"\"notes\":{Json(allNotes)}," : string.Empty) +
                   $"\"rows\":[{items}]}}";
        }

        public static string Json(JsonElement element)
        {
            return (element.ValueKind == JsonValueKind.Undefined)
                ? "{}"
                : element.GetRawText();
        }

        /// <summary>
        /// Serializes a payload, truncating the largest array in it to <paramref name="maxItems"/>
        /// and appending an explicit note when it does.
        /// </summary>
        public static string JsonCapped(JsonElement element, int maxItems)
        {
            if (element.ValueKind == JsonValueKind.Undefined)
            {
                return "{}";
            }

            // Top-level array: cap directly.
            if (element.ValueKind == JsonValueKind.Array)
            {
                int total = element.GetArrayLength();
                if (total <= maxItems)
                {
                    return element.GetRawText();
                }

                string items = string.Join(",", element.EnumerateArray().Take(maxItems).Select(e => e.GetRawText()));
                return $"{{\"truncated\":true,\"returned\":{maxItems},\"total\":{total}," +
                       $"\"note\":\"Only the first {maxItems} of {total} items are shown. Narrow the query to see the rest.\"," +
                       $"\"items\":[{items}]}}";
            }

            // Object wrapping a result array (the I3X {success, result:[...]} envelope).
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    if ((property.Value.ValueKind == JsonValueKind.Array) &&
                        (property.Value.GetArrayLength() > maxItems))
                    {
                        int total = property.Value.GetArrayLength();
                        string items = string.Join(",", property.Value.EnumerateArray().Take(maxItems).Select(e => e.GetRawText()));
                        return $"{{\"truncated\":true,\"returned\":{maxItems},\"total\":{total}," +
                               $"\"note\":\"Only the first {maxItems} of {total} '{property.Name}' entries are shown. Narrow the query to see the rest.\"," +
                               $"\"{property.Name}\":[{items}]}}";
                    }
                }
            }

            return element.GetRawText();
        }

        /// <summary>
        /// A non-exceptional message telling the model what went wrong and what to do instead.
        /// </summary>
        public static string Guidance(string message)
        {
            return JsonSerializer.Serialize(new { success = false, guidance = message }, Options);
        }
    }
}
