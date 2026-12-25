namespace EpicPrefill
{
    [JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata, WriteIndented = true)]
    [JsonSerializable(typeof(ManifestResponse))]
    [JsonSerializable(typeof(OauthToken))]
    [JsonSerializable(typeof(List<Asset>))]
    [JsonSerializable(typeof(List<PlaytimeEntry>))]
    [JsonSerializable(typeof(List<string>))]
    [JsonSerializable(typeof(Dictionary<string, AppMetadataResponse>))]
    [JsonSerializable(typeof(List<KeyImage>))]
    [JsonSerializable(typeof(JsonManifest))]
    [JsonSerializable(typeof(JsonManifestFiles))]
    [JsonSerializable(typeof(Dictionary<string, HashSet<string>>))]
    internal sealed partial class SerializationContext : JsonSerializerContext
    {
    }
}