using System;
using System.Linq;
using System.Text;

namespace HsAuto.Core.Automation;

public static class NeteaseBoxArenaCefPanelLocator
{
	private static readonly string[] RecommendationTitles = new string[2] { "推荐打法", "打法参考" };

	public static NeteaseBoxArenaCefPanelEvidence Inspect(byte[] bytes)
	{
		if (bytes.Length == 0)
		{
			return new NeteaseBoxArenaCefPanelEvidence(HasRecommendationTitle: false, HasChoiceSection: false);
		}
		bool hasRecommendationTitle = RecommendationTitles.Any((string title) => Contains(bytes, title, Encoding.UTF8) || Contains(bytes, title, Encoding.Unicode));
		bool hasChoiceSection = Contains(bytes, "选择卡牌", Encoding.UTF8) || Contains(bytes, "选择卡牌", Encoding.Unicode);
		return new NeteaseBoxArenaCefPanelEvidence(hasRecommendationTitle, hasChoiceSection);
	}

	private static bool Contains(byte[] bytes, string value, Encoding encoding)
	{
		return bytes.AsSpan().IndexOf(encoding.GetBytes(value)) >= 0;
	}
}
