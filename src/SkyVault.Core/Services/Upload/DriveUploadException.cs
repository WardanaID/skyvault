namespace SkyVault.Core.Services;

public sealed class DriveUploadException : IOException
{
    public int HttpStatusCode { get; }
    public string FullDiagnosticDetail { get; }

    public DriveUploadException(string conciseMessage, int httpStatusCode, string fullDiagnosticDetail, Exception? inner = null)
        : base(conciseMessage, inner)
    {
        HttpStatusCode = httpStatusCode;
        FullDiagnosticDetail = fullDiagnosticDetail;
    }
}
