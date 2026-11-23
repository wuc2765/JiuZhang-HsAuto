using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace HsAuto.Login;

public sealed record EmailLoginInput(string OriginalLine, string Email, string Password, string Region)
{
	public bool CanAutomate
	{
		get
		{
			if (!Region.Equals("CN", StringComparison.OrdinalIgnoreCase))
			{
				return !IsNeteaseAccount(Email);
			}
			return false;
		}
	}

	public static bool IsNeteaseAccount(string account)
	{
		return GetLogAccountLabel(account).Trim().EndsWith("@163.com", StringComparison.OrdinalIgnoreCase);
	}

	public static EmailLoginInput Parse(string line, int lineNumber = 1)
	{
		string text = (line ?? "").Trim().TrimStart('\ufeff');
		string[] array = (text.Contains("----", StringComparison.Ordinal) ? text.Split(new string[1] { "----" }, StringSplitOptions.None) : Regex.Split(text, "\\s+"));
		if (text.Length > 200 || text.Any((char c) => char.IsControl(c) && c != '\t') || array.Length < 2 || !Regex.IsMatch(array[0], "^[^\\s@]+@[^\\s@]+\\.[^\\s@]+$") || string.IsNullOrEmpty(array[1]) || array[1].Any(char.IsControl))
		{
			throw new ArgumentException($"第 {lineNumber} 行格式错误：请输入邮箱和密码，每行最多 200 字符。");
		}
		string text2 = ((array.Length > 2) ? array[2].Trim().ToUpperInvariant() : "");
		bool flag = IsNeteaseAccount(array[0]);
		if (!flag)
		{
			bool flag2;
			switch (text2)
			{
			case "CN":
			case "国服":
			case "中国":
			case "CHINA":
				flag2 = true;
				break;
			default:
				flag2 = false;
				break;
			}
			flag = flag2;
		}
		if (flag)
		{
			throw new ArgumentException($"第 {lineNumber} 行为国服账号（@163.com 默认国服），不启动邮箱自动登录；请提供国服 Token 后导入。");
		}
		switch (text2)
		{
		case "KR":
		case "US":
		case "EU":
		case "TW":
			flag = true;
			break;
		default:
			flag = false;
			break;
		}
		if (!flag)
		{
			text2 = "KR";
		}
		return new EmailLoginInput(text, array[0], array[1], text2);
	}

	public static string GetLogAccountLabel(string account)
	{
		if (string.IsNullOrEmpty(account))
		{
			return account ?? "";
		}
		int num = account.IndexOf("----", StringComparison.Ordinal);
		if (num < 0)
		{
			num = account.IndexOfAny(' ', '\t');
		}
		if (num < 0)
		{
			return account;
		}
		string text = account.Substring(0, num);
		int num2 = text.IndexOf('@');
		int num3 = text.LastIndexOf('.');
		if (num2 <= 0 || num3 <= num2 + 1 || num3 >= text.Length - 1)
		{
			return account;
		}
		return text;
	}
}
