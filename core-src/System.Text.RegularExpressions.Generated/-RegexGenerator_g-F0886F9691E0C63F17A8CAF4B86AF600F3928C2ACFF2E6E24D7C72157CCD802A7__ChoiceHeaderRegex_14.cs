using System.CodeDom.Compiler;
using System.Runtime.CompilerServices;

namespace System.Text.RegularExpressions.Generated;

[GeneratedCode("System.Text.RegularExpressions.Generator", "8.0.14.7010")]
internal sealed class _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__ChoiceHeaderRegex_14 : Regex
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
				if (num <= inputSpan.Length - 95)
				{
					int num2 = inputSpan.Slice(num).IndexOf("GameState.DebugPrintEntityChoices() - id=");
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
				int num6 = 0;
				int num7 = 0;
				int num8 = 0;
				int num9 = 0;
				int num10 = 0;
				ReadOnlySpan<char> span = inputSpan.Slice(num);
				if (!span.StartsWith("GameState.DebugPrintEntityChoices() - id="))
				{
					UncaptureUntil(0);
					return false;
				}
				num += 41;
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
				if (!span.StartsWith(" Player="))
				{
					UncaptureUntil(0);
					return false;
				}
				num += 8;
				span = inputSpan.Slice(num);
				num3 = num;
				num9 = num;
				while (true)
				{
					num7 = Crawlpos();
					Capture(2, num3, num);
					if (span.StartsWith(" TaskList="))
					{
						num += 10;
						span = inputSpan.Slice(num);
						num10 = num;
						while (true)
						{
							num8 = Crawlpos();
							if (span.StartsWith(" ChoiceType="))
							{
								num += 12;
								span = inputSpan.Slice(num);
								num4 = num;
								int j;
								for (j = 0; (uint)j < (uint)span.Length && !char.IsWhiteSpace(span[j]); j++)
								{
								}
								if (j != 0)
								{
									span = span.Slice(j);
									num += j;
									Capture(3, num4, num);
									if (span.StartsWith(" CountMin="))
									{
										num += 10;
										span = inputSpan.Slice(num);
										num5 = num;
										int k;
										for (k = 0; (uint)k < (uint)span.Length && char.IsDigit(span[k]); k++)
										{
										}
										if (k != 0)
										{
											span = span.Slice(k);
											num += k;
											Capture(4, num5, num);
											if (span.StartsWith(" CountMax="))
											{
												num += 10;
												span = inputSpan.Slice(num);
												num6 = num;
												int l;
												for (l = 0; (uint)l < (uint)span.Length && char.IsDigit(span[l]); l++)
												{
												}
												if (l != 0)
												{
													span = span.Slice(l);
													num += l;
													Capture(5, num6, num);
													runtextpos = num;
													Capture(0, start, num);
													return true;
												}
											}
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
								break;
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
					}
					UncaptureUntil(num7);
					if (_003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__Utilities.s_hasTimeout)
					{
						CheckTimeout();
					}
					num = num9;
					span = inputSpan.Slice(num);
					if (span.IsEmpty || span[0] == '\n')
					{
						UncaptureUntil(0);
						return false;
					}
					num++;
					span = inputSpan.Slice(num);
					num9 = span.IndexOfAny('\n', ' ');
					if ((uint)num9 >= (uint)span.Length || span[num9] == '\n')
					{
						break;
					}
					num += num9;
					span = inputSpan.Slice(num);
					num9 = num;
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

	internal static readonly _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__ChoiceHeaderRegex_14 Instance = new _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__ChoiceHeaderRegex_14();

	private _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__ChoiceHeaderRegex_14()
	{
		pattern = "GameState\\.DebugPrintEntityChoices\\(\\) - id=(\\d+) Player=(.*?) TaskList=.*? ChoiceType=(\\S+) CountMin=(\\d+) CountMax=(\\d+)";
		roptions = RegexOptions.None;
		Regex.ValidateMatchTimeout(_003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__Utilities.s_defaultTimeout);
		internalMatchTimeout = _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__Utilities.s_defaultTimeout;
		factory = new RunnerFactory();
		capsize = 6;
	}
}
