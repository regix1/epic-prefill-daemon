namespace EpicPrefill.Models.Manifests
{
    /// <summary>
    /// The file list of a JSON manifest.  Only read when the manifest has no chunks, to tell why.
    /// </summary>
    [SuppressMessage("Usage", "CA2227:Collection properties should be read only", Justification = "System.Text.Json sets the list")]
    public sealed class JsonManifestFiles
    {
        public List<JsonManifestFile> FileManifestList { get; set; }

        /// <summary>
        /// True when the manifest names files, and none of them has content.
        /// </summary>
        public bool OnlyEmptyFiles => FileManifestList is { Count: > 0 } && FileManifestList.All(e => e.FileChunkParts is { Count: 0 });
    }

    [SuppressMessage("Usage", "CA2227:Collection properties should be read only", Justification = "System.Text.Json sets the list")]
    public sealed class JsonManifestFile
    {
        public List<JsonChunkPart> FileChunkParts { get; set; }
    }

    /// <summary>
    /// One piece of a file's content.  The pieces are only counted, so none of their fields is read.
    /// </summary>
    public sealed class JsonChunkPart
    {
    }
}
