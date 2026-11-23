using System.CodeDom.Compiler;
using System.Runtime.CompilerServices;

namespace System.Text.RegularExpressions.Generated;

[GeneratedCode("System.Text.RegularExpressions.Generator", "8.0.14.7010")]
internal sealed class _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__ActionBlockStartRegex_9 : Regex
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
				if (num <= inputSpan.Length - 80 && num == 0)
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
				ReadOnlySpan<char> span = inputSpan.Slice(num);
				if (num != 0)
				{
					UncaptureUntil(0);
					return false;
				}
				if (!span.StartsWith("BLOCK_START BlockType="))
				{
					UncaptureUntil(0);
					return false;
				}
				num += 22;
				span = inputSpan.Slice(num);
				num2 = num;
				int i;
				for (i = 0; (uint)i < (uint)span.Length && !char.IsWhiteSpace(span[i]); i++)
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
				if (!span.StartsWith(" Entity="))
				{
					UncaptureUntil(0);
					return false;
				}
				num += 8;
				span = inputSpan.Slice(num);
				num3 = num;
				if (span.IsEmpty || span[0] == '\n')
				{
					UncaptureUntil(0);
					return false;
				}
				num++;
				span = inputSpan.Slice(num);
				num8 = num;
				while (true)
				{
					num5 = Crawlpos();
					Capture(2, num3, num);
					if (span.StartsWith(" EffectCardId="))
					{
						num += 14;
						span = inputSpan.Slice(num);
						num9 = num;
						while (true)
						{
							num6 = Crawlpos();
							if (span.StartsWith(" EffectIndex="))
							{
								if ((uint)span.Length > 13u && span[13] == '-')
								{
									span = span.Slice(1);
									num++;
								}
								num += 13;
								span = inputSpan.Slice(num);
								int j;
								for (j = 0; (uint)j < (uint)span.Length && char.IsDigit(span[j]); j++)
								{
								}
								if (j != 0)
								{
									span = span.Slice(j);
									num += j;
									if (span.StartsWith(" Target="))
									{
										num += 8;
										span = inputSpan.Slice(num);
										num4 = num;
										if (!span.IsEmpty && span[0] != '\n')
										{
											num++;
											span = inputSpan.Slice(num);
											num10 = num;
											while (true)
											{
												num7 = Crawlpos();
												Capture(3, num4, num);
												if (!span.StartsWith(" SubOption="))
												{
													UncaptureUntil(num7);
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
													continue;
												}
												Capture(0, start, runtextpos = num + 11);
												return true;
											}
										}
									}
								}
							}
							UncaptureUntil(num6);
							if (_003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__Utilities.s_hasTimeout)
							{
								CheckTimeout();
							}
							num = num9;
							span = inputSpan.Slice(num);
							if (span.IsEmpty || span[0] == '\n')
							{
								break;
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
					}
					UncaptureUntil(num5);
					if (_003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__Utilities.s_hasTimeout)
					{
						CheckTimeout();
					}
					num = num8;
					span = inputSpan.Slice(num);
					if (span.IsEmpty || span[0] == '\n')
					{
						UncaptureUntil(0);
						return false;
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

	internal static readonly _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__ActionBlockStartRegex_9 Instance = new _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__ActionBlockStartRegex_9();

	private _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__ActionBlockStartRegex_9()
	{
		pattern = "^BLOCK_START BlockType=(\\S+) Entity=(.+?) EffectCardId=.*? EffectIndex=-?\\d+ Target=(.+?) SubOption=";
		roptions = RegexOptions.None;
		Regex.ValidateMatchTimeout(_003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__Utilities.s_defaultTimeout);
		internalMatchTimeout = _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__Utilities.s_defaultTimeout;
		factory = new RunnerFactory();
		capsize = 4;
	}
}
