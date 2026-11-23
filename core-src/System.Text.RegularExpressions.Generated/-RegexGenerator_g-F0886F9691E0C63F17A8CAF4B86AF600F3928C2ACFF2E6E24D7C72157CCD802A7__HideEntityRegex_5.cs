using System.CodeDom.Compiler;
using System.Runtime.CompilerServices;

namespace System.Text.RegularExpressions.Generated;

[GeneratedCode("System.Text.RegularExpressions.Generator", "8.0.14.7010")]
internal sealed class _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__HideEntityRegex_5 : Regex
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
				if (num <= inputSpan.Length - 35 && num == 0)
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
				int num6 = 0;
				int num7 = 0;
				int num8 = 0;
				int num9 = 0;
				int num10 = 0;
				int num11 = 0;
				ReadOnlySpan<char> span = inputSpan.Slice(num);
				if (num != 0)
				{
					UncaptureUntil(0);
					return false;
				}
				if (!span.StartsWith("HIDE_ENTITY - Entity="))
				{
					UncaptureUntil(0);
					return false;
				}
				num += 21;
				span = inputSpan.Slice(num);
				num2 = num;
				if (span.IsEmpty || span[0] == '\n')
				{
					UncaptureUntil(0);
					return false;
				}
				num++;
				span = inputSpan.Slice(num);
				num10 = num;
				while (true)
				{
					num8 = Crawlpos();
					Capture(1, num2, num);
					if (span.StartsWith(" tag="))
					{
						num += 5;
						span = inputSpan.Slice(num);
						num3 = num;
						int i;
						for (i = 0; (uint)i < (uint)span.Length && !char.IsWhiteSpace(span[i]); i++)
						{
						}
						if (i != 0)
						{
							span = span.Slice(i);
							num += i;
							Capture(2, num3, num);
							if (span.StartsWith(" value="))
							{
								num += 7;
								span = inputSpan.Slice(num);
								num4 = num;
								num11 = num;
								while (true)
								{
									num9 = Crawlpos();
									Capture(3, num4, num);
									num6 = num;
									int j;
									for (j = 0; (uint)j < (uint)span.Length && char.IsWhiteSpace(span[j]); j++)
									{
									}
									span = span.Slice(j);
									num += j;
									num7 = num;
									while (true)
									{
										num5 = Crawlpos();
										if (num < inputSpan.Length - 1 || ((uint)num < (uint)inputSpan.Length && inputSpan[num] != '\n'))
										{
											UncaptureUntil(num5);
											if (_003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__Utilities.s_hasTimeout)
											{
												CheckTimeout();
											}
											if (num6 >= num7)
											{
												break;
											}
											num = --num7;
											span = inputSpan.Slice(num);
											continue;
										}
										runtextpos = num;
										Capture(0, start, num);
										return true;
									}
									UncaptureUntil(num9);
									if (_003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__Utilities.s_hasTimeout)
									{
										CheckTimeout();
									}
									num = num11;
									span = inputSpan.Slice(num);
									if (span.IsEmpty || span[0] == '\n')
									{
										break;
									}
									num++;
									span = inputSpan.Slice(num);
									num11 = num;
								}
							}
						}
					}
					UncaptureUntil(num8);
					if (_003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__Utilities.s_hasTimeout)
					{
						CheckTimeout();
					}
					num = num10;
					span = inputSpan.Slice(num);
					if (span.IsEmpty || span[0] == '\n')
					{
						UncaptureUntil(0);
						return false;
					}
					num++;
					span = inputSpan.Slice(num);
					num10 = span.IndexOfAny('\n', ' ');
					if ((uint)num10 >= (uint)span.Length || span[num10] == '\n')
					{
						break;
					}
					num += num10;
					span = inputSpan.Slice(num);
					num10 = num;
				}
				UncaptureUntil(0);
				return false;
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

	internal static readonly _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__HideEntityRegex_5 Instance = new _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__HideEntityRegex_5();

	private _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__HideEntityRegex_5()
	{
		pattern = "^HIDE_ENTITY - Entity=(.+?) tag=(\\S+) value=(.*?)\\s*$";
		roptions = RegexOptions.None;
		Regex.ValidateMatchTimeout(_003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__Utilities.s_defaultTimeout);
		internalMatchTimeout = _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__Utilities.s_defaultTimeout;
		factory = new RunnerFactory();
		capsize = 4;
	}
}
