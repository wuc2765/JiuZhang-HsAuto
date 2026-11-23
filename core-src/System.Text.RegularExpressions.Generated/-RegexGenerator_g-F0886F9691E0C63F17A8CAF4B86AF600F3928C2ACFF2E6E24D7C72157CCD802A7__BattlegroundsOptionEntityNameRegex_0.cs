using System.CodeDom.Compiler;
using System.Runtime.CompilerServices;

namespace System.Text.RegularExpressions.Generated;

[GeneratedCode("System.Text.RegularExpressions.Generator", "8.0.14.7010")]
internal sealed class _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__BattlegroundsOptionEntityNameRegex_0 : Regex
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
				if (num <= inputSpan.Length - 42)
				{
					ReadOnlySpan<char> readOnlySpan = inputSpan.Slice(num);
					int num2;
					for (num2 = 0; num2 < readOnlySpan.Length - 41; num2++)
					{
						int num3 = readOnlySpan.Slice(num2 + 4).IndexOfAny('E', 't');
						if (num3 < 0)
						{
							break;
						}
						num2 += num3;
						char c;
						if ((((c = readOnlySpan[num2 + 3]) == 'i') | (c == 'n')) && (((c = readOnlySpan[num2 + 1]) == 'a') | (c == 'n')))
						{
							runtextpos = num + num2;
							return true;
						}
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
				ReadOnlySpan<char> span = inputSpan.Slice(num);
				if (span.IsEmpty)
				{
					UncaptureUntil(0);
					return false;
				}
				switch (span[0])
				{
				case 'm':
					if (!span.Slice(1).StartsWith("ainEntity"))
					{
						UncaptureUntil(0);
						return false;
					}
					num += 10;
					span = inputSpan.Slice(num);
					break;
				case 'e':
					if (!span.Slice(1).StartsWith("ntity"))
					{
						UncaptureUntil(0);
						return false;
					}
					num += 6;
					span = inputSpan.Slice(num);
					break;
				case 'E':
				{
					if (!span.Slice(1).StartsWith("ntities["))
					{
						UncaptureUntil(0);
						return false;
					}
					num += 9;
					span = inputSpan.Slice(num);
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
					if (span.IsEmpty || span[0] != ']')
					{
						UncaptureUntil(0);
						return false;
					}
					num++;
					span = inputSpan.Slice(num);
					break;
				}
				default:
					UncaptureUntil(0);
					return false;
				}
				if (!span.StartsWith("=[entityName="))
				{
					UncaptureUntil(0);
					return false;
				}
				num += 13;
				span = inputSpan.Slice(num);
				num2 = num;
				num7 = num;
				while (true)
				{
					num5 = Crawlpos();
					Capture(1, num2, num);
					if (span.StartsWith(" id="))
					{
						num += 4;
						span = inputSpan.Slice(num);
						num3 = num;
						int j;
						for (j = 0; (uint)j < (uint)span.Length && char.IsDigit(span[j]); j++)
						{
						}
						if (j != 0)
						{
							span = span.Slice(j);
							num += j;
							Capture(2, num3, num);
							if (!span.IsEmpty && span[0] == ' ')
							{
								num++;
								span = inputSpan.Slice(num);
								num8 = num;
								while (true)
								{
									num6 = Crawlpos();
									if (span.StartsWith(" cardId="))
									{
										num += 8;
										span = inputSpan.Slice(num);
										num4 = num;
										int k;
										for (k = 0; (uint)k < (uint)span.Length && !char.IsWhiteSpace(span[k]); k++)
										{
										}
										if (k != 0)
										{
											span = span.Slice(k);
											num += k;
											Capture(3, num4, num);
											if (span.StartsWith(" player="))
											{
												Capture(0, start, runtextpos = num + 8);
												return true;
											}
										}
									}
									UncaptureUntil(num6);
									if (_003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__Utilities.s_hasTimeout)
									{
										CheckTimeout();
									}
									num = num8;
									span = inputSpan.Slice(num);
									if (span.IsEmpty || span[0] == '\n')
									{
										break;
									}
									num++;
									span = inputSpan.Slice(num);
									num8 = span.IndexOfAny('\n', ' ');
									if ((uint)num8 >= (uint)span.Length || span[num8] == '\n')
									{
										break;
									}
									num += num8;
									span = inputSpan.Slice(num);
									num8 = num;
								}
							}
						}
					}
					UncaptureUntil(num5);
					if (_003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__Utilities.s_hasTimeout)
					{
						CheckTimeout();
					}
					num = num7;
					span = inputSpan.Slice(num);
					if (span.IsEmpty || span[0] == '\n')
					{
						UncaptureUntil(0);
						return false;
					}
					num++;
					span = inputSpan.Slice(num);
					num7 = span.IndexOfAny('\n', ' ');
					if ((uint)num7 >= (uint)span.Length || span[num7] == '\n')
					{
						break;
					}
					num += num7;
					span = inputSpan.Slice(num);
					num7 = num;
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

	internal static readonly _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__BattlegroundsOptionEntityNameRegex_0 Instance = new _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__BattlegroundsOptionEntityNameRegex_0();

	private _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__BattlegroundsOptionEntityNameRegex_0()
	{
		pattern = "(?:mainEntity|entity|Entities\\[\\d+\\])=\\[entityName=(.*?) id=(\\d+) .*? cardId=(\\S+) player=";
		roptions = RegexOptions.None;
		Regex.ValidateMatchTimeout(_003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__Utilities.s_defaultTimeout);
		internalMatchTimeout = _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__Utilities.s_defaultTimeout;
		factory = new RunnerFactory();
		capsize = 4;
	}
}
