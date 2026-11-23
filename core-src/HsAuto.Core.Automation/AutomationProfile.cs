using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace HsAuto.Core.Automation;

public sealed record AutomationProfile
{
	public string Name { get; set; } = "Default 16:9";

	public IReadOnlyList<NormalizedPoint> ShopSlots { get; set; } = Array.Empty<NormalizedPoint>();

	public IReadOnlyList<NormalizedPoint> HandSlots { get; set; } = Array.Empty<NormalizedPoint>();

	public IReadOnlyList<NormalizedPoint> BoardSlots { get; set; } = Array.Empty<NormalizedPoint>();

	public IReadOnlyList<NormalizedPoint> DiscoverOptions { get; set; } = Array.Empty<NormalizedPoint>();

	public NormalizedPoint TavernUpgradeButton { get; set; } = new NormalizedPoint(0.82, 0.77);

	public NormalizedPoint RefreshButton { get; set; } = new NormalizedPoint(0.46, 0.77);

	public NormalizedPoint FreezeButton { get; set; } = new NormalizedPoint(0.54, 0.77);

	public NormalizedPoint SellZone { get; set; } = new NormalizedPoint(0.5, 0.08);

	public NormalizedPoint PlayDropZone { get; set; } = new NormalizedPoint(0.5, 0.55);

	public NormalizedPoint EndTurnButton { get; set; } = new NormalizedPoint(0.87, 0.5);

	public int ClickDelayMs { get; set; } = 180;

	public int DragDurationMs { get; set; } = 320;

	public static AutomationProfile CreateDefault()
	{
		return new AutomationProfile
		{
			ShopSlots = EvenlySpaced(7, 0.21, 0.79, 0.39),
			HandSlots = EvenlySpaced(10, 0.25, 0.75, 0.91),
			BoardSlots = EvenlySpaced(7, 0.25, 0.75, 0.63),
			DiscoverOptions = EvenlySpaced(3, 0.32, 0.68, 0.48)
		};
	}

	public static AutomationProfile LoadOrCreate(string path)
	{
		if (string.IsNullOrWhiteSpace(path))
		{
			return CreateDefault();
		}
		string fullPath = Path.GetFullPath(path, AppContext.BaseDirectory);
		if (File.Exists(fullPath))
		{
			return JsonSerializer.Deserialize<AutomationProfile>(File.ReadAllText(fullPath), JsonOptions()) ?? CreateDefault();
		}
		AutomationProfile automationProfile = CreateDefault();
		Directory.CreateDirectory(Path.GetDirectoryName(fullPath) ?? AppContext.BaseDirectory);
		File.WriteAllText(fullPath, JsonSerializer.Serialize(automationProfile, JsonOptions()));
		return automationProfile;
	}

	private static IReadOnlyList<NormalizedPoint> EvenlySpaced(int count, double fromX, double toX, double y)
	{
		if (count <= 1)
		{
			return new NormalizedPoint[1]
			{
				new NormalizedPoint((fromX + toX) / 2.0, y)
			};
		}
		List<NormalizedPoint> list = new List<NormalizedPoint>(count);
		double num = (toX - fromX) / (double)(count - 1);
		for (int i = 0; i < count; i++)
		{
			list.Add(new NormalizedPoint(fromX + num * (double)i, y));
		}
		return list;
	}

	private static JsonSerializerOptions JsonOptions()
	{
		return new JsonSerializerOptions
		{
			WriteIndented = true,
			PropertyNameCaseInsensitive = true
		};
	}
}
