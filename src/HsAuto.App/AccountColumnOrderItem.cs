namespace HsAuto.App;

internal sealed record AccountColumnOrderItem(string Name, string DisplayName)
{
	public override string ToString()
	{
		return DisplayName;
	}
}
