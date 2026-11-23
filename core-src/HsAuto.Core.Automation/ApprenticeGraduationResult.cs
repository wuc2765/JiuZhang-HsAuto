namespace HsAuto.Core.Automation;

public sealed record ApprenticeGraduationResult(bool Completed, bool ContinueTutorial, string Reason)
{
	public bool ActiveGameplay { get; set; }

	public bool WaitingForGameExit { get; set; }

	public bool RestartRequired { get; set; }

	public bool SkipRequestPending { get; set; }

	public static ApprenticeGraduationResult Pending(string reason)
	{
		return new ApprenticeGraduationResult(Completed: false, ContinueTutorial: false, reason);
	}
}
