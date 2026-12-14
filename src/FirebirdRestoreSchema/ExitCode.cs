namespace FirebirdRestoreSchema;

/// <summary>
/// Process exit codes: 0 ok, 1 infrastructure failure, 2 usage error, 3 incomplete apply
/// (what failed is named, and the failed statements are written as an executable script).
/// </summary>
public enum ExitCode
{
    Success = 0,
    Infrastructure = 1,
    Usage = 2,
    Incomplete = 3,
}
