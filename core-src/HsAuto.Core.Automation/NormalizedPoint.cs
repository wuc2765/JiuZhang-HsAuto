using System;
using System.Drawing;

namespace HsAuto.Core.Automation;

public sealed record NormalizedPoint(double X, double Y)
{
	public Point ToClientPoint(Rectangle clientRectangle)
	{
		int x = clientRectangle.Left + (int)Math.Round((double)clientRectangle.Width * Math.Clamp(X, 0.0, 1.0));
		int y = clientRectangle.Top + (int)Math.Round((double)clientRectangle.Height * Math.Clamp(Y, 0.0, 1.0));
		return new Point(x, y);
	}
}
