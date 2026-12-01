namespace AssetTrack.Api.Security;

/// <summary>Error with an HTTP status. Sent as {"detail": "..."} - the same shape the HHT app reads from the Python server.</summary>
public class ApiError(int status, string detail) : Exception(detail)
{
    public int Status { get; } = status;
}
