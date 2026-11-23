using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace HsAuto.Core.Automation;

public static class ConcurrentWindowLayout
{
	public static IReadOnlyList<Rectangle> Create(int count, Size preferred, IReadOnlyList<Rectangle> workAreas, int gap = 6)
	{
		if (count <= 0 || preferred.Width <= 0 || preferred.Height <= 0 || workAreas.Count == 0)
		{
			return Array.Empty<Rectangle>();
		}
		gap = Math.Max(0, gap);
		Rectangle[] array = workAreas.Where((Rectangle a) => a.Width > gap * 2 && a.Height > gap * 2).ToArray();
		if (array.Length == 0)
		{
			return Array.Empty<Rectangle>();
		}
		double num = 1.0;
		if (array.Sum((Rectangle a) => Capacity(a, preferred.Width, preferred.Height)) < count)
		{
			double num2 = 0.0;
			double num3 = 1.0;
			for (int num4 = 0; num4 < 40; num4++)
			{
				double num5 = (num2 + num3) / 2.0;
				int width = Math.Max(1, (int)((double)preferred.Width * num5));
				int height = Math.Max(1, (int)((double)preferred.Height * num5));
				if (array.Sum((Rectangle a) => Capacity(a, width, height)) >= count)
				{
					num2 = num5;
				}
				else
				{
					num3 = num5;
				}
			}
			num = num2;
		}
		int num6 = Math.Max(1, (int)((double)preferred.Width * num));
		int num7 = Math.Max(1, (int)((double)preferred.Height * num));
		List<Rectangle> list = new List<Rectangle>(count);
		Rectangle[] array2 = array;
		for (int num8 = 0; num8 < array2.Length; num8++)
		{
			Rectangle rectangle = array2[num8];
			int num9 = Math.Max(0, (rectangle.Height - gap) / (num7 + gap));
			int num10 = Math.Max(0, (rectangle.Width - gap) / (num6 + gap));
			for (int num11 = 0; num11 < num10; num11++)
			{
				if (list.Count >= count)
				{
					break;
				}
				for (int num12 = 0; num12 < num9; num12++)
				{
					if (list.Count >= count)
					{
						break;
					}
					list.Add(new Rectangle(rectangle.Right - gap - num6 - num11 * (num6 + gap), rectangle.Top + gap + num12 * (num7 + gap), num6, num7));
				}
			}
		}
		return list;
		int Capacity(Rectangle area, int num13, int num14)
		{
			return Math.Max(0, (area.Width - gap) / (num13 + gap)) * Math.Max(0, (area.Height - gap) / (num14 + gap));
		}
	}
}
