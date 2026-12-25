namespace EpicPrefill.Models.Exceptions
{
    /// <summary>
    /// The saved login could not be read. It is still on the disk, so its message is the one of the refused read.
    /// </summary>
    [SuppressMessage("Design", "CA1032:Implement standard exception constructors", Justification = "Without the refused read there is nothing to report.")]
    public sealed class LoginFileUnreadableException(Exception failure) : Exception(failure.Message, failure)
    {
        internal const string ReasonCode = "login-file-unreadable";
    }
}
