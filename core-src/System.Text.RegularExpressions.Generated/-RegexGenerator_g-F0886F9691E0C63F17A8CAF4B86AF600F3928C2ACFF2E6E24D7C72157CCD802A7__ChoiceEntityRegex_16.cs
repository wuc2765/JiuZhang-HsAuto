using System.CodeDom.Compiler;
using System.Runtime.CompilerServices;

namespace System.Text.RegularExpressions.Generated;

[GeneratedCode("System.Text.RegularExpressions.Generator", "8.0.14.7010")]
internal sealed class _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__ChoiceEntityRegex_16 : Regex
{
	private sealed class RunnerFactory : RegexRunnerFactory
	{
		private sealed class Runner : RegexRunner
		{
			protected override void Scan(ReadOnlySpan<char> inputSpan)
			{
				while (TryFindNextPossibleStartingPosition(inputSpan) && !TryMatchAtCurrentPosition(inputSpan) && runtextpos != inputSpan.Length)
				{
					runtextpos++;
					if (_003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__Utilities.s_hasTimeout)
					{
						CheckTimeout();
					}
				}
			}

			private bool TryFindNextPossibleStartingPosition(ReadOnlySpan<char> inputSpan)
			{
				int num = runtextpos;
				if (num <= inputSpan.Length - 54)
				{
					int num2 = inputSpan.Slice(num).IndexOf("GameState.DebugPrintEntityChoices() -");
					if (num2 >= 0)
					{
						runtextpos = num + num2;
						return true;
					}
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
				ReadOnlySpan<char> span = inputSpan.Slice(num);
				if (!span.StartsWith("GameState.DebugPrintEntityChoices() -"))
				{
					UncaptureUntil(0);
					return false;
				}
				num += 37;
				span = inputSpan.Slice(num);
				int i;
				for (i = 0; (uint)i < (uint)span.Length && char.IsWhiteSpace(span[i]); i++)
				{
				}
				if (i == 0)
				{
					UncaptureUntil(0);
					return false;
				}
				span = span.Slice(i);
				num += i;
				if (!span.StartsWith("Entities["))
				{
					UncaptureUntil(0);
					return false;
				}
				num += 9;
				span = inputSpan.Slice(num);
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
				if (!span.StartsWith("]="))
				{
					UncaptureUntil(0);
					return false;
				}
				num += 2;
				span = inputSpan.Slice(num);
				num4 = num;
				while (true)
				{
					num3 = Crawlpos();
					if (_003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__Utilities.IsBoundary(inputSpan, num) && span.StartsWith("id="))
					{
						num += 3;
						span = inputSpan.Slice(num);
						num2 = num;
						int k;
						for (k = 0; (uint)k < (uint)span.Length && char.IsDigit(span[k]); k++)
						{
						}
						if (k != 0)
						{
							span = span.Slice(k);
							num += k;
							Capture(1, num2, num);
							if (_003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__Utilities.IsBoundary(inputSpan, num))
							{
								break;
							}
						}
					}
					UncaptureUntil(num3);
					if (_003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__Utilities.s_hasTimeout)
					{
						CheckTimeout();
					}
					num = num4;
					span = inputSpan.Slice(num);
					if (span.IsEmpty || span[0] == '\n')
					{
						UncaptureUntil(0);
						return false;
					}
					num++;
					span = inputSpan.Slice(num);
					num4 = num;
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

	internal static readonly _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__ChoiceEntityRegex_16 Instance = new _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__ChoiceEntityRegex_16();

	private _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__ChoiceEntityRegex_16()
	{
		pattern = "GameState\\.DebugPrintEntityChoices\\(\\) -\\s+Entities\\[\\d+\\]=.*?\\bid=(\\d+)\\b";
		roptions = RegexOptions.None;
		Regex.ValidateMatchTimeout(_003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__Utilities.s_defaultTimeout);
		internalMatchTimeout = _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__Utilities.s_defaultTimeout;
		factory = new RunnerFactory();
		capsize = 2;
	}
}
