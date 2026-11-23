namespace HsAuto.Core.Monitoring;

public enum GoldStudioRunState
{
	Ready,
	SynchronizationPending,
	ScheduleEnded,
	Paused,
	AuthorizationUnavailable,
	AssignmentUnavailable,
	JournalUnavailable,
	Finalizing,
	DeckCompatibilityUnavailable
}
