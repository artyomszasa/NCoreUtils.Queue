using System.Text.Json.Serialization;

namespace NCoreUtils.Queue.Proto;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(JsonRootMediaProcessingQueueInfo))]
public sealed partial class MediaProcessingQueueSerializerContext : JsonSerializerContext { }