using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Soenneker.Runners.Telnyx.OpenApiClient.Utils;

[JsonSourceGenerationOptions(WriteIndented = false)]
[JsonSerializable(typeof(JsonNode))]
internal partial class SpecificationJsonContext : JsonSerializerContext
{
}
