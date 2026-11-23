using System.CodeDom.Compiler;
using System.Runtime.CompilerServices;

namespace System.Text.RegularExpressions.Generated;

[GeneratedCode("System.Text.RegularExpressions.Generator", "8.0.14.7010")]
internal sealed class _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__PlayerEntityRegex_2 : Regex
{
	private sealed class RunnerFactory : RegexRunnerFactory
	{
		private sealed class Runner : RegexRunner
		{
			protected override void Scan(ReadOnlySpan<char> inputSpan)
			{
				if (TryFindNextPossibleStartingPosition(inputSpan) && !TryMatchAtCurrentPosition(inputSpan))
				{
					runtextpos = inputSpan.Length;
				}
			}

			private bool TryFindNextPossibleStartingPosition(ReadOnlySpan<char> inputSpan)
			{
				int num = runtextpos;
				if (num <= inputSpan.Length - 45 && num == 0)
				{
					return true;
				}
				runtextpos = inputSpan.Length;
				return false;
			}

			private bool TryMatchAtCurrentPosition(ReadOnlySpan<char> inputSpan)
			{
				int num = runtextpos;
				int start = num;
				int num2 = 0;
				int num3 = 0;
				int num4 = 0;
				int num5 = 0;
				ReadOnlySpan<char> span = inputSpan.Slice(num);
				if (num != 0)
				{
					UncaptureUntil(0);
					return false;
				}
				if (!span.StartsWith("Player EntityID="))
				{
					UncaptureUntil(0);
					return false;
				}
				num += 16;
				span = inputSpan.Slice(num);
				num2 = num;
				int i;
				for (i = 0; (uint)i < (uint)span.Length && char.IsDigit(span[i]); i++)
				{
				}
				if (i == 0)
				{
					UncaptureUntil(0);
					return false;
				}
				span = span.Slice(i);
				num += i;
				Capture(1, num2, num);
				if (!span.StartsWith(" PlayerID="))
				{
					UncaptureUntil(0);
					return false;
				}
				num += 10;
				span = inputSpan.Slice(num);
				num3 = num;
				int j;
				for (j = 0; (uint)j < (uint)span.Length && char.IsDigit(span[j]); j++)
				{
				}
				if (j == 0)
				{
					UncaptureUntil(0);
					return false;
				}
				span = span.Slice(j);
				num += j;
				Capture(2, num3, num);
				if (!span.StartsWith(" GameAccountId=["))
				{
					UncaptureUntil(0);
					return false;
				}
				if ((uint)span.Length < 17u)
				{
					UncaptureUntil(0);
					return false;
				}
				switch (span[16])
				{
				case 'h':
				{
					if (!span.Slice(17).StartsWith("i="))
					{
						UncaptureUntil(0);
						return false;
					}
					num += 19;
					span = inputSpan.Slice(num);
					num4 = num;
					int k;
					for (k = 0; (uint)k < (uint)span.Length && char.IsDigit(span[k]); k++)
					{
					}
					if (k == 0)
					{
						UncaptureUntil(0);
						return false;
					}
					span = span.Slice(k);
					num += k;
					Capture(3, num4, num);
					if (!span.StartsWith(" lo="))
					{
						UncaptureUntil(0);
						return false;
					}
					num += 4;
					span = inputSpan.Slice(num);
					num5 = num;
					int l;
					for (l = 0; (uint)l < (uint)span.Length && char.IsDigit(span[l]); l++)
					{
					}
					if (l == 0)
					{
						UncaptureUntil(0);
						return false;
					}
					span = span.Slice(l);
					num += l;
					Capture(4, num5, num);
					if (span.IsEmpty || span[0] != ']')
					{
						UncaptureUntil(0);
						return false;
					}
					num++;
					span = inputSpan.Slice(num);
					break;
				}
				case ']':
					num += 17;
					span = inputSpan.Slice(num);
					break;
				default:
					UncaptureUntil(0);
					return false;
				}
				if (num < inputSpan.Length - 1 || ((uint)num < (uint)inputSpan.Length && inputSpan[num] != '\n'))
				{
					UncaptureUntil(0);
					return false;
				}
				runtextpos = num;
				Capture(0, start, num);
				return true;
				[MethodImpl(MethodImplOptions.AggressiveInlining)]
				void UncaptureUntil(int capturePosition)
				{
					while (Crawlpos() > capturePosition)
					{
						Uncapture();
					}
				}
			}
		}

		protected override RegexRunner CreateInstance()
		{
			return new Runner();
		}
	}

	internal static readonly _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__PlayerEntityRegex_2 Instance = new _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__PlayerEntityRegex_2();

	private _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__PlayerEntityRegex_2()
	{
		pattern = "^Player EntityID=(\\d+) PlayerID=(\\d+) GameAccountId=(?:\\[hi=(\\d+) lo=(\\d+)\\]|\\[\\])$";
		roptions = RegexOptions.None;
		Regex.ValidateMatchTimeout(_003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__Utilities.s_defaultTimeout);
		internalMatchTimeout = _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__Utilities.s_defaultTimeout;
		factory = new RunnerFactory();
		capsize = 5;
	}
}
