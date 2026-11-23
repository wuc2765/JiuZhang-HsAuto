using System.CodeDom.Compiler;
using System.Runtime.CompilerServices;

namespace System.Text.RegularExpressions.Generated;

[GeneratedCode("System.Text.RegularExpressions.Generator", "8.0.14.7010")]
internal sealed class _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__ShowEntityRegex_3 : Regex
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
				if (num <= inputSpan.Length - 39)
				{
					int num2 = inputSpan.Slice(num).IndexOf("SHOW_ENTITY - Updating Entity=");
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
				int num5 = 0;
				ReadOnlySpan<char> span = inputSpan.Slice(num);
				if (!span.StartsWith("SHOW_ENTITY - Updating Entity="))
				{
					UncaptureUntil(0);
					return false;
				}
				num += 30;
				span = inputSpan.Slice(num);
				num2 = num;
				if (span.IsEmpty || span[0] == '\n')
				{
					UncaptureUntil(0);
					return false;
				}
				num++;
				span = inputSpan.Slice(num);
				num5 = num;
				while (true)
				{
					num4 = Crawlpos();
					Capture(1, num2, num);
					if (span.StartsWith(" CardID="))
					{
						num += 8;
						span = inputSpan.Slice(num);
						num3 = num;
						int i;
						for (i = 0; (uint)i < (uint)span.Length && !char.IsWhiteSpace(span[i]); i++)
						{
						}
						span = span.Slice(i);
						num += i;
						Capture(2, num3, num);
						if (num >= inputSpan.Length - 1 && ((uint)num >= (uint)inputSpan.Length || inputSpan[num] == '\n'))
						{
							break;
						}
					}
					UncaptureUntil(num4);
					if (_003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__Utilities.s_hasTimeout)
					{
						CheckTimeout();
					}
					num = num5;
					span = inputSpan.Slice(num);
					if (span.IsEmpty || span[0] == '\n')
					{
						UncaptureUntil(0);
						return false;
					}
					num++;
					span = inputSpan.Slice(num);
					num5 = span.IndexOfAny('\n', ' ');
					if ((uint)num5 >= (uint)span.Length || span[num5] == '\n')
					{
						UncaptureUntil(0);
						return false;
					}
					num += num5;
					span = inputSpan.Slice(num);
					num5 = num;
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

	internal static readonly _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__ShowEntityRegex_3 Instance = new _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__ShowEntityRegex_3();

	private _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__ShowEntityRegex_3()
	{
		pattern = "SHOW_ENTITY - Updating Entity=(.+?) CardID=(\\S*)$";
		roptions = RegexOptions.None;
		Regex.ValidateMatchTimeout(_003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__Utilities.s_defaultTimeout);
		internalMatchTimeout = _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__Utilities.s_defaultTimeout;
		factory = new RunnerFactory();
		capsize = 3;
	}
}
