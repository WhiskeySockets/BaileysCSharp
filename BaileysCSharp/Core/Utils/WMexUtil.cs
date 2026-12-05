using System.Text;
using System.Text.Json;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Core.Utils.GenericUtils;
using static BaileysCSharp.Core.WABinary.Constants;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>Port of Baileys <c>Socket/mex.ts</c>: GraphQL-over-IQ (<c>w:mex</c>) queries.</summary>
    public static class WMexUtil
    {
        /// <summary>Baileys <c>wMexQuery</c> request: an <c>iq get</c> to the server whose <c>query</c> child carries <c>{"variables": ...}</c> as UTF-8 JSON.</summary>
        public static BinaryNode BuildQueryNode(object? variables, string queryId, string messageTag, JsonSerializerOptions? options = null)
        {
            var json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["variables"] = variables ?? new Dictionary<string, object?>() }, options);
            return BuildQueryNodeFromJson(Encoding.UTF8.GetBytes(json), queryId, messageTag);
        }

        /// <summary>As above with the already serialized JSON body.</summary>
        public static BinaryNode BuildQueryNodeFromJson(byte[] jsonBody, string queryId, string messageTag)
        {
            return new BinaryNode
            {
                tag = "iq",
                attrs =
                {
                    { "id", messageTag },
                    { "type", "get" },
                    { "to", S_WHATSAPP_NET },
                    { "xmlns", "w:mex" },
                },
                content = new BinaryNode[]
                {
                    new BinaryNode
                    {
                        tag = "query",
                        attrs = { { "query_id", queryId } },
                        content = jsonBody,
                    },
                },
            };
        }

        /// <summary>
        /// Baileys <c>executeWMexQuery</c>: runs the query and returns <c>data[dataPath]</c> (the whole <c>data</c> when <paramref name="dataPath"/> is
        /// empty) deserialized as <typeparamref name="T"/>. A GraphQL <c>errors</c> array fails with a <see cref="Boom"/> (status code from the first
        /// error's <c>extensions.error_code</c>, else 400); a response without the data fails with Boom 400.
        /// </summary>
        public static async Task<T?> ExecuteWMexQuery<T>(
            object? variables,
            string queryId,
            string dataPath,
            Func<BinaryNode, Task<BinaryNode>> query,
            Func<string> generateMessageTag,
            JsonSerializerOptions? options = null)
        {
            var result = await query(BuildQueryNode(variables, queryId, generateMessageTag(), options)).ConfigureAwait(false);
            return ParseWMexResult<T>(result, dataPath, options);
        }

        /// <summary>The response half of <see cref="ExecuteWMexQuery{T}"/>.</summary>
        public static T? ParseWMexResult<T>(BinaryNode result, string dataPath, JsonSerializerOptions? options = null)
        {
            var child = GetBinaryNodeChild(result, "result");
            var text = ContentToString(child?.content);
            if (!string.IsNullOrEmpty(text))
            {
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;

                if (root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("errors", out var errors)
                    && errors.ValueKind == JsonValueKind.Array
                    && errors.GetArrayLength() > 0)
                {
                    var messages = new List<string>();
                    foreach (var error in errors.EnumerateArray())
                    {
                        messages.Add(StringProperty(error, "message") is { Length: > 0 } m ? m : "Unknown error");
                    }

                    var firstError = errors[0];
                    var statusCode = 400;
                    if (firstError.ValueKind == JsonValueKind.Object
                        && firstError.TryGetProperty("extensions", out var extensions)
                        && extensions.ValueKind == JsonValueKind.Object
                        && extensions.TryGetProperty("error_code", out var code)
                        && TryGetStatusCode(code, out var parsed)
                        && parsed != 0)
                    {
                        statusCode = parsed;
                    }

                    throw new Boom($"GraphQL server error: {string.Join(", ", messages)}", new BoomData(statusCode) { Payload = firstError.Clone() });
                }

                JsonElement response;
                var found = false;
                response = default;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
                {
                    if (string.IsNullOrEmpty(dataPath))
                    {
                        response = data;
                        found = true;
                    }
                    else if (data.TryGetProperty(dataPath, out response))
                    {
                        found = true;
                    }
                }

                if (found)
                {
                    return response.Deserialize<T>(options);
                }
            }

            var path = dataPath ?? "";
            var action = (path.StartsWith("xwa2_", StringComparison.Ordinal) ? path.Substring(5) : path).Replace('_', ' ');
            throw new Boom($"Failed to {action}, unexpected response structure.", new BoomData(400) { Payload = result });
        }

        private static string? ContentToString(object? content) => content switch
        {
            byte[] bytes => Encoding.UTF8.GetString(bytes),
            string s => s,
            _ => null,
        };

        private static string? StringProperty(JsonElement element, string name)
            => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

        private static bool TryGetStatusCode(JsonElement code, out int value)
        {
            value = 0;
            return code.ValueKind switch
            {
                JsonValueKind.Number => code.TryGetInt32(out value),
                JsonValueKind.String => int.TryParse(code.GetString(), out value),
                _ => false,
            };
        }
    }
}
