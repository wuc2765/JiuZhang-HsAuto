namespace HsAuto.Core.Maintenance;

public readonly record struct LogCleanupResult(int DeletedFileCount, long FreedBytes, int FailureCount)
{
	public static LogCleanupResult operator +(LogCleanupResult left, LogCleanupResult right)
	{
		return new LogCleanupResult(left.DeletedFileCount + right.DeletedFileCount, left.FreedBytes + right.FreedBytes, left.FailureCount + right.FailureCount);
	}
}
